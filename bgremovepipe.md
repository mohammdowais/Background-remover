# Background Removal Pipeline (`BiRefNet + BEN2` on .NET WinUI 3 + DirectML)

This document describes the complete, production-verified background removal and high-resolution matting pipeline implemented in `testing-in-app`. It is written so another engineer or AI coding agent can reproduce the exact architecture, NuGet/MSIX setup, ONNX tensor contracts, matte fusion math, and edge color decontamination in any .NET / WinUI 3 application.

---

## 1. Pipeline Architecture

```text
Source Image (JPG/PNG/WebP/HEIC/...)
   │
   ▼  BitmapDecoder (ExifOrientationMode.RespectExifOrientation, ColorManageToSRgb)
Straight BGRA8 Pixels (W × H)
   │
   ├──────────────────────────────────────────────┐
   │                                              │
   ▼                                              ▼
BiRefNet ONNX (DirectML GPU -> CPU fallback)    BEN2 Base ONNX (DirectML GPU -> CPU fallback)
 - HR Matting: 2048×2048 FP16 (471 MB)           - 1024×1024 (223 MB)
 - General:    1024×1024 FP16 (490 MB)           - Output element type: Float16
 - ImageNet norm, bilinear resize                - [0,1] scaling, min-max norm
   │                                              │
   ▼  Float32 bilinear upsample -> (W × H)        ▼  Float32 bilinear upsample -> (W × H)
Alpha_BiRefNet [0..1]                          Alpha_BEN2 [0..1]
   │                                              │
   └──────────────────┬───────────────────────────┘
                      ▼
       FuseAlphaMattes(Alpha_BiRefNet, Alpha_BEN2)
        (Confidence-guided + edge-softness weighted fusion)
                      │
                      ▼
     FastForegroundEstimator (FB_blur_fusion_foreground_estimator_2)
      (2-pass O(W·H) sliding-window box blur color decontamination)
                      │
                      ▼
       Straight BGRA8 Cutout (W × H)
        ├── Save Transparent PNG (BitmapAlphaMode.Straight)
        ├── Composite onto Solid / Checkerboard / Custom BG (UniformToFill)
        └── Display in WinUI 3 (BitmapAlphaMode.Premultiplied -> SoftwareBitmapSource)
```

---

## 2. Project & NuGet Setup (Windows App SDK 2.x + DirectML)

### Package Reference
Use **`Microsoft.ML.OnnxRuntime.DirectML`** (`1.24.4`). Do **not** also install `Microsoft.ML.OnnxRuntime` (they conflict).

```xml
<PropertyGroup>
  <TargetFramework>net10.0-windows10.0.26100.0</TargetFramework>
  <UseWinUI>true</UseWinUI>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <!-- Avoids conflict with WindowsAppSDK's bundled WindowsML onnxruntime.dll -->
  <WindowsAppSDKMLPassthroughOnnxRuntime>true</WindowsAppSDKMLPassthroughOnnxRuntime>
</PropertyGroup>

<ItemGroup>
  <PackageReference Include="Microsoft.WindowsAppSDK" Version="*" />
  <PackageReference Include="Microsoft.ML.OnnxRuntime.DirectML" Version="1.24.4" />
</ItemGroup>
```

### Fixing `APPX1101` (`onnxruntime.dll` Collision in MSIX Packaging)
`Microsoft.WindowsAppSDK` 2.x transitively pulls `Microsoft.Windows.AI.MachineLearning`, which places an `onnxruntime.dll` in the MSIX packaging payload alongside `Microsoft.ML.OnnxRuntime.DirectML`. Add this MSBuild target to `.csproj` so `Microsoft.ML.OnnxRuntime.DirectML`'s runtime wins cleanly:

```xml
<Target Name="DeduplicateOnnxRuntimeForMsix" BeforeTargets="_ComputeAppxPackagePayload">
  <ItemGroup>
    <PackagingOutputs Remove="@(PackagingOutputs)"
                      Condition="$([System.String]::Copy('%(PackagingOutputs.Identity)').ToLowerInvariant().Contains('microsoft.windows.ai.machinelearning')) and '%(PackagingOutputs.Filename)%(PackagingOutputs.Extension)' == 'onnxruntime.dll'" />
  </ItemGroup>
</Target>
```

---

## 3. Verified ONNX Models & Tensor Contracts

All three models were verified on Windows 11 with **DirectML (`NVIDIA GeForce RTX 3050 4 GB VRAM`)**:

| Model Role | File Name | Hugging Face Source | Input Tensor | Output Tensor | Preprocessing | Postprocessing |
|---|---|---|---|---|---|---|
| **BiRefNet General** | `birefnet_general_fp16.onnx` | `onnx-community/BiRefNet-ONNX` (`onnx/model_fp16.onnx`, ~490 MB) | `input_image`: `float32 [1,3,1024,1024]` | `output_image`: `float32 [1,1,1024,1024]` | `[0,1]` + ImageNet mean/std | **Apply Sigmoid** (raw logits) |
| **BiRefNet HR Matting** | `birefnet_hr_matting_fp16.onnx` | `PinkPixel/birefnet-hr-matting-onnx` (`model_fp16.onnx`, ~471 MB) | `image`: `float32 [1,3,2048,2048]` | `alpha`: `float32 [1,1,2048,2048]` | `[0,1]` + ImageNet mean/std | Already `[0,1]` sigmoid |
| **BEN2 Base** | `ben2_base.onnx` | `PramaLLC/BEN2` (`BEN2_Base.onnx`, ~223 MB) | `input.1`: `float32 [1,3,1024,1024]` | `17728`: **`Float16` `[1,1,1024,1024]`** | `[0,1]` scaling | Cast `Float16 -> Half -> float`, Min-Max normalize |

> **Important Hardware Findings (4 GB VRAM GPUs):**
> 1. Full FP32 `BiRefNet_HR-matting` (`2048×2048`) allocates >3.2 GB for a single decoder `Resize` tensor and fails on 4 GB VRAM (`8007000E` / `887A0007`) and low-free-RAM CPUs. **Always use the FP16 ONNX exports (`birefnet_general_fp16.onnx` and `birefnet_hr_matting_fp16.onnx`)**, which run cleanly on 4 GB DirectML GPUs with identical alpha fidelity.
> 2. Keep **at most one `InferenceSession` loaded at a time** (dispose the BiRefNet session before loading BEN2 in paired mode) so peak VRAM stays well below 4 GB.
> 3. `ben2_base.onnx` outputs `TensorElementType.Float16` (`Microsoft.ML.OnnxRuntime.Float16`), so calling `.AsTensor<float>()` returns `null`. Inspect `namedOut.ElementType` and cast via `MemoryMarshal.Cast<Float16, Half>`.

---

## 4. Step-by-Step Implementation & Code Snippets

### Step 1: Image Decoding (EXIF Orientation + sRGB + Straight Alpha)
Always decode to `BitmapAlphaMode.Straight` (not `Premultiplied`) and respect EXIF orientation so rotated phone photos align properly and RGB edge colors aren't pre-darkened.

```csharp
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
```

### Step 2: DirectML Session Loading + Automatic CPU Fallback
Disable ORT memory pattern optimization on DirectML (`EnableMemoryPattern = false`) with sequential execution (`ORT_SEQUENTIAL`), and catch both load-time and `session.Run(...)` exceptions to transparently fall back to CPU.

```csharp
private (InferenceSession Session, bool UsedDirectMl) GetOrLoadSession(ModelKind kind, string modelPath, bool preferGpu)
{
    if (_cachedSession is not null && _cachedModelKind == kind && _cachedUsingDirectMl == preferGpu)
        return (_cachedSession, _cachedUsingDirectMl);

    ReleaseCachedSession(); // Free previous GPU/CPU session to keep VRAM < 4 GB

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
        catch { /* Fall back to CPU */ }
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
```

### Step 3: Parallel Bilinear Tensor Preprocessing (`NCHW`)
BiRefNet expects `RGB` channels normalized with ImageNet `mean = [0.485, 0.456, 0.406]`, `std = [0.229, 0.224, 0.225]`; `BEN2_Base.onnx` expects `[0, 1]` scaled RGB channels. Note WIC buffer order is **BGRA** (`p+0 = B, p+1 = G, p+2 = R`).

```csharp
private static readonly float[] ImageNetMean = [0.485f, 0.456f, 0.406f];
private static readonly float[] ImageNetStd  = [0.229f, 0.224f, 0.225f];

private static float[] BuildInputFloatArray(
    byte[] srcBgra, int srcW, int srcH, int dstW, int dstH, bool useImageNetNorm)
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

            float w00 = invWx * invWy, w10 = wx * invWy;
            float w01 = invWx * wy,    w11 = wx * wy;

            int p00 = (row0 + x0) * 4, p10 = (row0 + x1) * 4;
            int p01 = (row1 + x0) * 4, p11 = (row1 + x1) * 4;

            float b = (srcBgra[p00]     * w00 + srcBgra[p10]     * w10 + srcBgra[p01]     * w01 + srcBgra[p11]     * w11) / 255f;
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
```

### Step 4: Reading Float16 / Float32 Outputs, Sigmoid Auto-Detection & Upsampling
Handle both `Float16` (`BEN2_Base.onnx`) and `Float32` (`BiRefNet`) outputs, auto-detect logits outside `[0, 1]`, and bilinearly upsample the float32 alpha matte back to `(origW, origH)` **before** fusing models.

```csharp
float[] rawOutput;
int[] dims;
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
```

```csharp
private static float[] PostprocessOutputPlane(
    float[] rawOutput, int offset, int length, bool applySigmoid, bool applyMinMax)
{
    var result = new float[length];
    bool needsSigmoid = applySigmoid;
    if (!needsSigmoid)
    {
        float sampleMin = float.MaxValue, sampleMax = float.MinValue;
        int step = Math.Max(1, length / 4096);
        for (int i = 0; i < length; i += step)
        {
            float v = rawOutput[offset + i];
            if (v < sampleMin) sampleMin = v;
            if (v > sampleMax) sampleMax = v;
        }
        if (sampleMin < -0.15f || sampleMax > 1.15f)
            needsSigmoid = true;
    }

    Parallel.For(0, length, i =>
    {
        float v = rawOutput[offset + i];
        result[i] = needsSigmoid
            ? 1f / (1f + MathF.Exp(-Math.Clamp(v, -40f, 40f)))
            : Math.Clamp(v, 0f, 1f);
    });

    if (applyMinMax)
    {
        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < length; i++)
        {
            if (result[i] < min) min = result[i];
            if (result[i] > max) max = result[i];
        }
        float range = max - min;
        if (range > 1e-5f && (min > 0.01f || max < 0.99f))
        {
            Parallel.For(0, length, i => result[i] = Math.Clamp((result[i] - min) / range, 0f, 1f));
        }
    }

    return result;
}
```

### Step 5: Paired Matte Fusion (`BiRefNet + BEN2`)
Pairing combines **BiRefNet's fine high-frequency edge/hair detail** with **BEN2's clean foreground confidence**:
- **Confident background** (`a1 < 0.03 && a2 < 0.03`) → `0f` (clears residual haze).
- **Confident foreground** (`a1 > 0.92 && a2 > 0.92`) → `Max(a1, a2)` (prevents interior pinholes).
- **Spurious background islands** (`Min < 0.02 && Max < 0.65`) → heavily attenuated (`min * 0.5 + max * 0.15`).
- **Soft boundary transitions** (`edgeSoftness = 4 * a1 * (1 - a1)`, peaking at `a1 = 0.5`): weights BiRefNet higher (`+0.20 * edgeSoftness`, up to `0.85` for HR Matting) so flyaway hair and fur strands from the 2048px matting branch are preserved.

```csharp
private static float[] FuseAlphaMattes(float[] birefAlpha, float[] ben2Alpha, bool highResMatting)
{
    int count = birefAlpha.Length;
    var fused = new float[count];
    float baseBirefWeight = highResMatting ? 0.65f : 0.55f;

    Parallel.For(0, count, i =>
    {
        float a1 = birefAlpha[i];
        float a2 = ben2Alpha[i];

        if (a1 < 0.03f && a2 < 0.03f) { fused[i] = 0f; return; }
        if (a1 > 0.92f && a2 > 0.92f) { fused[i] = MathF.Max(a1, a2); return; }

        float minA = MathF.Min(a1, a2);
        float maxA = MathF.Max(a1, a2);
        if (minA < 0.02f && maxA < 0.65f)
        {
            fused[i] = minA * 0.5f + maxA * 0.15f;
            return;
        }

        float edgeSoftness = 4f * a1 * (1f - a1);
        float wBiref = Math.Clamp(baseBirefWeight + 0.20f * edgeSoftness, 0.45f, 0.85f);
        if (MathF.Abs(a1 - a2) > 0.45f)
            wBiref = 0.50f;

        float blended = wBiref * a1 + (1f - wBiref) * a2;
        fused[i] = blended < 0.004f ? 0f : (blended > 0.996f ? 1f : blended);
    });

    return fused;
}
```

### Step 6: Foreground Color Estimation (Edge Color Decontamination)
Semi-transparent pixels (hair, glass, motion blur) contain blended background color (`I = α·F + (1 - α)·B`). Reusing a pure C# 2-pass $O(W \cdot H)$ separable sliding-window box blur (`FB_blur_fusion_foreground_estimator_2`, first at `r1 ∈ [24, 90]`, then at `r2 = 6`) recovers true foreground RGB `F` on boundary pixels without requiring OpenCV:

```csharp
// Core update per pixel inside BlurFusionPass:
float ba = blurredAlpha[i];
float bf = blurFA[i] / (ba + 1e-5f);
float bb = blurB1A[i] / ((1f - ba) + 1e-5f);
float a = alpha[i];
outF[i] = Math.Clamp(bf + a * (img[i] - a * bf - (1f - a) * bb), 0f, 1f);
```
See [FastForegroundEstimator.cs](file:///d:/owais/freelance/ipics-image-search/codebase/testing-apps/testing-in-app/Services/FastForegroundEstimator.cs) for the full buffer-reusing implementation.

### Step 7: Saving Transparent PNG vs. Compositing onto Selected Background
- **Transparent PNG**: Encode with `BitmapAlphaMode.Straight` so semi-transparent RGB values aren't quantized by premultiplication.
- **WinUI Preview (`SoftwareBitmapSource`)**: Convert straight BGRA → premultiplied BGRA (`BitmapAlphaMode.Premultiplied`) because XAML `<Image>` requires premultiplied alpha.
- **Save with Selected Background (Solid / Checkerboard / Custom Image)**:
  - For a custom imported background image, compute **cover (`UniformToFill`)** scaling (`bgScale = Max(W / bgW, H / bgH)`), bilinearly sample the background pixel, and alpha-blend: `out = fg * (a / 255f) + bg * (1 - a / 255f)` with `alpha = 255`.
  - Encode with `BitmapEncoder.JpegEncoderId` for `.jpg`/`.jpeg` or `BitmapEncoder.PngEncoderId` for `.png`.

### Step 8: Interactive Add / Remove Mask Brush (Non-Destructive)
To let users restore missed subject regions (**Add Mask**) or erase unwanted remnants (**Remove Mask**) at full image resolution:

1. **Preserve Source Pixels & Original AI Mask**: Store `SourceBgraStraightPixels` (original decoded RGB) and `OriginalAlphaMask` on `BackgroundRemovalResult` so erased pixels (`alpha = 0`) can regain their original RGB when painted back with **Add Mask**, and **Reset Mask** can revert to the unmodified AI mask.
2. **Map Pointer Coordinates Under `Stretch="Uniform"`**:
```csharp
double scale = Math.Min(boxW / imgW, boxH / imgH);
double offsetX = (boxW - imgW * scale) * 0.5;
double offsetY = (boxH - imgH * scale) * 0.5;
double imgX = (pointerPt.X - offsetX) / scale;
double imgY = (pointerPt.Y - offsetY) / scale;
double radiusPx = (brushDiameterDip * 0.5) / scale;
```
3. **Continuous Capsule-Segment Painting & Smoothstep Hardness**: Evaluate minimum distance to the stroke segment `(x0, y0) -> (x1, y1)` once per pixel in parallel across dirty rows and apply smoothstep falloff from `radiusPx * hardness` to `radiusPx`.
4. **Dirty-Row `WriteableBitmap` Updates & Debounced Commit**: Throttle `PointerMoved` strokes to ~16ms, upload only the modified horizontal scanline band (`PushPremulRowsToBitmap(minY, maxY)` + `Invalidate()`), and debounce disk PNG commits by 300ms after `PointerReleased` (`MaskBrushEditor.cs`). Keep `Padding="0"` on the pointer-capture container (`Margin="12"` on `PreviewImage`) so the cursor ellipse (`BrushCursorCanvas`) and painted pixels align exactly across all brush sizes and zoom factors (`1.0x–8.0x`).

### Step 9: Metadata Strip Stamping (`MetadataOverlayRenderer`)
When **Print Metadata** is enabled, `MetadataOverlayRenderer.AppendMetadataStrip` appends a dark `#141418` footer strip below the exported image using Win32 GDI (`CreateDIBSection` + `DrawTextW` with `Segoe UI`) recording `Pipeline`, `Time Taken` (total + per-stage), `DirectML GPU: Enabled/Disabled`, `Refine Edge Colors: Enabled/Disabled`, dimensions, and timestamp so saved outputs can be compared side-by-side.

---

## 5. Checklist for Re-Implementing in Another App

1. Add `Microsoft.ML.OnnxRuntime.DirectML` (`1.24.4`) + `WindowsAppSDKMLPassthroughOnnxRuntime=true` + `DeduplicateOnnxRuntimeForMsix` target if using Windows App SDK 2.x.
2. Download `birefnet_general_fp16.onnx`, `birefnet_hr_matting_fp16.onnx`, and `ben2_base.onnx`.
3. Never keep multiple large ONNX sessions open simultaneously on ≤6 GB VRAM GPUs.
4. Always handle `TensorElementType.Float16` output tensors (`BEN2_Base.onnx`).
5. Decode source images with `ExifOrientationMode.RespectExifOrientation` and `BitmapAlphaMode.Straight`.
6. Upsample alpha mattes in `float32` before fusion and run `FastForegroundEstimator` before saving or compositing.
7. Retain `SourceBgraStraightPixels` and `OriginalAlphaMask` to support non-destructive Add/Remove Mask brushing, Undo, and Reset.
