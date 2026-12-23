# iPics Studio — BiRefNet + BEN2 Background Studio (WinUI 3)

A .NET 10 WinUI 3 desktop application (opens maximized on startup) for browsing local photo folders, removing backgrounds using **BiRefNet** (General Cutouts & High-Res Matting) paired with **BEN2**, refining masks with an **Add/Remove Mask Brush**, viewing photos in **Windows Photos (PiP)**, checking **PrinterInfo**, embedding **Excel**, **Word**, and **Zoho Mail**, and managing ONNX **Models**.

---

## Tabs & Features

### 1. `My App` Tab — Photo Browser & Background Removal Studio
- **Folder Browser**: Pick any folder (`Select Folder`) to load `.jpg`, `.jpeg`, `.png`, `.webp`, `.bmp`, `.tif`, `.tiff`, `.gif`, `.heic`, and `.heif` images with asynchronous thumbnail decoding.
- **Per-Photo Windows Photos Button**: Every photo card includes an **Open in Photos** button that opens the image in the `Photo` tab using `Microsoft.Windows.Photos`.
- **Paired AI Background Removal** (see [bgremovepipe.md](bgremovepipe.md)):
  - `BiRefNet HR Matting + BEN2 (Paired)` *(Default)* — 2048×2048 high-res soft-alpha matting paired with BEN2 confidence guidance.
  - `BiRefNet General + BEN2 (Paired)` — 1024×1024 general cutout paired with BEN2.
  - Individual modes: `BiRefNet HR Matting Only`, `BiRefNet General Only`, `BEN2 Base Only`.
  - **DirectML GPU Acceleration** with automatic CPU fallback, **Refine Edge Colors** (Fast Blur Fusion color decontamination), single-image or **Process All** batch mode (`_cutouts\` subfolder).
- **Print Metadata**:
  - Checking **Print Metadata** displays pipeline, per-stage & total time taken, `DirectML GPU: Enabled/Disabled`, and `Refine Edge Colors: Enabled/Disabled` on a dedicated banner below the preview, **and** stamps a crisp metadata footer strip onto saved PNG/JPEG files for side-by-side comparison.
- **Interactive Add / Remove Mask Brush & Zoom**:
  - **Add Mask**: Restore original foreground pixels; **Remove Mask**: Erase remaining background pixels.
  - Dirty-row `WriteableBitmap` uploads, 60fps pointer throttling, and 300ms debounced disk commits.
  - **Zoom & Pan**: Zoom `100%–800%` via Mouse Wheel or `+` / `-` / `Fit`, pan via Right-click / Middle-click drag or scrollbars, adjust **Size** (`6px–140px`) and **Hardness** (`10%–100%`), **Undo** (up to 15 strokes), and **Reset Mask**.
- **Custom Background & Export**:
  - Preview over **Checkerboard**, **Dark**, **White**, **Teal Screen**, or **Import BG** (any custom background image).
  - **Save PNG** (transparent cutout) or **Save w/ BG** (composited full-resolution `.png` / `.jpg` with the selected or imported background).

### 2. `Photo` Tab — Windows Photos Picture-in-Picture
- Docks `Microsoft.Windows.Photos` inside the `Photo` tab, with **Float PiP**, **Reload**, and **Close Photos** controls.

### 3. `Custom Apps` Tab — Embedded Chrome (Zoho Mail, Hardcoded URLs Only)
- Opens **Zoho Mail** (`https://mail.zoho.com`) inside an isolated Google Chrome `--app` window (no editable address bar).
- Edit allowed URLs in [`Configuration/CustomAppsConfig.cs`](Configuration/CustomAppsConfig.cs).

### 4. `PrinterInfo` Tab
- Native Windows Print Spooler (`winspool.drv`) dashboard showing installed/network printers, default printer badge, status, driver, port, location, queued jobs, and one-click **Properties** / **Windows Printer Settings**.

### 5. `Excel` & `Word` Tabs
- Embeds local Microsoft Excel (`EXCEL.EXE /x`) and Microsoft Word (`WINWORD.EXE /w /q`) smoothly inside their tabs with **New / Focus**, **Open Workbook / Document...**, and **Close** controls.

### 6. `Models` Tab
- Browse downloaded ONNX models (`birefnet_general_fp16.onnx`, `birefnet_hr_matting_fp16.onnx`, `ben2_base.onnx`), inspect disk status/sizes, **Download / Re-download**, **Delete**, **Download All Missing**, **Open Models Folder**, or update download URLs (e.g. GitHub Releases links) directly in the UI or in [`Models/BackgroundRemovalModels.cs`](Models/BackgroundRemovalModels.cs).

---

## Build & Run

```powershell
# Build
dotnet build -p:Platform=x64

# Run (close any existing instance before running)
dotnet run -p:Platform=x64
```
