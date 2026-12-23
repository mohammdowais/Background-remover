using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using testing_in_app.Configuration;
using testing_in_app.Models;
using testing_in_app.Services;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace testing_in_app
{
    public sealed partial class MainPage : Page
    {
        private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".gif", ".heic", ".heif"
        };

        private readonly ObservableCollection<PhotoItem> _photos = [];
        private readonly BackgroundRemovalService _bgService = new();
        private readonly ModelDownloadService _downloadService = new();
        private readonly ChromeHostService _chromeHostService = new();
        private readonly Dictionary<string, BackgroundRemovalResult> _cutoutCache = new(StringComparer.OrdinalIgnoreCase);

        private string? _currentFolderPath;
        private string? _lastPhotosFilePath;
        private PhotoItem? _selectedPhoto;
        private BitmapImage? _selectedOriginalImage;
        private BackgroundRemovalResult? _selectedCutoutResult;
        private CustomBackgroundData? _customBackgroundData;
        private BitmapImage? _customBackgroundBitmap;
        private CancellationTokenSource? _folderLoadCts;
        private CancellationTokenSource? _inferenceCts;
        private WriteableBitmap? _checkerboardBitmap;
        private bool _chromeInitialized;

        public MainPage()
        {
            InitializeComponent();

            PhotosGridView.ItemsSource = _photos;
            ModeComboBox.ItemsSource = ModelCatalog.ModeOptions;
            ModeComboBox.SelectedIndex = 0;
            HardcodedAppsButtons.ItemsSource = CustomAppsConfig.AllowedApps;

            BuildCheckerboardBackdrop();
            UpdateBackdropVisuals();
            Loaded += MainPage_Loaded;
            Unloaded += MainPage_Unloaded;
        }

        private void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (App.MainWindow is { } win)
            {
                PhotoWindowHost.InitializeOwner(win);
                ChromeWindowHost.InitializeOwner(win);
            }

            PhotoWindowHost.HostedWindowClosed += (_, _) =>
            {
                FloatPipToggleButton.IsChecked = false;
                FloatPipToggleButton.IsEnabled = false;
                CloseEmbeddedPhotosButton.IsEnabled = false;
                PhotoTabEmptyState.Visibility = Visibility.Visible;
                PhotoTabStatusText.Text = "Windows Photos closed. Click 'Open in Photos' on any image in My App.";
            };

            ChromeWindowHost.HostedWindowClosed += (_, _) =>
            {
                _chromeInitialized = false;
                CustomAppsLoadingState.Visibility = Visibility.Visible;
                CustomAppsPlaceholderText.Text = "Chrome closed. Click a hardcoded app button above (e.g., Gmail) to reopen.";
                CustomAppsStatusText.Text = "Chrome closed";
            };

            RefreshModelAvailabilityStatus();
        }

        private void MainPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _folderLoadCts?.Cancel();
            _inferenceCts?.Cancel();
            PhotoWindowHost.Detach(closeHostedWindow: true);
            ChromeWindowHost.Detach(closeHostedWindow: true);
            _chromeHostService.Dispose();
            _bgService.Dispose();
        }

        #region Tab Switching & External Window Hosting (Photo PiP & Custom Apps Chrome)

        private async void MainTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (!IsLoaded)
                return;

            var selectedTab = sender.SelectedItem;
            bool isMyApp = ReferenceEquals(selectedTab, MyAppTabItem);
            bool isPhotoTab = ReferenceEquals(selectedTab, PhotoTabItem);
            bool isCustomAppsTab = ReferenceEquals(selectedTab, CustomAppsTabItem);

            MyAppTabPanel.Visibility = isMyApp ? Visibility.Visible : Visibility.Collapsed;
            PhotoTabPanel.Visibility = isPhotoTab ? Visibility.Visible : Visibility.Collapsed;
            CustomAppsTabPanel.Visibility = isCustomAppsTab ? Visibility.Visible : Visibility.Collapsed;

            UpdateLayout();

            PhotoWindowHost.SetTabActive(isPhotoTab);
            ChromeWindowHost.SetTabActive(isCustomAppsTab);

            if (isCustomAppsTab && !_chromeInitialized)
            {
                await LaunchHardcodedAppInChromeAsync(CustomAppsConfig.DefaultApp);
            }
        }

        private async Task OpenFileInPhotoTabAsync(string filePath, string displayName)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return;

            _lastPhotosFilePath = filePath;
            PhotoTabTitleText.Text = $"Windows Photos — {displayName}";
            PhotoTabStatusText.Text = $"Opening {filePath} inside Picture-in-Picture Windows Photos…";
            PhotoTabEmptyState.Visibility = Visibility.Collapsed;

            // Switch to Photo tab unless the user pinned it as a floating PiP window
            if (!(FloatPipToggleButton.IsChecked ?? false))
            {
                MainTabBar.SelectedItem = PhotoTabItem;
                UpdateLayout();
            }

            var result = await WindowsPhotosLauncher.OpenInWindowsPhotosAsync(filePath);
            if (result.WindowHandle != IntPtr.Zero)
            {
                PhotoWindowHost.AttachWindow(result.WindowHandle);
                PhotoWindowHost.SetTabActive(ReferenceEquals(MainTabBar.SelectedItem, PhotoTabItem));

                FloatPipToggleButton.IsEnabled = true;
                ReopenInPhotosButton.IsEnabled = true;
                CloseEmbeddedPhotosButton.IsEnabled = true;

                PhotoTabStatusText.Text = $"Embedded Windows Photos: {filePath}";
                GlobalStatusText.Text = $"Opened {displayName} in Windows Photos (Photo tab).";
            }
            else if (result.Success)
            {
                PhotoTabEmptyState.Visibility = Visibility.Visible;
                ReopenInPhotosButton.IsEnabled = true;
                PhotoTabStatusText.Text = "Launched Windows Photos, but could not attach its window handle.";
                GlobalStatusText.Text = $"Launched Windows Photos for {displayName}.";
            }
            else
            {
                PhotoTabEmptyState.Visibility = Visibility.Visible;
                PhotoTabStatusText.Text = $"Unable to launch Windows Photos for {filePath}.";
                GlobalStatusText.Text = $"Unable to launch Windows Photos for {displayName}.";
            }
        }

        private void FloatPipToggleButton_Changed(object sender, RoutedEventArgs e)
        {
            bool floating = FloatPipToggleButton.IsChecked ?? false;
            PhotoWindowHost.SetFloatingPip(floating);
            if (!floating)
            {
                PhotoWindowHost.SetTabActive(ReferenceEquals(MainTabBar.SelectedItem, PhotoTabItem));
            }
        }

        private async void ReopenInPhotosButton_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_lastPhotosFilePath) && File.Exists(_lastPhotosFilePath))
            {
                await OpenFileInPhotoTabAsync(_lastPhotosFilePath, Path.GetFileName(_lastPhotosFilePath));
            }
        }

        private void CloseEmbeddedPhotosButton_Click(object sender, RoutedEventArgs e)
        {
            FloatPipToggleButton.IsChecked = false;
            FloatPipToggleButton.IsEnabled = false;
            CloseEmbeddedPhotosButton.IsEnabled = false;
            PhotoWindowHost.Detach(closeHostedWindow: true);
            PhotoTabEmptyState.Visibility = Visibility.Visible;
            PhotoTabStatusText.Text = "Windows Photos closed. Click 'Open in Photos' on any image in My App.";
        }

        private async Task LaunchHardcodedAppInChromeAsync(HardcodedChromeApp app)
        {
            if (!CustomAppsConfig.IsAllowedUrl(app.Url))
            {
                CustomAppsStatusText.Text = $"Blocked: '{app.Url}' is not in CustomAppsConfig.AllowedApps.";
                return;
            }

            _chromeInitialized = true;
            CustomAppsLoadingState.Visibility = Visibility.Visible;
            CustomAppsPlaceholderText.Text = $"Opening {app.Name} ({app.Url}) inside Chrome…";
            CustomAppsStatusText.Text = $"Launching {app.Name} ({app.Url})…";

            try
            {
                IntPtr hwnd = await _chromeHostService.OpenHardcodedUrlAsync(app.Url);
                if (hwnd != IntPtr.Zero)
                {
                    UpdateLayout();
                    ChromeWindowHost.AttachWindow(hwnd);
                    ChromeWindowHost.SetTabActive(ReferenceEquals(MainTabBar.SelectedItem, CustomAppsTabItem));
                    CustomAppsLoadingState.Visibility = Visibility.Collapsed;
                    CustomAppsStatusText.Text = $"Chrome App Active: {app.Name} ({app.Url})";
                }
                else
                {
                    CustomAppsPlaceholderText.Text = "Chrome launched, waiting for window handle. Click Restart Chrome if needed.";
                    CustomAppsStatusText.Text = $"Could not attach Chrome window for {app.Name}.";
                }
            }
            catch (Exception ex)
            {
                CustomAppsPlaceholderText.Text = $"Failed to open Chrome: {ex.Message}";
                CustomAppsStatusText.Text = $"Chrome error: {ex.Message}";
            }
        }

        private async void OpenHardcodedAppButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: HardcodedChromeApp app })
            {
                await LaunchHardcodedAppInChromeAsync(app);
            }
        }

        private async void RestartChromeButton_Click(object sender, RoutedEventArgs e)
        {
            ChromeWindowHost.Detach(closeHostedWindow: true);
            _chromeHostService.CloseChrome();
            _chromeInitialized = false;
            await Task.Delay(250);
            await LaunchHardcodedAppInChromeAsync(CustomAppsConfig.DefaultApp);
        }

        private void CloseChromeButton_Click(object sender, RoutedEventArgs e)
        {
            ChromeWindowHost.Detach(closeHostedWindow: true);
            _chromeHostService.CloseChrome();
            _chromeInitialized = false;
            CustomAppsLoadingState.Visibility = Visibility.Visible;
            CustomAppsPlaceholderText.Text = "Chrome closed. Click a hardcoded app button above (e.g., Gmail) to reopen.";
            CustomAppsStatusText.Text = "Chrome closed";
        }

        #endregion

        #region My App Tab: Folder Selection, Gallery, and BiRefNet + BEN2 Background Removal

        private BackgroundRemovalMode SelectedMode =>
            (ModeComboBox.SelectedItem as BackgroundRemovalModeOption)?.Mode
            ?? BackgroundRemovalMode.PairedHighResMatting;

        private void RefreshModelAvailabilityStatus()
        {
            var required = ModelCatalog.GetRequiredModels(SelectedMode);
            var missing = ModelDownloadService.GetMissingModels(required);
            int readyCount = ModelCatalog.AllModels.Count(m => ModelCatalog.IsModelPresent(m.Kind));

            if (missing.Count == 0)
            {
                ModelStatusIcon.Glyph = "\uE73E";
                ModelStatusText.Text = $"{readyCount}/{ModelCatalog.AllModels.Length} Models Ready";
                DownloadModelsButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                ModelStatusIcon.Glyph = "\uE7BA";
                ModelStatusText.Text = $"{missing.Count} Missing ({readyCount}/{ModelCatalog.AllModels.Length} Ready)";
                DownloadModelsButton.Visibility = Visibility.Visible;
            }
        }

        private void ModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RefreshModelAvailabilityStatus();
        }

        private async void SelectFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var window = App.MainWindow;
            if (window is null)
                return;

            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                ViewMode = PickerViewMode.Thumbnail
            };
            picker.FileTypeFilter.Add("*");

            var hwnd = WindowNative.GetWindowHandle(window);
            InitializeWithWindow.Initialize(picker, hwnd);

            StorageFolder? folder = await picker.PickSingleFolderAsync();
            if (folder is null)
                return;

            await LoadFolderAsync(folder.Path);
        }

        private async void RefreshFolderButton_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_currentFolderPath) && Directory.Exists(_currentFolderPath))
            {
                await LoadFolderAsync(_currentFolderPath);
            }
        }

        private async Task LoadFolderAsync(string folderPath)
        {
            _folderLoadCts?.Cancel();
            _folderLoadCts = new CancellationTokenSource();
            var ct = _folderLoadCts.Token;

            _currentFolderPath = folderPath;
            _photos.Clear();
            _cutoutCache.Clear();
            _selectedPhoto = null;
            _selectedOriginalImage = null;
            _selectedCutoutResult = null;
            UpdateSelectedStageUi();

            FolderPathText.Text = folderPath;
            RefreshFolderButton.IsEnabled = true;

            try
            {
                var files = await Task.Run(() =>
                {
                    return Directory.EnumerateFiles(folderPath)
                        .Where(f => SupportedExtensions.Contains(Path.GetExtension(f)))
                        .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .Select(f => new FileInfo(f))
                        .ToList();
                }, ct);

                string cutoutsDir = Path.Combine(folderPath, "_cutouts");

                foreach (var fi in files)
                {
                    var item = new PhotoItem(fi.FullName, fi.Length);
                    var expectedCutout = Path.Combine(cutoutsDir, Path.GetFileNameWithoutExtension(fi.Name) + "_cutout.png");
                    if (File.Exists(expectedCutout))
                    {
                        item.CutoutPath = expectedCutout;
                    }
                    _photos.Add(item);
                }

                FolderCountText.Text = $"{_photos.Count} image{(_photos.Count == 1 ? "" : "s")} found";
                GalleryEmptyState.Visibility = _photos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                BatchProcessButton.IsEnabled = _photos.Count > 0;
                GlobalStatusText.Text = _photos.Count > 0
                    ? $"Loaded {_photos.Count} image(s) from {folderPath}"
                    : $"No supported image files found in {folderPath}";

                if (_photos.Count > 0)
                {
                    PhotosGridView.SelectedIndex = 0;
                }

                await LoadThumbnailsAsync(_photos.ToList(), ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Failed to open folder: {ex.Message}";
            }
        }

        private async Task LoadThumbnailsAsync(IReadOnlyList<PhotoItem> items, CancellationToken ct)
        {
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                    return;

                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(item.FilePath);
                    using var stream = await file.OpenAsync(FileAccessMode.Read);
                    var bmp = new BitmapImage
                    {
                        DecodePixelWidth = 280
                    };
                    await bmp.SetSourceAsync(stream);
                    item.Thumbnail = bmp;
                }
                catch
                {
                    // Skip unreadable image thumbnail gracefully
                }
            }
        }

        private async void PhotosGridView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _selectedPhoto = PhotosGridView.SelectedItem as PhotoItem;
            await LoadSelectedPhotoPreviewAsync();
        }

        private async Task LoadSelectedPhotoPreviewAsync()
        {
            if (_selectedPhoto is null)
            {
                _selectedOriginalImage = null;
                _selectedCutoutResult = null;
                UpdateSelectedStageUi();
                return;
            }

            try
            {
                var file = await StorageFile.GetFileFromPathAsync(_selectedPhoto.FilePath);
                using var stream = await file.OpenAsync(FileAccessMode.Read);
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(stream);
                _selectedOriginalImage = bmp;

                _cutoutCache.TryGetValue(_selectedPhoto.FilePath, out _selectedCutoutResult);
                UpdateSelectedStageUi();
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Could not load preview for {_selectedPhoto.FileName}: {ex.Message}";
            }
        }

        private void UpdateSelectedStageUi()
        {
            bool hasSelection = _selectedPhoto is not null;
            StageEmptyState.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
            OpenSelectedInPhotosButton.IsEnabled = hasSelection;
            RemoveBackgroundButton.IsEnabled = hasSelection;

            if (_selectedPhoto is null)
            {
                SelectedFileNameText.Text = "Select a photo to preview";
                SelectedFileMetaText.Text = "Click any photo from the folder on the left";
                SinglePreviewContainer.Visibility = Visibility.Collapsed;
                SideBySideContainer.Visibility = Visibility.Collapsed;
                SaveCutoutButton.IsEnabled = false;
                SaveWithBgButton.IsEnabled = false;
                OpenCutoutInPhotosButton.IsEnabled = false;
                ElapsedTimeBadge.Visibility = Visibility.Collapsed;
                return;
            }

            SelectedFileNameText.Text = _selectedPhoto.FileName;
            string dims = _selectedOriginalImage is not null && _selectedOriginalImage.PixelWidth > 0
                ? $"{_selectedOriginalImage.PixelWidth} × {_selectedOriginalImage.PixelHeight} px • "
                : string.Empty;
            SelectedFileMetaText.Text = $"{dims}{_selectedPhoto.Extension} • {_selectedPhoto.FileSizeDisplay}";

            bool hasCutoutResult = _selectedCutoutResult is not null;
            SaveCutoutButton.IsEnabled = hasCutoutResult;
            SaveWithBgButton.IsEnabled = hasCutoutResult;
            OpenCutoutInPhotosButton.IsEnabled = hasCutoutResult || _selectedPhoto.HasCutout;

            if (hasCutoutResult)
            {
                ElapsedTimeText.Text = $"{_selectedCutoutResult!.Elapsed.TotalSeconds:F2}s";
                ElapsedTimeBadge.Visibility = Visibility.Visible;
                InferenceTelemetryText.Text = FormatTelemetry(_selectedCutoutResult);
            }
            else
            {
                ElapsedTimeBadge.Visibility = Visibility.Collapsed;
                InferenceTelemetryText.Text = "Ready";
            }

            string viewTag = (PreviewViewModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "cutout";

            if (viewTag == "split" && hasCutoutResult)
            {
                SinglePreviewContainer.Visibility = Visibility.Collapsed;
                SideBySideContainer.Visibility = Visibility.Visible;
                OriginalCompareImage.Source = _selectedOriginalImage;
                CutoutCompareImage.Source = _selectedCutoutResult!.PreviewSource;
            }
            else
            {
                SideBySideContainer.Visibility = Visibility.Collapsed;
                SinglePreviewContainer.Visibility = Visibility.Visible;

                bool showingCutout = viewTag != "original" && hasCutoutResult;
                PreviewImage.Source = showingCutout
                    ? _selectedCutoutResult!.PreviewSource
                    : _selectedOriginalImage;

                UpdateBackdropVisibility(showingCutout);
            }
        }

        private void PreviewViewModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (IsLoaded)
                UpdateSelectedStageUi();
        }

        private BackdropKind SelectedBackdropKind
        {
            get
            {
                string tag = (BackdropCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "checker";
                return tag switch
                {
                    "dark" => BackdropKind.Dark,
                    "white" => BackdropKind.White,
                    "teal" => BackdropKind.Teal,
                    "custom" => BackdropKind.CustomImage,
                    _ => BackdropKind.Checkerboard
                };
            }
        }

        private async void BackdropCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
                return;

            if (SelectedBackdropKind == BackdropKind.CustomImage && _customBackgroundData is null)
            {
                await ImportCustomBackgroundAsync();
            }

            UpdateBackdropVisuals();
        }

        private async void ImportBackgroundButton_Click(object sender, RoutedEventArgs e)
        {
            await ImportCustomBackgroundAsync();
        }

        private async Task<bool> ImportCustomBackgroundAsync()
        {
            var window = App.MainWindow;
            if (window is null)
                return false;

            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                ViewMode = PickerViewMode.Thumbnail
            };
            foreach (string ext in SupportedExtensions)
                picker.FileTypeFilter.Add(ext);

            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
                return false;

            try
            {
                var (pixels, w, h) = await BackgroundRemovalService.DecodeImageStraightBgraAsync(file.Path);
                _customBackgroundData = new CustomBackgroundData(file.Path, file.Name, pixels, w, h);

                using var stream = await file.OpenAsync(FileAccessMode.Read);
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(stream);
                _customBackgroundBitmap = bmp;

                CustomBackdropImage.Source = bmp;
                CompareCustomBackdropImage.Source = bmp;

                // Select "Custom Image" item in BackdropCombo (index 4)
                BackdropCombo.SelectedIndex = 4;
                UpdateBackdropVisuals();
                GlobalStatusText.Text = $"Imported background: {file.Name} ({w} × {h} px)";
                return true;
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Failed to import background: {ex.Message}";
                return false;
            }
        }

        private void UpdateBackdropVisuals()
        {
            var kind = SelectedBackdropKind;
            bool isChecker = kind == BackdropKind.Checkerboard || (kind == BackdropKind.CustomImage && _customBackgroundBitmap is null);
            bool isCustom = kind == BackdropKind.CustomImage && _customBackgroundBitmap is not null;

            if (isChecker)
            {
                CheckerboardBackdropImage.Source = _checkerboardBitmap;
                CompareCheckerboardImage.Source = _checkerboardBitmap;
            }
            else if (isCustom)
            {
                CustomBackdropImage.Source = _customBackgroundBitmap;
                CompareCustomBackdropImage.Source = _customBackgroundBitmap;
            }
            else
            {
                Color bg = kind switch
                {
                    BackdropKind.White => Colors.White,
                    BackdropKind.Teal => Color.FromArgb(255, 15, 118, 110),
                    _ => Color.FromArgb(255, 24, 24, 27)
                };
                var brush = new SolidColorBrush(bg);
                SolidBackdropOverlay.Background = brush;
                CompareSolidBackdrop.Background = brush;
            }

            bool showingCutout = ((PreviewViewModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "cutout") != "original"
                                 && _selectedCutoutResult is not null;
            UpdateBackdropVisibility(showingCutout);

            CompareCheckerboardImage.Visibility = isChecker ? Visibility.Visible : Visibility.Collapsed;
            CompareCustomBackdropImage.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            CompareSolidBackdrop.Visibility = (!isChecker && !isCustom) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateBackdropVisibility(bool showingCutout)
        {
            if (!showingCutout)
            {
                CheckerboardBackdropImage.Visibility = Visibility.Collapsed;
                CustomBackdropImage.Visibility = Visibility.Collapsed;
                SolidBackdropOverlay.Visibility = Visibility.Collapsed;
                return;
            }

            var kind = SelectedBackdropKind;
            bool isChecker = kind == BackdropKind.Checkerboard || (kind == BackdropKind.CustomImage && _customBackgroundBitmap is null);
            bool isCustom = kind == BackdropKind.CustomImage && _customBackgroundBitmap is not null;

            CheckerboardBackdropImage.Visibility = isChecker ? Visibility.Visible : Visibility.Collapsed;
            CustomBackdropImage.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            SolidBackdropOverlay.Visibility = (!isChecker && !isCustom) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BuildCheckerboardBackdrop()
        {
            const int size = 512;
            const int cell = 16;
            var wb = new WriteableBitmap(size, size);
            var pixels = new byte[size * size * 4];

            for (int y = 0; y < size; y++)
            {
                int cy = (y / cell) & 1;
                for (int x = 0; x < size; x++)
                {
                    int cx = (x / cell) & 1;
                    byte v = (cx ^ cy) == 0 ? (byte)56 : (byte)38;
                    int p = (y * size + x) * 4;
                    pixels[p] = v;
                    pixels[p + 1] = v;
                    pixels[p + 2] = v;
                    pixels[p + 3] = 255;
                }
            }

            using var stream = wb.PixelBuffer.AsStream();
            stream.Write(pixels, 0, pixels.Length);
            _checkerboardBitmap = wb;
        }

        private async void OpenCardInPhotos_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: PhotoItem item })
            {
                await OpenFileInPhotoTabAsync(item.FilePath, item.FileName);
            }
        }

        private async void OpenSelectedInPhotosButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPhoto is null)
                return;

            await OpenFileInPhotoTabAsync(_selectedPhoto.FilePath, _selectedPhoto.FileName);
        }

        private async void DownloadModelsButton_Click(object sender, RoutedEventArgs e)
        {
            await EnsureSelectedModelsDownloadedAsync();
        }

        private async Task<bool> EnsureSelectedModelsDownloadedAsync()
        {
            var required = ModelCatalog.GetRequiredModels(SelectedMode);
            var missing = ModelDownloadService.GetMissingModels(required);
            if (missing.Count == 0)
                return true;

            DownloadModelsButton.IsEnabled = false;
            GlobalProgressBar.Visibility = Visibility.Visible;
            GlobalProgressBar.IsIndeterminate = false;
            GlobalProgressBar.Value = 0;

            try
            {
                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    GlobalProgressBar.Value = p.Percentage;
                    GlobalStatusText.Text = $"Downloading {p.ModelName} ({p.CurrentIndex}/{p.TotalCount}): {p.Percentage:F1}%";
                });

                await _downloadService.EnsureModelsAsync(required, progress);
                RefreshModelAvailabilityStatus();
                GlobalStatusText.Text = "All required models downloaded and ready.";
                return true;
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Model download failed: {ex.Message}";
                return false;
            }
            finally
            {
                GlobalProgressBar.Visibility = Visibility.Collapsed;
                DownloadModelsButton.IsEnabled = true;
            }
        }

        private async void RemoveBackgroundButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPhoto is null)
                return;

            if (!await EnsureSelectedModelsDownloadedAsync())
                return;

            var target = _selectedPhoto;
            var mode = SelectedMode;
            bool useGpu = UseGpuCheckBox.IsChecked ?? true;
            bool refineEdges = RefineEdgesCheckBox.IsChecked ?? true;

            _inferenceCts?.Cancel();
            _inferenceCts = new CancellationTokenSource();
            var ct = _inferenceCts.Token;

            SetBusy(true, "Preparing BiRefNet + BEN2 pipeline…");
            try
            {
                var statusProgress = new Progress<string>(msg =>
                {
                    BusyStatusText.Text = msg;
                    GlobalStatusText.Text = msg;
                });

                var result = await _bgService.RemoveBackgroundAsync(
                    target.FilePath,
                    mode,
                    useGpu,
                    refineEdges,
                    statusProgress,
                    ct);

                _cutoutCache[target.FilePath] = result;

                string autoSavePath = GetDefaultCutoutPath(target.FilePath);
                await BackgroundRemovalService.SaveCutoutPngAsync(result, autoSavePath);
                target.CutoutPath = autoSavePath;

                if (_selectedPhoto == target)
                {
                    _selectedCutoutResult = result;
                    if (((PreviewViewModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "original")
                    {
                        PreviewViewModeCombo.SelectedIndex = 0;
                    }
                    UpdateSelectedStageUi();
                }

                InferenceTelemetryText.Text = FormatTelemetry(result);
                GlobalStatusText.Text = $"Background removed in {result.Elapsed.TotalSeconds:F2}s → saved to {autoSavePath}";
            }
            catch (OperationCanceledException)
            {
                GlobalStatusText.Text = "Background removal cancelled.";
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Background removal failed: {ex.Message}";
                InferenceTelemetryText.Text = "Error";
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async void BatchProcessButton_Click(object sender, RoutedEventArgs e)
        {
            if (_photos.Count == 0)
                return;

            if (!await EnsureSelectedModelsDownloadedAsync())
                return;

            var mode = SelectedMode;
            bool useGpu = UseGpuCheckBox.IsChecked ?? true;
            bool refineEdges = RefineEdgesCheckBox.IsChecked ?? true;

            _inferenceCts?.Cancel();
            _inferenceCts = new CancellationTokenSource();
            var ct = _inferenceCts.Token;

            SetBusy(true, $"Batch processing {_photos.Count} photos…");
            GlobalProgressBar.Visibility = Visibility.Visible;
            GlobalProgressBar.IsIndeterminate = false;
            GlobalProgressBar.Value = 0;

            int completed = 0;
            try
            {
                var items = _photos.ToList();
                for (int i = 0; i < items.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = items[i];
                    BusyStatusText.Text = $"Processing {i + 1}/{items.Count}: {item.FileName}";

                    var result = await _bgService.RemoveBackgroundAsync(
                        item.FilePath,
                        mode,
                        useGpu,
                        refineEdges,
                        new Progress<string>(m => GlobalStatusText.Text = $"[{i + 1}/{items.Count}] {m}"),
                        ct);

                    _cutoutCache[item.FilePath] = result;
                    string outPath = GetDefaultCutoutPath(item.FilePath);
                    await BackgroundRemovalService.SaveCutoutPngAsync(result, outPath);
                    item.CutoutPath = outPath;
                    completed++;

                    if (_selectedPhoto == item)
                    {
                        _selectedCutoutResult = result;
                        UpdateSelectedStageUi();
                    }

                    GlobalProgressBar.Value = (i + 1) * 100.0 / items.Count;
                }

                GlobalStatusText.Text = $"Batch complete: {completed}/{items.Count} cutouts saved in _cutouts\\";
            }
            catch (OperationCanceledException)
            {
                GlobalStatusText.Text = $"Batch cancelled after {completed} photo(s).";
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Batch error: {ex.Message}";
            }
            finally
            {
                GlobalProgressBar.Visibility = Visibility.Collapsed;
                SetBusy(false);
            }
        }

        private async void SaveCutoutButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPhoto is null || _selectedCutoutResult is null)
                return;

            var window = App.MainWindow;
            if (window is null)
                return;

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = Path.GetFileNameWithoutExtension(_selectedPhoto.FileName) + "_cutout"
            };
            picker.FileTypeChoices.Add("PNG Image (Transparent)", [".png"]);

            var hwnd = WindowNative.GetWindowHandle(window);
            InitializeWithWindow.Initialize(picker, hwnd);

            StorageFile? file = await picker.PickSaveFileAsync();
            if (file is null)
                return;

            await BackgroundRemovalService.SaveCutoutPngAsync(_selectedCutoutResult, file.Path);
            _selectedPhoto.CutoutPath = file.Path;
            OpenCutoutInPhotosButton.IsEnabled = true;
            GlobalStatusText.Text = $"Saved transparent cutout PNG to {file.Path}";
        }

        private async void SaveWithBgButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPhoto is null || _selectedCutoutResult is null)
                return;

            var backdrop = SelectedBackdropKind;
            if (backdrop == BackdropKind.CustomImage && _customBackgroundData is null)
            {
                if (!await ImportCustomBackgroundAsync())
                    return;
                backdrop = SelectedBackdropKind;
            }

            var window = App.MainWindow;
            if (window is null)
                return;

            string bgSuffix = backdrop switch
            {
                BackdropKind.CustomImage => "custom_bg",
                BackdropKind.White => "white_bg",
                BackdropKind.Dark => "dark_bg",
                BackdropKind.Teal => "teal_bg",
                _ => "checker_bg"
            };

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = $"{Path.GetFileNameWithoutExtension(_selectedPhoto.FileName)}_{bgSuffix}"
            };
            picker.FileTypeChoices.Add("PNG Image", [".png"]);
            picker.FileTypeChoices.Add("JPEG Image", [".jpg", ".jpeg"]);

            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            StorageFile? file = await picker.PickSaveFileAsync();
            if (file is null)
                return;

            await BackgroundRemovalService.SaveCompositedImageAsync(
                _selectedCutoutResult,
                file.Path,
                backdrop,
                _customBackgroundData);

            GlobalStatusText.Text = $"Saved image with {backdrop} background to {file.Path}";
        }

        private static string FormatTelemetry(BackgroundRemovalResult r)
        {
            var parts = new List<string>();
            if (r.BiRefNetElapsed is { } b) parts.Add($"BiRefNet {b.TotalSeconds:F2}s");
            if (r.Ben2Elapsed is { } n) parts.Add($"BEN2 {n.TotalSeconds:F2}s");
            if (r.PostprocessElapsed is { } p) parts.Add($"Refine {p.TotalSeconds:F2}s");
            string breakdown = parts.Count > 0 ? $" ({string.Join(" + ", parts)})" : string.Empty;
            return $"{r.ModelSummary} • {r.ExecutionProvider} • {r.Elapsed.TotalSeconds:F2}s{breakdown}";
        }

        private async void OpenCutoutInPhotosButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPhoto?.CutoutPath is not { } cutoutPath || !File.Exists(cutoutPath))
                return;

            await OpenFileInPhotoTabAsync(cutoutPath, Path.GetFileName(cutoutPath));
        }

        private static string GetDefaultCutoutPath(string sourcePath)
        {
            string dir = Path.GetDirectoryName(sourcePath) ?? AppContext.BaseDirectory;
            string cutoutsDir = Path.Combine(dir, "_cutouts");
            return Path.Combine(cutoutsDir, Path.GetFileNameWithoutExtension(sourcePath) + "_cutout.png");
        }

        private void SetBusy(bool busy, string? message = null)
        {
            BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrEmpty(message))
                BusyStatusText.Text = message;

            SelectFolderButton.IsEnabled = !busy;
            RefreshFolderButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(_currentFolderPath);
            BatchProcessButton.IsEnabled = !busy && _photos.Count > 0;
            RemoveBackgroundButton.IsEnabled = !busy && _selectedPhoto is not null;
        }

        #endregion
    }
}
