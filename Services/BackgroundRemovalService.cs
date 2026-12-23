using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.UI.Xaml.Media.Imaging;
using testing_in_app.Models;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace testing_in_app.Services
{
    /// <summary>
    /// Runs ONNX background removal with BiRefNet (General &amp; HR Matting) paired with BEN2
    /// using DirectML GPU acceleration with automatic CPU fallback.
    /// </summary>
    public sealed class BackgroundRemovalService : IDisposable
    {
        private static readonly float[] ImageNetMean = [0.485f, 0.456f, 0.406f];
        private static readonly float[] ImageNetStd = [0.229f, 0.224f, 0.225f];

        private readonly SemaphoreSlim _inferenceLock = new(1, 1);
        private InferenceSession? _cachedSession;
        private ModelKind? _cachedModelKind;
        private bool _cachedUsingDirectMl;

        public async Task<BackgroundRemovalResult> RemoveBackgroundAsync(
            string imagePath,
            BackgroundRemovalMode mode,
            bool useGpu,
            bool refineForegroundColors,
            IProgress<string>? statusProgress = null,
            CancellationToken cancellationToken = default)
        {
            await _inferenceLock.WaitAsync(cancellationToken);
            try
            {
                var sw = Stopwatch.StartNew();
                statusProgress?.Report("Decoding source image…");

                var (origPixelsStraight, origW, origH) = await DecodeImageStraightBgraAsync(imagePath);

                string providerUsed;
                float[] finalAlpha;
                string modelSummary;
                TimeSpan? birefElapsed = null;
                TimeSpan? ben2Elapsed = null;

                switch (mode)
                {
                    case BackgroundRemovalMode.PairedHighResMatting:
                    {
                        var t1 = Stopwatch.StartNew();
                        var (birefAlpha, ep1) = await RunModelAlphaAsync(
                            origPixelsStraight, origW, origH,
                            ModelCatalog.Get(ModelKind.BiRefNetHighResMatting),
                            useGpu, statusProgress, cancellationToken);
                        t1.Stop();
                        birefElapsed = t1.Elapsed;

                        var t2 = Stopwatch.StartNew();
                        var (ben2Alpha, ep2) = await RunModelAlphaAsync(
                            origPixelsStraight, origW, origH,
                            ModelCatalog.Get(ModelKind.Ben2Base),
                            useGpu, statusProgress, cancellationToken);
                        t2.Stop();
                        ben2Elapsed = t2.Elapsed;

                        statusProgress?.Report("Fusing BiRefNet HR Matting + BEN2 alpha mattes…");
                        finalAlpha = FuseAlphaMattes(birefAlpha, ben2Alpha, highResMatting: true);
                        providerUsed = FormatProviders(ep1, ep2);
                        modelSummary = "BiRefNet HR Matting (2048px) + BEN2";
                        break;
                    }
                    case BackgroundRemovalMode.PairedGeneralCutout:
                    {
                        var t1 = Stopwatch.StartNew();
                        var (birefAlpha, ep1) = await RunModelAlphaAsync(
                            origPixelsStraight, origW, origH,
                            ModelCatalog.Get(ModelKind.BiRefNetGeneral),
                            useGpu, statusProgress, cancellationToken);
                        t1.Stop();
                        birefElapsed = t1.Elapsed;

                        var t2 = Stopwatch.StartNew();
                        var (ben2Alpha, ep2) = await RunModelAlphaAsync(
                            origPixelsStraight, origW, origH,
                            ModelCatalog.Get(ModelKind.Ben2Base),
                            useGpu, statusProgress, cancellationToken);
                        t2.Stop();
                        ben2Elapsed = t2.Elapsed;

                        statusProgress?.Report("Fusing BiRefNet General + BEN2 alpha mattes…");
                        finalAlpha = FuseAlphaMattes(birefAlpha, ben2Alpha, highResMatting: false);
                        providerUsed = FormatProviders(ep1, ep2);
                        modelSummary = "BiRefNet General (1024px) + BEN2";
                        break;
                    }
                    case BackgroundRemovalMode.BiRefNetHighResMattingOnly:
                    {
                        var t1 = Stopwatch.StartNew();
                        var (alpha, ep) = await RunModelAlphaAsync(
                            origPixelsStraight, origW, origH,
                            ModelCatalog.Get(ModelKind.BiRefNetHighResMatting),
                            useGpu, statusProgress, cancellationToken);
                        t1.Stop();
                        birefElapsed = t1.Elapsed;
                        finalAlpha = alpha;
                        providerUsed = ep;
                        modelSummary = "BiRefNet HR Matting (2048px)";
                        break;
                    }
                    case BackgroundRemovalMode.BiRefNetGeneralOnly:
                    {
                        var t1 = Stopwatch.StartNew();
                        var (alpha, ep) = await RunModelAlphaAsync(
                            origPixelsStraight, origW, origH,
                            ModelCatalog.Get(ModelKind.BiRefNetGeneral),
                            useGpu, statusProgress, cancellationToken);
                        t1.Stop();
                        birefElapsed = t1.Elapsed;
                        finalAlpha = alpha;
                        providerUsed = ep;
                        modelSummary = "BiRefNet General (1024px)";
                        break;
                    }
                    case BackgroundRemovalMode.Ben2Only:
                    {
                        var t2 = Stopwatch.StartNew();
                        var (alpha, ep) = await RunModelAlphaAsync(
                            origPixelsStraight, origW, origH,
                            ModelCatalog.Get(ModelKind.Ben2Base),
                            useGpu, statusProgress, cancellationToken);
                        t2.Stop();
                        ben2Elapsed = t2.Elapsed;
                        finalAlpha = alpha;
                        providerUsed = ep;
                        modelSummary = "BEN2 Base (1024px)";
                        break;
                    }
                    default:
                        throw new ArgumentOutOfRangeException(nameof(mode));
                }

                cancellationToken.ThrowIfCancellationRequested();

                var tPost = Stopwatch.StartNew();
                byte[] resultStraightBgra;
                if (refineForegroundColors)
                {
                    statusProgress?.Report("Refining edge foreground colors…");
                    resultStraightBgra = await Task.Run(
                        () => FastForegroundEstimator.EstimateForegroundBgra(origPixelsStraight, finalAlpha, origW, origH),
                        cancellationToken);
                }
                else
                {
                    resultStraightBgra = await Task.Run(
                        () => ApplyAlphaStraightBgra(origPixelsStraight, finalAlpha, origW, origH),
                        cancellationToken);
                }

                var alphaMask = new byte[origW * origH];
                Parallel.For(0, alphaMask.Length, i =>
                {
                    alphaMask[i] = resultStraightBgra[i * 4 + 3];
                });
                var originalMaskCopy = (byte[])alphaMask.Clone();

                var previewBmp = CreatePremultipliedSoftwareBitmap(resultStraightBgra, origW, origH);
                var previewSource = new SoftwareBitmapSource();
                await previewSource.SetBitmapAsync(previewBmp);
                tPost.Stop();

                sw.Stop();

                return new BackgroundRemovalResult(
                    BgraStraightPixels: resultStraightBgra,
                    AlphaMask: alphaMask,
                    SourceBgraStraightPixels: origPixelsStraight,
                    OriginalAlphaMask: originalMaskCopy,
                    Width: origW,
                    Height: origH,
                    PreviewSource: previewSource,
                    ExecutionProvider: providerUsed,
                    ModelSummary: modelSummary,
                    DirectMlRequested: useGpu,
                    RefineEdgesEnabled: refineForegroundColors,
                    Elapsed: sw.Elapsed,
                    BiRefNetElapsed: birefElapsed,
                    Ben2Elapsed: ben2Elapsed,
                    PostprocessElapsed: tPost.Elapsed);
            }
            finally
            {
                _inferenceLock.Release();
            }
        }

        public static async Task SaveCutoutPngAsync(
            BackgroundRemovalResult result,
            string outputPath,
            bool includeMetadataStrip = false)
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            byte[] pixels = result.BgraStraightPixels;
            int w = result.Width;
            int h = result.Height;

            if (includeMetadataStrip)
            {
                (pixels, w, h) = await Task.Run(() =>
                    MetadataOverlayRenderer.AppendMetadataStrip(pixels, w, h, result, "Transparent"));
            }

            var bmp = new SoftwareBitmap(
                BitmapPixelFormat.Bgra8,
                w,
                h,
                BitmapAlphaMode.Straight);
            bmp.CopyFromBuffer(pixels.AsBuffer());

            await using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            var ras = fs.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
            encoder.SetSoftwareBitmap(bmp);
            await encoder.FlushAsync();
        }

        public static async Task SaveCompositedImageAsync(
            BackgroundRemovalResult result,
            string outputPath,
            BackdropKind backdrop,
            CustomBackgroundData? customBg = null,
            bool includeMetadataStrip = false)
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            int w = result.Width;
            int h = result.Height;
            byte[] fg = result.BgraStraightPixels;

            byte[] composited = await Task.Run(() =>
            {
                var dst = new byte[w * h * 4];
                int checkerCell = Math.Clamp(Math.Min(w, h) / 48, 12, 32);

                // Precompute UniformToFill (cover) mapping if using a custom background image
                float bgScale = 1f, bgOffsetX = 0f, bgOffsetY = 0f;
                bool hasCustomBg = backdrop == BackdropKind.CustomImage && customBg is not null;
                if (hasCustomBg)
                {
                    float sx = (float)w / customBg!.Width;
                    float sy = (float)h / customBg.Height;
                    bgScale = MathF.Max(sx, sy);
                    float scaledW = customBg.Width * bgScale;
                    float scaledH = customBg.Height * bgScale;
                    bgOffsetX = (scaledW - w) * 0.5f;
                    bgOffsetY = (scaledH - h) * 0.5f;
                }

                (byte b, byte g, byte r) solidColor = backdrop switch
                {
                    BackdropKind.White => ((byte)255, (byte)255, (byte)255),
                    BackdropKind.Teal => ((byte)110, (byte)118, (byte)15),
                    _ => ((byte)27, (byte)24, (byte)24) // Dark (#18181B)
                };

                Parallel.For(0, h, y =>
                {
                    int cy = (y / checkerCell) & 1;
                    for (int x = 0; x < w; x++)
                    {
                        int p = (y * w + x) * 4;
                        byte bgB, bgG, bgR;

                        if (hasCustomBg)
                        {
                            float srcX = Math.Clamp((x + bgOffsetX) / bgScale, 0f, customBg!.Width - 1f);
                            float srcY = Math.Clamp((y + bgOffsetY) / bgScale, 0f, customBg.Height - 1f);
                            int x0 = (int)MathF.Floor(srcX);
                            int y0 = (int)MathF.Floor(srcY);
                            int x1 = Math.Min(x0 + 1, customBg.Width - 1);
                            int y1 = Math.Min(y0 + 1, customBg.Height - 1);
                            float wx = srcX - x0;
                            float wy = srcY - y0;
                            float invWx = 1f - wx;
                            float invWy = 1f - wy;

                            int p00 = (y0 * customBg.Width + x0) * 4;
                            int p10 = (y0 * customBg.Width + x1) * 4;
                            int p01 = (y1 * customBg.Width + x0) * 4;
                            int p11 = (y1 * customBg.Width + x1) * 4;

                            byte[] bgPix = customBg.BgraStraightPixels;
                            float w00 = invWx * invWy;
                            float w10 = wx * invWy;
                            float w01 = invWx * wy;
                            float w11 = wx * wy;

                            bgB = (byte)Math.Clamp((int)MathF.Round(bgPix[p00] * w00 + bgPix[p10] * w10 + bgPix[p01] * w01 + bgPix[p11] * w11), 0, 255);
                            bgG = (byte)Math.Clamp((int)MathF.Round(bgPix[p00 + 1] * w00 + bgPix[p10 + 1] * w10 + bgPix[p01 + 1] * w01 + bgPix[p11 + 1] * w11), 0, 255);
                            bgR = (byte)Math.Clamp((int)MathF.Round(bgPix[p00 + 2] * w00 + bgPix[p10 + 2] * w10 + bgPix[p01 + 2] * w01 + bgPix[p11 + 2] * w11), 0, 255);
                        }
                        else if (backdrop == BackdropKind.Checkerboard)
                        {
                            int cx = (x / checkerCell) & 1;
                            byte v = (cx ^ cy) == 0 ? (byte)56 : (byte)38;
                            bgB = v; bgG = v; bgR = v;
                        }
                        else
                        {
                            bgB = solidColor.b;
                            bgG = solidColor.g;
                            bgR = solidColor.r;
                        }

                        byte a = fg[p + 3];
                        if (a == 0)
                        {
                            dst[p] = bgB;
                            dst[p + 1] = bgG;
                            dst[p + 2] = bgR;
                            dst[p + 3] = 255;
                        }
                        else if (a == 255)
                        {
                            dst[p] = fg[p];
                            dst[p + 1] = fg[p + 1];
                            dst[p + 2] = fg[p + 2];
                            dst[p + 3] = 255;
                        }
                        else
                        {
                            float af = a / 255f;
                            float invA = 1f - af;
                            dst[p] = (byte)Math.Clamp((int)MathF.Round(fg[p] * af + bgB * invA), 0, 255);
                            dst[p + 1] = (byte)Math.Clamp((int)MathF.Round(fg[p + 1] * af + bgG * invA), 0, 255);
                            dst[p + 2] = (byte)Math.Clamp((int)MathF.Round(fg[p + 2] * af + bgR * invA), 0, 255);
                            dst[p + 3] = 255;
                        }
                    }
                });

                return dst;
            });

            int finalW = w;
            int finalH = h;
            if (includeMetadataStrip)
            {
                string bgLabel = backdrop == BackdropKind.CustomImage && customBg is not null
                    ? $"Custom ({customBg.FileName})"
                    : backdrop.ToString();
                (composited, finalW, finalH) = await Task.Run(() =>
                    MetadataOverlayRenderer.AppendMetadataStrip(composited, w, h, result, bgLabel));
            }

            var bmp = new SoftwareBitmap(
                BitmapPixelFormat.Bgra8,
                finalW,
                finalH,
                BitmapAlphaMode.Premultiplied);
            bmp.CopyFromBuffer(composited.AsBuffer());

            string ext = Path.GetExtension(outputPath).ToLowerInvariant();
            Guid encoderId = ext is ".jpg" or ".jpeg"
                ? BitmapEncoder.JpegEncoderId
                : BitmapEncoder.PngEncoderId;

            await using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            var ras = fs.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(encoderId, ras);
            encoder.SetSoftwareBitmap(bmp);
            await encoder.FlushAsync();
        }

        private async Task<(float[] Alpha, string Provider)> RunModelAlphaAsync(
            byte[] origStraightBgra,
            int origW,
            int origH,
            ModelDefinition model,
            bool preferGpu,
            IProgress<string>? statusProgress,
            CancellationToken cancellationToken)
        {
            var modelPath = ModelCatalog.GetModelPath(model.Kind);
            if (!File.Exists(modelPath))
                throw new FileNotFoundException($"Model file missing: {modelPath}. Click 'Download Models' first.", modelPath);

            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                statusProgress?.Report($"Loading {model.DisplayName}…");

                var (session, usedDml) = GetOrLoadSession(model.Kind, modelPath, preferGpu);
                string inputName = session.InputNames[0];
                string outputName = session.OutputNames[0];

                int targetH = model.InputSize;
                int targetW = model.InputSize;
                var inputMeta = session.InputMetadata[inputName];
                if (inputMeta.Dimensions.Length == 4)
                {
                    if (inputMeta.Dimensions[2] > 0) targetH = inputMeta.Dimensions[2];
                    if (inputMeta.Dimensions[3] > 0) targetW = inputMeta.Dimensions[3];
                }

                statusProgress?.Report($"Preparing {targetW}×{targetH} tensor for {model.DisplayName}…");
                var inputFloatData = BuildInputFloatArray(
                    origStraightBgra, origW, origH,
                    targetW, targetH,
                    model.UseImageNetNormalization);

                NamedOnnxValue inputValue;
                if (inputMeta.ElementDataType == TensorElementType.Float16)
                {
                    var fp16Tensor = new DenseTensor<Float16>([1, 3, targetH, targetW]);
                    var halfSpan = MemoryMarshal.Cast<Float16, Half>(fp16Tensor.Buffer.Span);
                    for (int i = 0; i < inputFloatData.Length; i++)
                    {
                        halfSpan[i] = (Half)inputFloatData[i];
                    }
                    inputValue = NamedOnnxValue.CreateFromTensor(inputName, fp16Tensor);
                }
                else
                {
                    var fp32Tensor = new DenseTensor<float>([1, 3, targetH, targetW]);
                    inputFloatData.AsSpan().CopyTo(fp32Tensor.Buffer.Span);
                    inputValue = NamedOnnxValue.CreateFromTensor(inputName, fp32Tensor);
                }

                var inputs = new List<NamedOnnxValue> { inputValue };

                statusProgress?.Report($"Running {model.DisplayName} ({(usedDml ? "DirectML GPU" : "CPU")})…");
                IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results;
                try
                {
                    results = session.Run(inputs);
                }
                catch when (usedDml)
                {
                    // Transparently recover from any DirectML op/VRAM issue by falling back to CPU.
                    ReleaseCachedSession();
                    statusProgress?.Report($"DirectML fallback → CPU for {model.DisplayName}…");
                    (session, usedDml) = GetOrLoadSession(model.Kind, modelPath, preferGpu: false);
                    results = session.Run(inputs);
                }

                using (results)
                {
                    var namedOut = results.First(r => r.Name == outputName);
                    int[] dims;
                    float[] rawOutput;

                    if (namedOut.ElementType == TensorElementType.Float16)
                    {
                        var fp16Out = namedOut.AsTensor<Float16>();
                        dims = fp16Out.Dimensions.ToArray();
                        var fp16Arr = fp16Out.ToArray();
                        var halves = MemoryMarshal.Cast<Float16, Half>(fp16Arr);
                        rawOutput = new float[halves.Length];
                        for (int i = 0; i < halves.Length; i++)
                            rawOutput[i] = (float)halves[i];
                    }
                    else
                    {
                        var fp32Out = namedOut.AsTensor<float>();
                        dims = fp32Out.Dimensions.ToArray();
                        rawOutput = fp32Out.ToArray();
                    }

                    int outH = dims.Length >= 2 ? dims[dims.Length - 2] : targetH;
                    int outW = dims.Length >= 1 ? dims[dims.Length - 1] : targetW;

                    int planeSize = outH * outW;
                    // If model outputs multiple refinement stages/channels, take the final/primary plane.
                    int offset = rawOutput.Length > planeSize ? rawOutput.Length - planeSize : 0;

                    var normalizedPlane = PostprocessOutputPlane(
                        rawOutput, offset, planeSize,
                        model.ApplySigmoid,
                        model.ApplyMinMaxNormalization);

                    var resizedAlpha = ResizeFloatBilinear(normalizedPlane, outW, outH, origW, origH);
                    return (resizedAlpha, usedDml ? "DirectML GPU" : "CPU");
                }
            }, cancellationToken);
        }

        private (InferenceSession Session, bool UsedDirectMl) GetOrLoadSession(ModelKind kind, string modelPath, bool preferGpu)
        {
            if (_cachedSession is not null &&
                _cachedModelKind == kind &&
                _cachedUsingDirectMl == preferGpu)
            {
                return (_cachedSession, _cachedUsingDirectMl);
            }

            // Keep only one heavy model session in GPU/system RAM at a time to stay well within 4 GB VRAM.
            ReleaseCachedSession();

            if (preferGpu)
            {
                try
                {
                    var dmlOptions = new SessionOptions
                    {
                        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                        EnableMemoryPattern = false,
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                    };
                    dmlOptions.AppendExecutionProvider_DML(0);

                    _cachedSession = new InferenceSession(modelPath, dmlOptions);
                    _cachedModelKind = kind;
                    _cachedUsingDirectMl = true;
                    return (_cachedSession, true);
                }
                catch
                {
                    // Fall back to CPU below.
                }
            }

            var cpuOptions = new SessionOptions
            {
                ExecutionMode = ExecutionMode.ORT_PARALLEL,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            _cachedSession = new InferenceSession(modelPath, cpuOptions);
            _cachedModelKind = kind;
            _cachedUsingDirectMl = false;
            return (_cachedSession, false);
        }

        private void ReleaseCachedSession()
        {
            _cachedSession?.Dispose();
            _cachedSession = null;
            _cachedModelKind = null;
            _cachedUsingDirectMl = false;
        }

        private static float[] BuildInputFloatArray(
            byte[] srcBgra,
            int srcW,
            int srcH,
            int dstW,
            int dstH,
            bool useImageNetNorm)
        {
            int plane = dstW * dstH;

            float scaleX = (float)srcW / dstW;
            float scaleY = (float)srcH / dstH;

            var rawArray = new float[3 * plane];

            Parallel.For(0, dstH, y =>
            {
                float fy = (y + 0.5f) * scaleY - 0.5f;
                int y0 = Math.Clamp((int)MathF.Floor(fy), 0, srcH - 1);
                int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
                float wy = Math.Clamp(fy - y0, 0f, 1f);
                float invWy = 1f - wy;

                int dstRow = y * dstW;
                int row0 = y0 * srcW;
                int row1 = y1 * srcW;

                for (int x = 0; x < dstW; x++)
                {
                    float fx = (x + 0.5f) * scaleX - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(fx), 0, srcW - 1);
                    int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                    float wx = Math.Clamp(fx - x0, 0f, 1f);
                    float invWx = 1f - wx;

                    float w00 = invWx * invWy;
                    float w10 = wx * invWy;
                    float w01 = invWx * wy;
                    float w11 = wx * wy;

                    int p00 = (row0 + x0) * 4;
                    int p10 = (row0 + x1) * 4;
                    int p01 = (row1 + x0) * 4;
                    int p11 = (row1 + x1) * 4;

                    float b = (srcBgra[p00] * w00 + srcBgra[p10] * w10 + srcBgra[p01] * w01 + srcBgra[p11] * w11) / 255f;
                    float g = (srcBgra[p00 + 1] * w00 + srcBgra[p10 + 1] * w10 + srcBgra[p01 + 1] * w01 + srcBgra[p11 + 1] * w11) / 255f;
                    float r = (srcBgra[p00 + 2] * w00 + srcBgra[p10 + 2] * w10 + srcBgra[p01 + 2] * w01 + srcBgra[p11 + 2] * w11) / 255f;

                    if (useImageNetNorm)
                    {
                        r = (r - ImageNetMean[0]) / ImageNetStd[0];
                        g = (g - ImageNetMean[1]) / ImageNetStd[1];
                        b = (b - ImageNetMean[2]) / ImageNetStd[2];
                    }

                    int idx = dstRow + x;
                    rawArray[idx] = r;
                    rawArray[plane + idx] = g;
                    rawArray[2 * plane + idx] = b;
                }
            });

            return rawArray;
        }

        private static float[] PostprocessOutputPlane(
            float[] rawOutput,
            int offset,
            int length,
            bool applySigmoid,
            bool applyMinMax)
        {
            var result = new float[length];

            // Auto-detect raw logits even if ApplySigmoid was false
            bool needsSigmoid = applySigmoid;
            if (!needsSigmoid)
            {
                float sampleMin = float.MaxValue;
                float sampleMax = float.MinValue;
                int step = Math.Max(1, length / 4096);
                for (int i = 0; i < length; i += step)
                {
                    float v = rawOutput[offset + i];
                    if (v < sampleMin) sampleMin = v;
                    if (v > sampleMax) sampleMax = v;
                }
                if (sampleMin < -0.15f || sampleMax > 1.15f)
                {
                    needsSigmoid = true;
                }
            }

            if (needsSigmoid)
            {
                Parallel.For(0, length, i =>
                {
                    float x = Math.Clamp(rawOutput[offset + i], -40f, 40f);
                    result[i] = 1f / (1f + MathF.Exp(-x));
                });
            }
            else
            {
                Parallel.For(0, length, i =>
                {
                    result[i] = Math.Clamp(rawOutput[offset + i], 0f, 1f);
                });
            }

            if (applyMinMax)
            {
                float min = float.MaxValue;
                float max = float.MinValue;
                for (int i = 0; i < length; i++)
                {
                    float v = result[i];
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
                float range = max - min;
                if (range > 1e-5f && (min > 0.01f || max < 0.99f))
                {
                    Parallel.For(0, length, i =>
                    {
                        result[i] = Math.Clamp((result[i] - min) / range, 0f, 1f);
                    });
                }
            }

            return result;
        }

        private static float[] ResizeFloatBilinear(float[] src, int srcW, int srcH, int dstW, int dstH)
        {
            if (srcW == dstW && srcH == dstH)
                return src;

            var dst = new float[dstW * dstH];
            float scaleX = (float)srcW / dstW;
            float scaleY = (float)srcH / dstH;

            Parallel.For(0, dstH, y =>
            {
                float fy = (y + 0.5f) * scaleY - 0.5f;
                int y0 = Math.Clamp((int)MathF.Floor(fy), 0, srcH - 1);
                int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
                float wy = Math.Clamp(fy - y0, 0f, 1f);
                float invWy = 1f - wy;

                int dstRow = y * dstW;
                int row0 = y0 * srcW;
                int row1 = y1 * srcW;

                for (int x = 0; x < dstW; x++)
                {
                    float fx = (x + 0.5f) * scaleX - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(fx), 0, srcW - 1);
                    int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                    float wx = Math.Clamp(fx - x0, 0f, 1f);
                    float invWx = 1f - wx;

                    float a =
                        src[row0 + x0] * (invWx * invWy) +
                        src[row0 + x1] * (wx * invWy) +
                        src[row1 + x0] * (invWx * wy) +
                        src[row1 + x1] * (wx * wy);

                    dst[dstRow + x] = Math.Clamp(a, 0f, 1f);
                }
            });

            return dst;
        }

        /// <summary>
        /// Pairs BiRefNet's fine high-resolution matting/segmentation with BEN2's confidence-guided matte.
        /// </summary>
        private static float[] FuseAlphaMattes(float[] birefAlpha, float[] ben2Alpha, bool highResMatting)
        {
            int count = birefAlpha.Length;
            var fused = new float[count];
            float baseBirefWeight = highResMatting ? 0.65f : 0.55f;

            Parallel.For(0, count, i =>
            {
                float a1 = birefAlpha[i];
                float a2 = ben2Alpha[i];

                // Both strongly agree on background -> suppress residual haze cleanly.
                if (a1 < 0.03f && a2 < 0.03f)
                {
                    fused[i] = 0f;
                    return;
                }

                // Both strongly agree on foreground -> solid foreground without pinholes.
                if (a1 > 0.92f && a2 > 0.92f)
                {
                    fused[i] = MathF.Max(a1, a2);
                    return;
                }

                // Suppress isolated false-positive background islands where one model says ~0 and the other isn't strongly certain.
                float minA = MathF.Min(a1, a2);
                float maxA = MathF.Max(a1, a2);
                if (minA < 0.02f && maxA < 0.65f)
                {
                    fused[i] = minA * 0.5f + maxA * 0.15f;
                    return;
                }

                // On edge transitions (where 4*a*(1-a) peaks), preserve BiRefNet's high-resolution hair/edge matting.
                float edgeSoftness = 4f * a1 * (1f - a1);
                float wBiref = Math.Clamp(baseBirefWeight + 0.20f * edgeSoftness, 0.45f, 0.85f);

                // If models strongly disagree, pull toward balanced consensus.
                float diff = MathF.Abs(a1 - a2);
                if (diff > 0.45f)
                {
                    wBiref = 0.50f;
                }

                float blended = wBiref * a1 + (1f - wBiref) * a2;
                fused[i] = blended < 0.004f ? 0f : (blended > 0.996f ? 1f : blended);
            });

            return fused;
        }

        private static byte[] ApplyAlphaStraightBgra(byte[] sourceStraight, float[] alpha, int width, int height)
        {
            int count = width * height;
            var output = new byte[count * 4];
            Parallel.For(0, count, i =>
            {
                byte a = (byte)Math.Clamp((int)MathF.Round(alpha[i] * 255f), 0, 255);
                int p = i * 4;
                if (a == 0)
                {
                    output[p] = 0;
                    output[p + 1] = 0;
                    output[p + 2] = 0;
                    output[p + 3] = 0;
                }
                else
                {
                    output[p] = sourceStraight[p];
                    output[p + 1] = sourceStraight[p + 1];
                    output[p + 2] = sourceStraight[p + 2];
                    output[p + 3] = a;
                }
            });
            return output;
        }

        public static async Task<(byte[] PixelsStraight, int Width, int Height)> DecodeImageStraightBgraAsync(string path)
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);

            var bmp = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb);

            var pixels = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
            bmp.CopyToBuffer(pixels.AsBuffer());
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            bmp.Dispose();
            return (pixels, w, h);
        }

        public static SoftwareBitmap CreatePremultipliedSoftwareBitmap(byte[] straightBgra, int width, int height)
        {
            var premul = new byte[straightBgra.Length];
            Parallel.For(0, width * height, i =>
            {
                int p = i * 4;
                byte a = straightBgra[p + 3];
                if (a == 0)
                {
                    premul[p] = 0;
                    premul[p + 1] = 0;
                    premul[p + 2] = 0;
                    premul[p + 3] = 0;
                }
                else if (a == 255)
                {
                    premul[p] = straightBgra[p];
                    premul[p + 1] = straightBgra[p + 1];
                    premul[p + 2] = straightBgra[p + 2];
                    premul[p + 3] = 255;
                }
                else
                {
                    float af = a / 255f;
                    premul[p] = (byte)(straightBgra[p] * af);
                    premul[p + 1] = (byte)(straightBgra[p + 1] * af);
                    premul[p + 2] = (byte)(straightBgra[p + 2] * af);
                    premul[p + 3] = a;
                }
            });

            var bmp = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
            bmp.CopyFromBuffer(premul.AsBuffer());
            return bmp;
        }

        private static string FormatProviders(string ep1, string ep2) =>
            ep1 == ep2 ? ep1 : $"{ep1} / {ep2}";

        public void Dispose()
        {
            ReleaseCachedSession();
            _inferenceLock.Dispose();
        }
    }
}
