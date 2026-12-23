using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using testing_in_app.Models;

namespace testing_in_app.Services
{
    public sealed record ModelDownloadProgress(string ModelName, int CurrentIndex, int TotalCount, double Percentage);

    /// <summary>
    /// Downloads any missing BiRefNet / BEN2 ONNX models into the local Models directory.
    /// </summary>
    public sealed class ModelDownloadService
    {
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

            var modelsDir = ModelCatalog.ResolveModelsDirectory();
            Directory.CreateDirectory(modelsDir);

            for (int i = 0; i < missing.Count; i++)
            {
                var model = missing[i];
                var destPath = Path.Combine(modelsDir, model.FileName);
                var tempPath = destPath + ".downloading";

                using var response = await Http.GetAsync(
                    model.DownloadUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? model.ExpectedSizeBytes;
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
                        var pct = totalBytes > 0 ? Math.Clamp(downloaded * 100.0 / totalBytes, 0, 100) : 0;
                        progress?.Report(new ModelDownloadProgress(model.DisplayName, i + 1, missing.Count, pct));
                    }
                }

                if (File.Exists(destPath))
                    File.Delete(destPath);
                File.Move(tempPath, destPath);
            }
        }
    }
}
