using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using testing_in_app.Models;

namespace testing_in_app.Services
{
    public sealed record ModelDownloadProgress(string ModelName, int CurrentIndex, int TotalCount, double Percentage);

    /// <summary>
    /// Downloads and imports BiRefNet / BEN2 ONNX models into the local Models directory
    /// with URL, HTTP, content-type, byte-length, and ONNX file integrity fail checks.
    /// </summary>
    public sealed class ModelDownloadService
    {
        private const long MinValidOnnxBytes = 10_000_000; // 10 MB minimum for BiRefNet/BEN2 ONNX files

        private static readonly HttpClient Http = new()
        {
            Timeout = TimeSpan.FromMinutes(30)
        };

        public static IReadOnlyList<ModelDefinition> GetMissingModels(IEnumerable<ModelKind> kinds)
        {
            var missing = new List<ModelDefinition>();
            foreach (var kind in kinds)
            {
                if (!ModelCatalog.IsModelPresent(kind))
                {
                    missing.Add(ModelCatalog.Get(kind));
                }
            }
            return missing;
        }

        public async Task EnsureModelsAsync(
            IEnumerable<ModelKind> requiredKinds,
            IProgress<ModelDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var missing = GetMissingModels(requiredKinds);
            if (missing.Count == 0)
                return;

            for (int i = 0; i < missing.Count; i++)
            {
                var model = missing[i];
                int idx = i + 1;
                await DownloadSingleModelAsync(
                    model,
                    model.DownloadUrl,
                    new Progress<double>(pct =>
                        progress?.Report(new ModelDownloadProgress(model.DisplayName, idx, missing.Count, pct))),
                    cancellationToken);
            }
        }

        public async Task DownloadSingleModelAsync(
            ModelDefinition model,
            string? overrideUrl = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            string url = string.IsNullOrWhiteSpace(overrideUrl) ? model.DownloadUrl : overrideUrl.Trim();

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException($"Invalid download URL for {model.DisplayName}: '{url}'. Must start with http:// or https://.");
            }

            var modelsDir = ModelCatalog.ResolveModelsDirectory();
            Directory.CreateDirectory(modelsDir);

            var destPath = Path.Combine(modelsDir, model.FileName);
            var tempPath = destPath + ".downloading";

            try
            {
                using var response = await Http.GetAsync(
                    uri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Download failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) for {uri}. Verify the GitHub Release asset exists.");
                }

                string? mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrWhiteSpace(mediaType) &&
                    mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Server returned an HTML page instead of an ONNX binary from {uri}. Check that the URL points directly to the .onnx release asset.");
                }

                long? headerLength = response.Content.Headers.ContentLength;
                if (headerLength is long expectedContentLen && expectedContentLen < MinValidOnnxBytes)
                {
                    throw new InvalidDataException(
                        $"Remote file is too small ({expectedContentLen:N0} bytes) to be a valid {model.DisplayName} ONNX model.");
                }

                long progressTotal = headerLength ?? model.ExpectedSizeBytes;
                long downloaded = 0;

                await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var buffer = new byte[65536];
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        downloaded += read;
                        var pct = progressTotal > 0 ? Math.Clamp(downloaded * 100.0 / progressTotal, 0, 100) : 0;
                        progress?.Report(pct);
                    }
                }

                // Fail checks after download completes
                if (headerLength is long expectedLen && downloaded != expectedLen)
                {
                    throw new IOException(
                        $"Incomplete download: received {downloaded:N0} of {expectedLen:N0} bytes.");
                }

                ValidateOnnxFile(tempPath, model.DisplayName);

                if (File.Exists(destPath))
                    File.Delete(destPath);
                File.Move(tempPath, destPath);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        public static async Task ImportLocalModelAsync(
            string sourceFilePath,
            ModelDefinition targetModel,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
                throw new FileNotFoundException("Selected model file does not exist.", sourceFilePath);

            if (!string.Equals(Path.GetExtension(sourceFilePath), ".onnx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Selected file '{Path.GetFileName(sourceFilePath)}' is not an .onnx file.");

            ValidateOnnxFile(sourceFilePath, targetModel.DisplayName);

            string modelsDir = ModelCatalog.ResolveModelsDirectory();
            Directory.CreateDirectory(modelsDir);
            string destPath = Path.Combine(modelsDir, targetModel.FileName);

            if (string.Equals(Path.GetFullPath(sourceFilePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                return;

            string tempPath = destPath + ".importing";
            try
            {
                await using (var src = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    await src.CopyToAsync(dst, cancellationToken);
                }

                ValidateOnnxFile(tempPath, targetModel.DisplayName);

                if (File.Exists(destPath))
                    File.Delete(destPath);
                File.Move(tempPath, destPath);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        public static void ValidateOnnxFile(string filePath, string modelName)
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
                throw new FileNotFoundException($"Model file not found: {filePath}", filePath);

            if (info.Length < MinValidOnnxBytes)
                throw new InvalidDataException(
                    $"File '{info.Name}' is only {info.Length / (1024.0 * 1024.0):F2} MB, which is too small to be a valid {modelName} ONNX model.");

            // Check that the file is not an HTML/JSON/XML error payload masquerading as .onnx
            Span<byte> header = stackalloc byte[256];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int read = fs.Read(header);
            if (read <= 0)
                throw new InvalidDataException($"Model file '{info.Name}' is empty.");

            string prefix = Encoding.UTF8.GetString(header[..read]).TrimStart();
            if (prefix.StartsWith("<", StringComparison.Ordinal) ||
                prefix.StartsWith("{", StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"File '{info.Name}' appears to be HTML/JSON text rather than a binary ONNX protobuf model.");
            }
        }
    }
}
