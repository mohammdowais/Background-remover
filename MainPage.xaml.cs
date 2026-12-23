using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using testing_in_app.Configuration;
using testing_in_app.Models;
using testing_in_app.Services;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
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
        private readonly ObservableCollection<ModelCatalogItem> _modelItems = [];
        private readonly BackgroundRemovalService _bgService = new();
        private readonly ModelDownloadService _downloadService = new();
        private readonly ChromeHostService _chromeHostService = new();
        private readonly OfficeHostService _excelHostService = new(OfficeAppKind.Excel);
        private readonly OfficeHostService _wordHostService = new(OfficeAppKind.Word);
        private readonly Dictionary<string, BackgroundRemovalResult> _cutoutCache = new(StringComparer.OrdinalIgnoreCase);

        private string? _currentFolderPath;
        private string? _lastPhotosFilePath;
        private PhotoItem? _selectedPhoto;
        private BitmapImage? _selectedOriginalImage;
        private BackgroundRemovalResult? _selectedCutoutResult;
        private CustomBackgroundData? _customBackgroundData;
        private BitmapImage? _customBackgroundBitmap;
        private MaskBrushEditor? _activeBrushEditor;
        private bool _isBrushing;
        private bool _isPanning;
        private Windows.Foundation.Point _lastBrushImgPoint;
        private Windows.Foundation.Point? _lastCursorDipPoint;
        private Windows.Foundation.Point? _pendingBrushDipPoint;
        private long _lastPaintTickMs;
        private Windows.Foundation.Point _panStartPoint;
        private double _panStartHOffset;
        private double _panStartVOffset;
        private CancellationTokenSource? _folderLoadCts;
        private CancellationTokenSource? _inferenceCts;
        private CancellationTokenSource? _brushCommitDebounceCts;
        private WriteableBitmap? _checkerboardBitmap;
        private bool _chromeInitialized;
        private bool _printersLoaded;
        private bool _excelInitialized;
        private bool _wordInitialized;

        public MainPage()
        {
            InitializeComponent();

            PhotosGridView.ItemsSource = _photos;
            ModeComboBox.ItemsSource = ModelCatalog.ModeOptions;
            ModeComboBox.SelectedIndex = 0;
            HardcodedAppsButtons.ItemsSource = CustomAppsConfig.AllowedApps;

            foreach (var def in ModelCatalog.AllModels)
            {
                _modelItems.Add(new ModelCatalogItem(def));
            }
            ModelsCatalogControl.ItemsSource = _modelItems;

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
                ExcelWindowHost.InitializeOwner(win);
                WordWindowHost.InitializeOwner(win);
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
                CustomAppsPlaceholderText.Text = "Chrome closed. Click a hardcoded app button above (e.g., Zoho Mail) to reopen.";
                CustomAppsStatusText.Text = "Chrome closed";
            };

            ExcelWindowHost.HostedWindowClosed += (_, _) =>
            {
                _excelInitialized = false;
                ExcelLoadingState.Visibility = Visibility.Visible;
                ExcelPlaceholderText.Text = "Excel closed. Click New / Focus Excel or Open Workbook to reopen.";
                ExcelStatusText.Text = "Excel closed";
            };

            WordWindowHost.HostedWindowClosed += (_, _) =>
            {
                _wordInitialized = false;
                WordLoadingState.Visibility = Visibility.Visible;
                WordPlaceholderText.Text = "Word closed. Click New / Focus Word or Open Document to reopen.";
                WordStatusText.Text = "Word closed";
            };

            RefreshModelAvailabilityStatus();
            RefreshModelsCatalogUi();
        }

        private void MainPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _folderLoadCts?.Cancel();
            _inferenceCts?.Cancel();
            _brushCommitDebounceCts?.Cancel();
            PhotoWindowHost.Detach(closeHostedWindow: true);
            ChromeWindowHost.Detach(closeHostedWindow: true);
            ExcelWindowHost.Detach(closeHostedWindow: true);
            WordWindowHost.Detach(closeHostedWindow: true);
            _chromeHostService.Dispose();
            _excelHostService.Dispose();
            _wordHostService.Dispose();
            _bgService.Dispose();
        }

        #region Tab Switching & External Window Hosting (Photo, Chrome, PrinterInfo, Excel, Word, Models)

        private async void MainTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (!IsLoaded)
                return;

            var selectedTab = sender.SelectedItem;
            bool isMyApp = ReferenceEquals(selectedTab, MyAppTabItem);
            bool isPhotoTab = ReferenceEquals(selectedTab, PhotoTabItem);
            bool isCustomAppsTab = ReferenceEquals(selectedTab, CustomAppsTabItem);
            bool isPrinterTab = ReferenceEquals(selectedTab, PrinterInfoTabItem);
            bool isExcelTab = ReferenceEquals(selectedTab, ExcelTabItem);
            bool isWordTab = ReferenceEquals(selectedTab, WordTabItem);
            bool isModelsTab = ReferenceEquals(selectedTab, ModelsTabItem);

            MyAppTabPanel.Visibility = isMyApp ? Visibility.Visible : Visibility.Collapsed;
            PhotoTabPanel.Visibility = isPhotoTab ? Visibility.Visible : Visibility.Collapsed;
            CustomAppsTabPanel.Visibility = isCustomAppsTab ? Visibility.Visible : Visibility.Collapsed;
            PrinterInfoTabPanel.Visibility = isPrinterTab ? Visibility.Visible : Visibility.Collapsed;
            ExcelTabPanel.Visibility = isExcelTab ? Visibility.Visible : Visibility.Collapsed;
            WordTabPanel.Visibility = isWordTab ? Visibility.Visible : Visibility.Collapsed;
            ModelsTabPanel.Visibility = isModelsTab ? Visibility.Visible : Visibility.Collapsed;

            UpdateLayout();

            PhotoWindowHost.SetTabActive(isPhotoTab);
            ChromeWindowHost.SetTabActive(isCustomAppsTab);
            ExcelWindowHost.SetTabActive(isExcelTab);
            WordWindowHost.SetTabActive(isWordTab);

            if (isCustomAppsTab && !_chromeInitialized)
            {
                await LaunchHardcodedAppInChromeAsync(CustomAppsConfig.DefaultApp);
            }
            else if (isPrinterTab && !_printersLoaded)
            {
                await RefreshPrintersAsync();
            }
            else if (isExcelTab && !_excelInitialized)
            {
                await LaunchExcelAsync(null);
            }
            else if (isWordTab && !_wordInitialized)
            {
                await LaunchWordAsync(null);
            }
            else if (isModelsTab)
            {
                RefreshModelsCatalogUi();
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
                _activeBrushEditor = null;
                DeactivateBrushToggles();
                PreviewScrollViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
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
                MaskBrushToolbar.Visibility = Visibility.Collapsed;
                BrushCursorEllipse.Visibility = Visibility.Collapsed;
                UpdateMetadataDisplay();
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
            MaskBrushToolbar.Visibility = hasCutoutResult ? Visibility.Visible : Visibility.Collapsed;
            UndoBrushButton.IsEnabled = _activeBrushEditor?.CanUndo ?? false;

            if (hasCutoutResult)
            {
                ElapsedTimeText.Text = $"{_selectedCutoutResult!.Elapsed.TotalSeconds:F2}s";
                ElapsedTimeBadge.Visibility = Visibility.Visible;
            }
            else
            {
                ElapsedTimeBadge.Visibility = Visibility.Collapsed;
            }
            UpdateMetadataDisplay();

            string viewTag = (PreviewViewModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "cutout";

            if (viewTag == "split" && hasCutoutResult)
            {
                SinglePreviewContainer.Visibility = Visibility.Collapsed;
                SideBySideContainer.Visibility = Visibility.Visible;
                OriginalCompareImage.Source = _selectedOriginalImage;
                CutoutCompareImage.Source = _selectedCutoutResult!.PreviewSource;
                BrushCursorEllipse.Visibility = Visibility.Collapsed;
            }
            else
            {
                SideBySideContainer.Visibility = Visibility.Collapsed;
                SinglePreviewContainer.Visibility = Visibility.Visible;

                if (PreviewScrollViewer.ViewportWidth > 32 && PreviewScrollViewer.ViewportHeight > 32)
                {
                    BrushSurfaceGrid.Width = PreviewScrollViewer.ViewportWidth;
                    BrushSurfaceGrid.Height = PreviewScrollViewer.ViewportHeight;
                }

                bool showingCutout = viewTag != "original" && hasCutoutResult;
                if (showingCutout && IsBrushActive && _activeBrushEditor is not null)
                {
                    PreviewImage.Source = _activeBrushEditor.LivePreviewBitmap;
                }
                else
                {
                    PreviewImage.Source = showingCutout
                        ? _selectedCutoutResult!.PreviewSource
                        : _selectedOriginalImage;
                }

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
                bool printMeta = ShowMetadataCheckBox.IsChecked ?? true;
                await BackgroundRemovalService.SaveCutoutPngAsync(result, autoSavePath, includeMetadataStrip: printMeta);
                target.CutoutPath = autoSavePath;

                if (_selectedPhoto == target)
                {
                    _selectedCutoutResult = result;
                    _activeBrushEditor = null;
                    DeactivateBrushToggles();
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
                    bool printMeta = ShowMetadataCheckBox.IsChecked ?? true;
                    await BackgroundRemovalService.SaveCutoutPngAsync(result, outPath, includeMetadataStrip: printMeta);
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

            bool printMeta = ShowMetadataCheckBox.IsChecked ?? true;
            await BackgroundRemovalService.SaveCutoutPngAsync(_selectedCutoutResult, file.Path, includeMetadataStrip: printMeta);
            _selectedPhoto.CutoutPath = file.Path;
            OpenCutoutInPhotosButton.IsEnabled = true;
            GlobalStatusText.Text = printMeta
                ? $"Saved transparent cutout PNG with metadata to {file.Path}"
                : $"Saved transparent cutout PNG to {file.Path}";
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

            bool printMeta = ShowMetadataCheckBox.IsChecked ?? true;
            await BackgroundRemovalService.SaveCompositedImageAsync(
                _selectedCutoutResult,
                file.Path,
                backdrop,
                _customBackgroundData,
                includeMetadataStrip: printMeta);

            GlobalStatusText.Text = printMeta
                ? $"Saved image with {backdrop} background and metadata to {file.Path}"
                : $"Saved image with {backdrop} background to {file.Path}";
        }

        private void ShowMetadataCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (IsLoaded)
                UpdateMetadataDisplay();
        }

        private void UpdateMetadataDisplay()
        {
            bool showMetadata = ShowMetadataCheckBox.IsChecked ?? true;
            if (!showMetadata || _selectedCutoutResult is null)
            {
                MetadataBanner.Visibility = Visibility.Collapsed;
                return;
            }

            MetadataBanner.Visibility = Visibility.Visible;
            InferenceTelemetryText.Text = FormatTelemetry(_selectedCutoutResult);
        }

        private static string FormatTelemetry(BackgroundRemovalResult r)
        {
            var stageParts = new List<string>();
            if (r.BiRefNetElapsed is { } b) stageParts.Add($"BiRefNet {b.TotalSeconds:F2}s");
            if (r.Ben2Elapsed is { } n) stageParts.Add($"BEN2 {n.TotalSeconds:F2}s");
            if (r.PostprocessElapsed is { } p) stageParts.Add($"Refine {p.TotalSeconds:F2}s");
            string breakdown = stageParts.Count > 0 ? $" ({string.Join(" + ", stageParts)})" : string.Empty;

            string dmlStatus = r.DirectMlRequested
                ? $"DirectML GPU: Enabled ({r.ExecutionProvider})"
                : $"DirectML GPU: Disabled ({r.ExecutionProvider})";
            string refineStatus = r.RefineEdgesEnabled
                ? "Refine Edge Colors: Enabled"
                : "Refine Edge Colors: Disabled";

            return $"Pipeline: {r.ModelSummary}   |   Time Taken: {r.Elapsed.TotalSeconds:F2}s{breakdown}   |   {dmlStatus}   |   {refineStatus}";
        }

        #region Preview Zoom & Pan

        private void PreviewScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (PreviewScrollViewer.ViewportWidth > 32 && PreviewScrollViewer.ViewportHeight > 32)
            {
                BrushSurfaceGrid.Width = PreviewScrollViewer.ViewportWidth;
                BrushSurfaceGrid.Height = PreviewScrollViewer.ViewportHeight;
            }
        }

        private void PreviewScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (ZoomLevelText is not null)
            {
                ZoomLevelText.Text = $"{Math.Round(PreviewScrollViewer.ZoomFactor * 100)}%";
            }
            if (_lastCursorDipPoint is { } lastPt && IsBrushActive)
            {
                UpdateBrushCursorVisual(lastPt);
            }
        }

        private void ZoomInButton_Click(object sender, RoutedEventArgs e) =>
            SetZoomCentered(Math.Clamp(PreviewScrollViewer.ZoomFactor * 1.35f, 1.0f, 8.0f));

        private void ZoomOutButton_Click(object sender, RoutedEventArgs e) =>
            SetZoomCentered(Math.Clamp(PreviewScrollViewer.ZoomFactor / 1.35f, 1.0f, 8.0f));

        private void ZoomResetButton_Click(object sender, RoutedEventArgs e) =>
            PreviewScrollViewer.ChangeView(0, 0, 1.0f);

        private void SetZoomCentered(float targetZoom)
        {
            float oldZoom = PreviewScrollViewer.ZoomFactor;
            if (Math.Abs(targetZoom - oldZoom) < 0.01f)
                return;

            double vpW = PreviewScrollViewer.ViewportWidth;
            double vpH = PreviewScrollViewer.ViewportHeight;
            double centerX = (PreviewScrollViewer.HorizontalOffset + vpW * 0.5) / oldZoom;
            double centerY = (PreviewScrollViewer.VerticalOffset + vpH * 0.5) / oldZoom;

            double newH = Math.Max(0, centerX * targetZoom - vpW * 0.5);
            double newV = Math.Max(0, centerY * targetZoom - vpH * 0.5);
            PreviewScrollViewer.ChangeView(newH, newV, targetZoom);
        }

        private void BrushSurfaceGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(PreviewScrollViewer);
            int delta = point.Properties.MouseWheelDelta;
            if (delta == 0)
                return;

            e.Handled = true;

            float oldZoom = PreviewScrollViewer.ZoomFactor;
            float factor = delta > 0 ? 1.2f : (1f / 1.2f);
            float newZoom = Math.Clamp(oldZoom * factor, 1.0f, 8.0f);
            if (Math.Abs(newZoom - oldZoom) < 0.01f)
                return;

            var cursorInViewport = point.Position;
            double contentX = (PreviewScrollViewer.HorizontalOffset + cursorInViewport.X) / oldZoom;
            double contentY = (PreviewScrollViewer.VerticalOffset + cursorInViewport.Y) / oldZoom;

            double newH = Math.Max(0, contentX * newZoom - cursorInViewport.X);
            double newV = Math.Max(0, contentY * newZoom - cursorInViewport.Y);
            PreviewScrollViewer.ChangeView(newH, newV, newZoom, disableAnimation: true);
        }

        #endregion

        #region Interactive Add / Remove Mask Brush

        private bool IsBrushActive =>
            (AddMaskBrushToggle.IsChecked ?? false) || (RemoveMaskBrushToggle.IsChecked ?? false);

        private MaskBrushAction ActiveBrushAction =>
            (AddMaskBrushToggle.IsChecked ?? false) ? MaskBrushAction.Add : MaskBrushAction.Remove;

        private void DeactivateBrushToggles()
        {
            AddMaskBrushToggle.IsChecked = false;
            RemoveMaskBrushToggle.IsChecked = false;
            BrushCursorEllipse.Visibility = Visibility.Collapsed;
        }

        private void AddMaskBrushToggle_Checked(object sender, RoutedEventArgs e)
        {
            if (RemoveMaskBrushToggle.IsChecked ?? false)
                RemoveMaskBrushToggle.IsChecked = false;

            ActivateBrushEditor(MaskBrushAction.Add);
        }

        private void RemoveMaskBrushToggle_Checked(object sender, RoutedEventArgs e)
        {
            if (AddMaskBrushToggle.IsChecked ?? false)
                AddMaskBrushToggle.IsChecked = false;

            ActivateBrushEditor(MaskBrushAction.Remove);
        }

        private void BrushToggle_Unchecked(object sender, RoutedEventArgs e)
        {
            if (!IsBrushActive)
            {
                BrushCursorEllipse.Visibility = Visibility.Collapsed;
                UpdateSelectedStageUi();
            }
        }

        private void ActivateBrushEditor(MaskBrushAction action)
        {
            if (_selectedCutoutResult is null)
                return;

            _activeBrushEditor ??= new MaskBrushEditor(_selectedCutoutResult);

            if (((PreviewViewModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) != "cutout")
            {
                PreviewViewModeCombo.SelectedIndex = 0;
            }

            BrushCursorEllipse.Stroke = new SolidColorBrush(
                action == MaskBrushAction.Add
                    ? Color.FromArgb(255, 34, 197, 94)
                    : Color.FromArgb(255, 239, 68, 68));

            PreviewImage.Source = _activeBrushEditor.LivePreviewBitmap;
            UndoBrushButton.IsEnabled = _activeBrushEditor.CanUndo;
            GlobalStatusText.Text = action == MaskBrushAction.Add
                ? "Add Mask brush active — drag to restore foreground, Mouse Wheel to zoom, Right-drag to pan."
                : "Remove Mask brush active — drag to erase background, Mouse Wheel to zoom, Right-drag to pan.";
        }

        private void BrushSizeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (BrushSizeValueText is not null)
                BrushSizeValueText.Text = $"{(int)Math.Round(e.NewValue)}px";

            if (_lastCursorDipPoint is { } lastPt && IsBrushActive)
            {
                UpdateBrushCursorVisual(lastPt);
            }
        }

        private void BrushSurfaceGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(PreviewScrollViewer).Properties;

            // Right-button or Middle-button drag pans the zoomed image cleanly even while Brush Mode is active.
            if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
            {
                _isPanning = true;
                _panStartPoint = e.GetCurrentPoint(PreviewScrollViewer).Position;
                _panStartHOffset = PreviewScrollViewer.HorizontalOffset;
                _panStartVOffset = PreviewScrollViewer.VerticalOffset;
                BrushSurfaceGrid.CapturePointer(e.Pointer);
                return;
            }

            if (!IsBrushActive || _activeBrushEditor is null || _selectedCutoutResult is null || !props.IsLeftButtonPressed)
                return;

            var pt = e.GetCurrentPoint(BrushSurfaceGrid).Position;
            _lastCursorDipPoint = pt;
            if (!TryMapPointerToImage(pt, out double imgX, out double imgY, out double fitScale))
                return;

            _isBrushing = true;
            _pendingBrushDipPoint = null;
            _lastPaintTickMs = Environment.TickCount64;
            BrushSurfaceGrid.CapturePointer(e.Pointer);
            _activeBrushEditor.BeginStroke();

            double zoom = Math.Max(1.0, PreviewScrollViewer.ZoomFactor);
            double radiusPx = (BrushSizeSlider.Value * 0.5) / (fitScale * zoom);
            double hardness = BrushHardnessSlider.Value / 100.0;
            _activeBrushEditor.PaintStrokeSegment(imgX, imgY, imgX, imgY, radiusPx, hardness, ActiveBrushAction);
            _lastBrushImgPoint = new Windows.Foundation.Point(imgX, imgY);
            UpdateBrushCursorVisual(pt);
        }

        private void BrushSurfaceGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_isPanning)
            {
                var panPt = e.GetCurrentPoint(PreviewScrollViewer).Position;
                double dx = panPt.X - _panStartPoint.X;
                double dy = panPt.Y - _panStartPoint.Y;
                PreviewScrollViewer.ChangeView(
                    Math.Max(0, _panStartHOffset - dx),
                    Math.Max(0, _panStartVOffset - dy),
                    null,
                    disableAnimation: true);
                return;
            }

            if (!IsBrushActive || _activeBrushEditor is null)
            {
                BrushCursorEllipse.Visibility = Visibility.Collapsed;
                return;
            }

            var pt = e.GetCurrentPoint(BrushSurfaceGrid).Position;
            _lastCursorDipPoint = pt;
            UpdateBrushCursorVisual(pt);

            if (!_isBrushing)
                return;

            // Coalesce/throttle high-frequency pointer events to ~60fps (16ms) for buttery performance
            long now = Environment.TickCount64;
            if (now - _lastPaintTickMs < 16)
            {
                _pendingBrushDipPoint = pt;
                return;
            }

            _lastPaintTickMs = now;
            _pendingBrushDipPoint = null;
            PaintSegmentToPointer(pt);
        }

        private void BrushSurfaceGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isPanning)
            {
                _isPanning = false;
                BrushSurfaceGrid.ReleasePointerCapture(e.Pointer);
                return;
            }

            if (!_isBrushing)
                return;

            if (_pendingBrushDipPoint is { } pendingPt)
            {
                _pendingBrushDipPoint = null;
                PaintSegmentToPointer(pendingPt);
            }

            _isBrushing = false;
            BrushSurfaceGrid.ReleasePointerCapture(e.Pointer);
            ScheduleDebouncedBrushCommit();
        }

        private void PaintSegmentToPointer(Windows.Foundation.Point pt)
        {
            if (_activeBrushEditor is null)
                return;

            if (!TryMapPointerToImage(pt, out double imgX, out double imgY, out double fitScale))
                return;

            double zoom = Math.Max(1.0, PreviewScrollViewer.ZoomFactor);
            double radiusPx = (BrushSizeSlider.Value * 0.5) / (fitScale * zoom);
            double hardness = BrushHardnessSlider.Value / 100.0;
            _activeBrushEditor.PaintStrokeSegment(
                _lastBrushImgPoint.X, _lastBrushImgPoint.Y,
                imgX, imgY,
                radiusPx, hardness, ActiveBrushAction);

            _lastBrushImgPoint = new Windows.Foundation.Point(imgX, imgY);
        }

        private void BrushSurfaceGrid_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (!_isBrushing && !_isPanning)
            {
                _lastCursorDipPoint = null;
                BrushCursorEllipse.Visibility = Visibility.Collapsed;
            }
        }

        private void UndoBrushButton_Click(object sender, RoutedEventArgs e)
        {
            if (_activeBrushEditor is null || !_activeBrushEditor.Undo())
                return;

            UndoBrushButton.IsEnabled = _activeBrushEditor.CanUndo;
            ScheduleDebouncedBrushCommit();
            GlobalStatusText.Text = "Undid last mask brush stroke.";
        }

        private void ResetMaskButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedCutoutResult is null)
                return;

            _activeBrushEditor ??= new MaskBrushEditor(_selectedCutoutResult);
            _activeBrushEditor.ResetToOriginalMask();
            UndoBrushButton.IsEnabled = _activeBrushEditor.CanUndo;
            ScheduleDebouncedBrushCommit();
            GlobalStatusText.Text = "Mask reset to original AI cutout.";
        }

        private async void ScheduleDebouncedBrushCommit()
        {
            _brushCommitDebounceCts?.Cancel();
            var cts = new CancellationTokenSource();
            _brushCommitDebounceCts = cts;

            try
            {
                await Task.Delay(300, cts.Token);
                await CommitActiveBrushEditsAsync();
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer stroke/undo
            }
        }

        private async Task CommitActiveBrushEditsAsync()
        {
            if (_activeBrushEditor is null || _selectedCutoutResult is null || _selectedPhoto is null)
                return;

            _selectedCutoutResult = await _activeBrushEditor.CommitToResultAsync(_selectedCutoutResult);
            _cutoutCache[_selectedPhoto.FilePath] = _selectedCutoutResult;
            UndoBrushButton.IsEnabled = _activeBrushEditor.CanUndo;

            string autoSavePath = GetDefaultCutoutPath(_selectedPhoto.FilePath);
            bool printMeta = ShowMetadataCheckBox.IsChecked ?? true;
            await BackgroundRemovalService.SaveCutoutPngAsync(_selectedCutoutResult, autoSavePath, includeMetadataStrip: printMeta);
            _selectedPhoto.CutoutPath = autoSavePath;
        }

        private void UpdateBrushCursorVisual(Windows.Foundation.Point pt)
        {
            if (!IsBrushActive)
            {
                BrushCursorEllipse.Visibility = Visibility.Collapsed;
                return;
            }

            double zoom = Math.Max(1.0, PreviewScrollViewer.ZoomFactor);
            double diameter = BrushSizeSlider.Value / zoom;
            BrushCursorEllipse.Width = diameter;
            BrushCursorEllipse.Height = diameter;
            BrushCursorEllipse.StrokeThickness = 2.0 / zoom;
            Canvas.SetLeft(BrushCursorEllipse, pt.X - diameter * 0.5);
            Canvas.SetTop(BrushCursorEllipse, pt.Y - diameter * 0.5);
            BrushCursorEllipse.Visibility = Visibility.Visible;
        }

        private bool TryMapPointerToImage(
            Windows.Foundation.Point pt,
            out double imgX,
            out double imgY,
            out double scale)
        {
            imgX = 0;
            imgY = 0;
            scale = 1;

            if (_activeBrushEditor is null)
                return false;

            // PreviewImage has Margin="12" inside BrushSurfaceGrid (Padding="0")
            const double pad = 12.0;
            double contentW = BrushSurfaceGrid.ActualWidth - pad * 2.0;
            double contentH = BrushSurfaceGrid.ActualHeight - pad * 2.0;
            if (contentW < 1 || contentH < 1)
                return false;

            int imgW = _activeBrushEditor.Width;
            int imgH = _activeBrushEditor.Height;
            scale = Math.Min(contentW / imgW, contentH / imgH);
            if (scale <= 0)
                return false;

            double renderedW = imgW * scale;
            double renderedH = imgH * scale;
            double offsetX = pad + (contentW - renderedW) * 0.5;
            double offsetY = pad + (contentH - renderedH) * 0.5;

            imgX = (pt.X - offsetX) / scale;
            imgY = (pt.Y - offsetY) / scale;

            double zoom = Math.Max(1.0, PreviewScrollViewer.ZoomFactor);
            double margin = BrushSizeSlider.Value / (scale * zoom);
            return imgX >= -margin &&
                   imgY >= -margin &&
                   imgX <= imgW + margin &&
                   imgY <= imgH + margin;
        }

        #endregion

        #region PrinterInfo Tab

        private async void RefreshPrintersButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshPrintersAsync();
        }

        private async Task RefreshPrintersAsync()
        {
            _printersLoaded = true;
            PrinterSummaryText.Text = "Querying Windows Print Spooler…";
            try
            {
                var printers = await PrinterInfoService.GetPrintersAsync();
                PrintersListControl.ItemsSource = printers;
                int readyCount = printers.Count(p => p.IsHealthy);
                PrinterSummaryText.Text = $"{printers.Count} printer(s) detected ({readyCount} ready)";
            }
            catch (Exception ex)
            {
                PrinterSummaryText.Text = $"Failed to query printers: {ex.Message}";
            }
        }

        private async void OpenWindowsPrinterSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            await Launcher.LaunchUriAsync(new Uri("ms-settings:printers"));
        }

        private void OpenPrinterPropertiesButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: string printerName } && !string.IsNullOrWhiteSpace(printerName))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "rundll32.exe",
                        Arguments = $"printui.dll,PrintUIEntry /p /n \"{printerName}\"",
                        UseShellExecute = false
                    });
                }
                catch (Exception ex)
                {
                    PrinterSummaryText.Text = $"Could not open properties for {printerName}: {ex.Message}";
                }
            }
        }

        #endregion

        #region Excel & Word Embedded Tabs

        private async Task LaunchExcelAsync(string? filePath)
        {
            _excelInitialized = true;
            ExcelLoadingState.Visibility = Visibility.Visible;
            ExcelPlaceholderText.Text = string.IsNullOrWhiteSpace(filePath)
                ? "Opening Microsoft Excel inside this tab…"
                : $"Opening {Path.GetFileName(filePath)} in Microsoft Excel…";
            ExcelStatusText.Text = "Launching Microsoft Excel…";

            try
            {
                IntPtr hwnd = await _excelHostService.LaunchOrOpenFileAsync(filePath);
                if (hwnd != IntPtr.Zero)
                {
                    UpdateLayout();
                    ExcelWindowHost.AttachWindow(hwnd);
                    ExcelWindowHost.SetTabActive(ReferenceEquals(MainTabBar.SelectedItem, ExcelTabItem));
                    ExcelLoadingState.Visibility = Visibility.Collapsed;
                    ExcelStatusText.Text = string.IsNullOrWhiteSpace(filePath)
                        ? "Microsoft Excel active inside tab"
                        : $"Excel: {filePath}";
                }
                else
                {
                    ExcelPlaceholderText.Text = "Could not locate Excel window. Ensure Microsoft Excel is installed.";
                    ExcelStatusText.Text = "Excel window not detected";
                }
            }
            catch (Exception ex)
            {
                ExcelPlaceholderText.Text = $"Excel error: {ex.Message}";
                ExcelStatusText.Text = $"Excel error: {ex.Message}";
            }
        }

        private async void LaunchExcelBlankButton_Click(object sender, RoutedEventArgs e) =>
            await LaunchExcelAsync(null);

        private async void OpenExcelFileButton_Click(object sender, RoutedEventArgs e)
        {
            var window = App.MainWindow;
            if (window is null) return;

            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".xlsx");
            picker.FileTypeFilter.Add(".xlsm");
            picker.FileTypeFilter.Add(".xls");
            picker.FileTypeFilter.Add(".csv");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
                await LaunchExcelAsync(file.Path);
        }

        private void CloseExcelButton_Click(object sender, RoutedEventArgs e)
        {
            ExcelWindowHost.Detach(closeHostedWindow: true);
            _excelHostService.Close();
            _excelInitialized = false;
            ExcelLoadingState.Visibility = Visibility.Visible;
            ExcelPlaceholderText.Text = "Excel closed. Click New / Focus Excel or Open Workbook to reopen.";
            ExcelStatusText.Text = "Excel closed";
        }

        private async Task LaunchWordAsync(string? filePath)
        {
            _wordInitialized = true;
            WordLoadingState.Visibility = Visibility.Visible;
            WordPlaceholderText.Text = string.IsNullOrWhiteSpace(filePath)
                ? "Opening Microsoft Word inside this tab…"
                : $"Opening {Path.GetFileName(filePath)} in Microsoft Word…";
            WordStatusText.Text = "Launching Microsoft Word…";

            try
            {
                IntPtr hwnd = await _wordHostService.LaunchOrOpenFileAsync(filePath);
                if (hwnd != IntPtr.Zero)
                {
                    UpdateLayout();
                    WordWindowHost.AttachWindow(hwnd);
                    WordWindowHost.SetTabActive(ReferenceEquals(MainTabBar.SelectedItem, WordTabItem));
                    WordLoadingState.Visibility = Visibility.Collapsed;
                    WordStatusText.Text = string.IsNullOrWhiteSpace(filePath)
                        ? "Microsoft Word active inside tab"
                        : $"Word: {filePath}";
                }
                else
                {
                    WordPlaceholderText.Text = "Could not locate Word window. Ensure Microsoft Word is installed.";
                    WordStatusText.Text = "Word window not detected";
                }
            }
            catch (Exception ex)
            {
                WordPlaceholderText.Text = $"Word error: {ex.Message}";
                WordStatusText.Text = $"Word error: {ex.Message}";
            }
        }

        private async void LaunchWordBlankButton_Click(object sender, RoutedEventArgs e) =>
            await LaunchWordAsync(null);

        private async void OpenWordFileButton_Click(object sender, RoutedEventArgs e)
        {
            var window = App.MainWindow;
            if (window is null) return;

            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".docx");
            picker.FileTypeFilter.Add(".doc");
            picker.FileTypeFilter.Add(".rtf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
                await LaunchWordAsync(file.Path);
        }

        private void CloseWordButton_Click(object sender, RoutedEventArgs e)
        {
            WordWindowHost.Detach(closeHostedWindow: true);
            _wordHostService.Close();
            _wordInitialized = false;
            WordLoadingState.Visibility = Visibility.Visible;
            WordPlaceholderText.Text = "Word closed. Click New / Focus Word or Open Document to reopen.";
            WordStatusText.Text = "Word closed";
        }

        #endregion

        #region Models Tab

        private void RefreshModelsCatalogUi()
        {
            ModelsDirectoryText.Text = $"Models folder: {ModelCatalog.ResolveModelsDirectory()}";
            bool anyMissing = false;
            foreach (var item in _modelItems)
            {
                item.RefreshDiskState();
                if (!item.IsDownloaded)
                    anyMissing = true;
            }
            DownloadAllMissingModelsButton.Visibility = anyMissing ? Visibility.Visible : Visibility.Collapsed;
            RefreshModelAvailabilityStatus();
        }

        private void RefreshModelsTabButton_Click(object sender, RoutedEventArgs e)
        {
            ModelsFeedbackBar.IsOpen = false;
            foreach (var item in _modelItems)
                item.ErrorMessage = string.Empty;
            RefreshModelsCatalogUi();
        }

        private void OpenModelsFolderButton_Click(object sender, RoutedEventArgs e)
        {
            string dir = ModelCatalog.ResolveModelsDirectory();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }

        private async void DownloadSingleModelButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: ModelCatalogItem item })
            {
                await DownloadCatalogItemAsync(item);
            }
        }

        private async void BrowseImportModelButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: ModelCatalogItem item })
                return;

            var window = App.MainWindow;
            if (window is null)
                return;

            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads
            };
            picker.FileTypeFilter.Add(".onnx");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
                return;

            item.IsBusy = true;
            item.ErrorMessage = string.Empty;
            ModelsFeedbackBar.IsOpen = false;

            try
            {
                await ModelDownloadService.ImportLocalModelAsync(file.Path, item.Definition);
                ShowModelsFeedback(InfoBarSeverity.Success, "Model Imported", $"{item.DisplayName} imported from {file.Name}.");
                GlobalStatusText.Text = $"Imported {item.DisplayName} from {file.Path}";
            }
            catch (Exception ex)
            {
                item.ErrorMessage = $"Import failed: {ex.Message}";
                ShowModelsFeedback(InfoBarSeverity.Error, $"Failed to import {item.DisplayName}", ex.Message);
                GlobalStatusText.Text = item.ErrorMessage;
            }
            finally
            {
                item.IsBusy = false;
                RefreshModelsCatalogUi();
            }
        }

        private async void DownloadAllMissingModelsButton_Click(object sender, RoutedEventArgs e)
        {
            int failures = 0;
            foreach (var item in _modelItems.Where(m => !m.IsDownloaded).ToList())
            {
                if (!await DownloadCatalogItemAsync(item))
                    failures++;
            }

            if (failures == 0)
            {
                ShowModelsFeedback(InfoBarSeverity.Success, "All Models Ready", "All required ONNX models downloaded and verified.");
            }
            else
            {
                ShowModelsFeedback(InfoBarSeverity.Error, "Some Downloads Failed", $"{failures} model(s) failed validation or download. Check the error message on each card.");
            }
        }

        private void DeleteSingleModelButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: ModelCatalogItem item })
            {
                item.ErrorMessage = string.Empty;
                try
                {
                    if (File.Exists(item.LocalPath))
                        File.Delete(item.LocalPath);
                    ShowModelsFeedback(InfoBarSeverity.Informational, "Model Removed", $"Deleted local file {item.FileName}.");
                }
                catch (Exception ex)
                {
                    item.ErrorMessage = $"Delete failed: {ex.Message}";
                    ShowModelsFeedback(InfoBarSeverity.Error, "Delete Failed", ex.Message);
                    GlobalStatusText.Text = $"Could not delete {item.FileName}: {ex.Message}";
                }
                RefreshModelsCatalogUi();
            }
        }

        private async Task<bool> DownloadCatalogItemAsync(ModelCatalogItem item)
        {
            item.IsBusy = true;
            item.DownloadProgress = 0;
            item.ErrorMessage = string.Empty;
            ModelsFeedbackBar.IsOpen = false;
            try
            {
                var progress = new Progress<double>(pct => item.DownloadProgress = pct);
                await _downloadService.DownloadSingleModelAsync(item.Definition, item.DownloadUrl, progress);
                ShowModelsFeedback(InfoBarSeverity.Success, "Download Complete", $"{item.DisplayName} verified and saved to {item.LocalPath}.");
                GlobalStatusText.Text = $"Downloaded {item.DisplayName} to {item.LocalPath}";
                return true;
            }
            catch (Exception ex)
            {
                item.ErrorMessage = $"Download failed: {ex.Message}";
                ShowModelsFeedback(InfoBarSeverity.Error, $"Failed to download {item.DisplayName}", ex.Message);
                GlobalStatusText.Text = $"Failed to download {item.DisplayName}: {ex.Message}";
                return false;
            }
            finally
            {
                item.IsBusy = false;
                RefreshModelsCatalogUi();
            }
        }

        private void ShowModelsFeedback(InfoBarSeverity severity, string title, string message)
        {
            ModelsFeedbackBar.Severity = severity;
            ModelsFeedbackBar.Title = title;
            ModelsFeedbackBar.Message = message;
            ModelsFeedbackBar.IsOpen = true;
        }

        #endregion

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
