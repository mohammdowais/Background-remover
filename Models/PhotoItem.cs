using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media.Imaging;

namespace testing_in_app.Models
{
    /// <summary>
    /// Represents an image file discovered in the user-selected folder.
    /// </summary>
    public sealed class PhotoItem : INotifyPropertyChanged
    {
        private BitmapImage? _thumbnail;
        private string _dimensionsDisplay = string.Empty;
        private string? _cutoutPath;
        private bool _isProcessing;

        public PhotoItem(string filePath, long fileSizeBytes)
        {
            FilePath = filePath;
            FileName = Path.GetFileName(filePath);
            Extension = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
            FileSizeBytes = fileSizeBytes;
            FileSizeDisplay = FormatFileSize(fileSizeBytes);
        }

        public string FilePath { get; }
        public string FileName { get; }
        public string Extension { get; }
        public long FileSizeBytes { get; }
        public string FileSizeDisplay { get; }

        public BitmapImage? Thumbnail
        {
            get => _thumbnail;
            set => SetProperty(ref _thumbnail, value);
        }

        public string DimensionsDisplay
        {
            get => _dimensionsDisplay;
            set => SetProperty(ref _dimensionsDisplay, value);
        }

        public string? CutoutPath
        {
            get => _cutoutPath;
            set
            {
                if (SetProperty(ref _cutoutPath, value))
                {
                    OnPropertyChanged(nameof(HasCutout));
                }
            }
        }

        public bool HasCutout => !string.IsNullOrEmpty(_cutoutPath) && File.Exists(_cutoutPath);

        public bool IsProcessing
        {
            get => _isProcessing;
            set => SetProperty(ref _isProcessing, value);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value))
                return false;

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        private static string FormatFileSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        }
    }
}
