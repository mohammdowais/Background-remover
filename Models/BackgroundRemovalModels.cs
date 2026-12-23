using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml.Media.Imaging;

namespace testing_in_app.Models
{
    public enum BackgroundRemovalMode
    {
        PairedHighResMatting,
        PairedGeneralCutout,
        BiRefNetHighResMattingOnly,
        BiRefNetGeneralOnly,
        Ben2Only
    }

    public enum ModelKind
    {
        BiRefNetGeneral,
        BiRefNetHighResMatting,
        Ben2Base
    }

    public sealed record ModelDefinition(
        ModelKind Kind,
        string DisplayName,
        string Description,
        string FileName,
        string DownloadUrl,
        int InputSize,
        bool UseImageNetNormalization,
        bool ApplySigmoid,
        bool ApplyMinMaxNormalization,
        long ExpectedSizeBytes);

    public sealed record BackgroundRemovalModeOption(
        BackgroundRemovalMode Mode,
        string Title,
        string Subtitle);

    public enum BackdropKind
    {
        Checkerboard,
        Dark,
        White,
        Teal,
        CustomImage
    }

    public sealed record CustomBackgroundData(
        string FilePath,
        string FileName,
        byte[] BgraStraightPixels,
        int Width,
        int Height);

    public sealed record BackgroundRemovalResult(
        byte[] BgraStraightPixels,
        byte[] AlphaMask,
        byte[] SourceBgraStraightPixels,
        byte[] OriginalAlphaMask,
        int Width,
        int Height,
        SoftwareBitmapSource PreviewSource,
        string ExecutionProvider,
        string ModelSummary,
        bool DirectMlRequested,
        bool RefineEdgesEnabled,
        TimeSpan Elapsed,
        TimeSpan? BiRefNetElapsed = null,
        TimeSpan? Ben2Elapsed = null,
        TimeSpan? PostprocessElapsed = null);

    public static class ModelCatalog
    {
        // =========================================================================
        // MODEL DOWNLOAD URLS
        // Replace DownloadUrl values below with your GitHub Releases asset URLs
        // when you publish the ONNX files to GitHub Releases.
        // =========================================================================
        public static readonly ModelDefinition[] AllModels =
        [
            new ModelDefinition(
                Kind: ModelKind.BiRefNetGeneral,
                DisplayName: "BiRefNet General (1024px FP16)",
                Description: "General dichotomous foreground cutout model (1024x1024 FP16).",
                FileName: "birefnet_general_fp16.onnx",
                DownloadUrl: "https://github.com/mohammdowais/Background-remover/releases/download/v1.0-models/birefnet_general_fp16.onnx",
                InputSize: 1024,
                UseImageNetNormalization: true,
                ApplySigmoid: true,
                ApplyMinMaxNormalization: false,
                ExpectedSizeBytes: 489_666_272),

            new ModelDefinition(
                Kind: ModelKind.BiRefNetHighResMatting,
                DisplayName: "BiRefNet HR Matting (2048px FP16)",
                Description: "High-resolution 2048x2048 soft-alpha matting for hair, fur & glass.",
                FileName: "birefnet_hr_matting_fp16.onnx",
                DownloadUrl: "https://github.com/mohammdowais/Background-remover/releases/download/v1.0-models/birefnet_hr_matting_fp16.onnx",
                InputSize: 2048,
                UseImageNetNormalization: true,
                ApplySigmoid: false,
                ApplyMinMaxNormalization: false,
                ExpectedSizeBytes: 471_320_622),

            new ModelDefinition(
                Kind: ModelKind.Ben2Base,
                DisplayName: "BEN2 Base (1024px)",
                Description: "Background Erase Network 2 with confidence-guided matting (arXiv:2501.06230).",
                FileName: "ben2_base.onnx",
                DownloadUrl: "https://github.com/mohammdowais/Background-remover/releases/download/v1.0-models/ben2_base.onnx",
                InputSize: 1024,
                UseImageNetNormalization: false,
                ApplySigmoid: false,
                ApplyMinMaxNormalization: true,
                ExpectedSizeBytes: 222_932_053)
        ];

        public static readonly BackgroundRemovalModeOption[] ModeOptions =
        [
            new(
                BackgroundRemovalMode.PairedHighResMatting,
                "BiRefNet HR Matting + BEN2 (Paired)",
                "2048px high-res alpha matting paired with BEN2 confidence guidance"),
            new(
                BackgroundRemovalMode.PairedGeneralCutout,
                "BiRefNet General + BEN2 (Paired)",
                "1024px general cutout paired with BEN2 confidence guidance"),
            new(
                BackgroundRemovalMode.BiRefNetHighResMattingOnly,
                "BiRefNet HR Matting Only (2048px)",
                "High-resolution soft-alpha matting for hair, fur & glass"),
            new(
                BackgroundRemovalMode.BiRefNetGeneralOnly,
                "BiRefNet General Only (1024px)",
                "General dichotomous foreground segmentation"),
            new(
                BackgroundRemovalMode.Ben2Only,
                "BEN2 Base Only (1024px)",
                "Background Erase Network 2 with confidence-guided matting")
        ];

        public static ModelDefinition Get(ModelKind kind) =>
            AllModels.First(m => m.Kind == kind);

        public static ModelKind[] GetRequiredModels(BackgroundRemovalMode mode) => mode switch
        {
            BackgroundRemovalMode.PairedHighResMatting => [ModelKind.BiRefNetHighResMatting, ModelKind.Ben2Base],
            BackgroundRemovalMode.PairedGeneralCutout => [ModelKind.BiRefNetGeneral, ModelKind.Ben2Base],
            BackgroundRemovalMode.BiRefNetHighResMattingOnly => [ModelKind.BiRefNetHighResMatting],
            BackgroundRemovalMode.BiRefNetGeneralOnly => [ModelKind.BiRefNetGeneral],
            BackgroundRemovalMode.Ben2Only => [ModelKind.Ben2Base],
            _ => [ModelKind.BiRefNetHighResMatting, ModelKind.Ben2Base]
        };

        public static string ResolveModelsDirectory()
        {
            var baseDirModels = Path.Combine(AppContext.BaseDirectory, "Models");
            if (Directory.Exists(baseDirModels) && ContainsAnyOnnx(baseDirModels))
            {
                return baseDirModels;
            }

            // Walk up from bin/x64/Debug/... to find workspace Models\ directory without duplicating GBs on disk.
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && dir is not null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "Models");
                if (Directory.Exists(candidate) && ContainsAnyOnnx(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }

            var localModels = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "testing-in-app",
                "Models");
            Directory.CreateDirectory(localModels);
            return localModels;
        }

        public static string GetModelPath(ModelKind kind)
        {
            var def = Get(kind);
            return Path.Combine(ResolveModelsDirectory(), def.FileName);
        }

        public static bool IsModelPresent(ModelKind kind)
        {
            var path = GetModelPath(kind);
            if (!File.Exists(path))
                return false;

            var info = new FileInfo(path);
            return info.Length > 10_000_000;
        }

        private static bool ContainsAnyOnnx(string dirPath) =>
            AllModels.Any(m => File.Exists(Path.Combine(dirPath, m.FileName)));
    }
}
