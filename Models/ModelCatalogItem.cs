using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace testing_in_app.Models
{
    public sealed class ModelCatalogItem : INotifyPropertyChanged
    {
        private string _downloadUrl;
        private bool _isDownloaded;
        private bool _isBusy;
        private double _downloadProgress;
        private string _statusText = string.Empty;
        private string _localSizeText = string.Empty;
        private string _errorMessage = string.Empty;

        public ModelCatalogItem(ModelDefinition definition)
        {
            Definition = definition;
            _downloadUrl = definition.DownloadUrl;
            RefreshDiskState();
        }

        public ModelDefinition Definition { get; }
        public ModelKind Kind => Definition.Kind;
        public string DisplayName => Definition.DisplayName;
        public string Description => Definition.Description;
        public string FileName => Definition.FileName;
        public string InputResolution => $"{Definition.InputSize} × {Definition.InputSize} px";
        public string ExpectedSizeText => FormatMb(Definition.ExpectedSizeBytes);
        public string LocalPath => ModelCatalog.GetModelPath(Definition.Kind);

        public string DownloadUrl
        {
            get => _downloadUrl;
            set => SetProperty(ref _downloadUrl, value);
        }

        public bool IsDownloaded
        {
            get => _isDownloaded;
            private set
            {
                if (SetProperty(ref _isDownloaded, value))
                {
                    OnPropertyChanged(nameof(CanDownload));
                    OnPropertyChanged(nameof(ShowDownloadButton));
                }
            }
        }

        public bool ShowDownloadButton => !IsDownloaded;

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanDownload));
                    OnPropertyChanged(nameof(CanInteract));
                }
            }
        }

        public bool CanDownload => !IsBusy && !IsDownloaded;
        public bool CanInteract => !IsBusy;

        public double DownloadProgress
        {
            get => _downloadProgress;
            set => SetProperty(ref _downloadProgress, value);
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public string LocalSizeText
        {
            get => _localSizeText;
            private set => SetProperty(ref _localSizeText, value);
        }

        public string ErrorMessage
        {
            get => _errorMessage;
            set
            {
                if (SetProperty(ref _errorMessage, value))
                {
                    OnPropertyChanged(nameof(HasError));
                }
            }
        }

        public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

        public void RefreshDiskState()
        {
            string path = LocalPath;
            if (File.Exists(path))
            {
                long len = new FileInfo(path).Length;
                IsDownloaded = len > 10_000_000;
                LocalSizeText = FormatMb(len);
                StatusText = IsDownloaded ? $"Ready ({LocalSizeText})" : $"Invalid / Incomplete ({LocalSizeText})";
            }
            else
            {
                IsDownloaded = false;
                LocalSizeText = "—";
                StatusText = "Not Downloaded";
            }
            OnPropertyChanged(nameof(LocalPath));
            OnPropertyChanged(nameof(ShowDownloadButton));
        }

        private static string FormatMb(long bytes) => $"{bytes / (1024.0 * 1024.0):F1} MB";

        public event PropertyChangedEventHandler? PropertyChanged;

        private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (Equals(field, value))
                return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
