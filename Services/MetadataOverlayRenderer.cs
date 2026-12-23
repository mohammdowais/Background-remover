using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using testing_in_app.Models;

namespace testing_in_app.Services
{
    /// <summary>
    /// Renders a crisp metadata footer strip directly onto saved BGRA8 images
    /// (pipeline, time taken, DirectML GPU, Refine Edge Colors, dimensions) so
    /// exported outputs can be compared side-by-side.
    /// </summary>
    public static class MetadataOverlayRenderer
    {
        public static (byte[] BgraPixels, int Width, int Height) AppendMetadataStrip(
            byte[] sourceBgra,
            int width,
            int height,
            BackgroundRemovalResult meta,
            string? extraLabel = null)
        {
            int barHeight = Math.Clamp(Math.Max(width, height) / 22, 56, 160);
            int fontPx = Math.Clamp((int)(barHeight * 0.30), 13, 38);
            int newHeight = height + barHeight;

            var stageParts = new List<string>();
            if (meta.BiRefNetElapsed is { } b) stageParts.Add($"BiRefNet {b.TotalSeconds:F2}s");
            if (meta.Ben2Elapsed is { } n) stageParts.Add($"BEN2 {n.TotalSeconds:F2}s");
            if (meta.PostprocessElapsed is { } p) stageParts.Add($"Refine {p.TotalSeconds:F2}s");
            string breakdown = stageParts.Count > 0 ? $" ({string.Join(" + ", stageParts)})" : string.Empty;

            string line1 = $"Pipeline: {meta.ModelSummary}   |   Time Taken: {meta.Elapsed.TotalSeconds:F2}s{breakdown}";
            string bgPart = string.IsNullOrEmpty(extraLabel) ? string.Empty : $"   |   BG: {extraLabel}";
            string line2 =
                $"DirectML GPU: {(meta.DirectMlRequested ? "Enabled" : "Disabled")} ({meta.ExecutionProvider})   |   " +
                $"Refine Edge Colors: {(meta.RefineEdgesEnabled ? "Enabled" : "Disabled")}{bgPart}   |   " +
                $"{width}×{height} px   |   {DateTime.Now:yyyy-MM-dd HH:mm:ss}";

            byte[] stripBgra = RenderStripWithGdi(width, barHeight, fontPx, line1, line2);

            var combined = new byte[width * newHeight * 4];
            Buffer.BlockCopy(sourceBgra, 0, combined, 0, sourceBgra.Length);
            Buffer.BlockCopy(stripBgra, 0, combined, sourceBgra.Length, stripBgra.Length);
            return (combined, width, newHeight);
        }

        private static byte[] RenderStripWithGdi(int width, int barHeight, int fontPx, string line1, string line2)
        {
            var strip = new byte[width * barHeight * 4];

            IntPtr hdc = CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
                return FillSolidFallback(strip);

            IntPtr hBitmap = IntPtr.Zero;
            IntPtr hOldBitmap = IntPtr.Zero;
            IntPtr hFont = IntPtr.Zero;
            IntPtr hOldFont = IntPtr.Zero;

            try
            {
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -barHeight, // top-down DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0 // BI_RGB
                    }
                };

                hBitmap = CreateDIBSection(hdc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
                if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                    return FillSolidFallback(strip);

                hOldBitmap = SelectObject(hdc, hBitmap);

                // Paint dark background (#141418)
                IntPtr brush = CreateSolidBrush(0x00181414); // COLORREF: 0x00BBGGRR
                var fillRect = new RECT { Left = 0, Top = 0, Right = width, Bottom = barHeight };
                FillRect(hdc, ref fillRect, brush);
                DeleteObject(brush);

                // Subtle top divider line (#383842)
                IntPtr lineBrush = CreateSolidBrush(0x00423838);
                var dividerRect = new RECT { Left = 0, Top = 0, Right = width, Bottom = Math.Max(1, barHeight / 32) };
                FillRect(hdc, ref dividerRect, lineBrush);
                DeleteObject(lineBrush);

                hFont = CreateFontW(
                    -fontPx, 0, 0, 0,
                    FW_SEMIBOLD, 0, 0, 0,
                    DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY,
                    DEFAULT_PITCH | FF_SWISS, "Segoe UI");
                if (hFont != IntPtr.Zero)
                    hOldFont = SelectObject(hdc, hFont);

                SetBkMode(hdc, TRANSPARENT);
                SetTextColor(hdc, 0x00F4F4F5);

                int padX = Math.Clamp(width / 48, 12, 36);
                int topPad = Math.Max(4, barHeight / 8);
                int midY = barHeight / 2;

                var rect1 = new RECT { Left = padX, Top = topPad, Right = width - padX, Bottom = midY + 2 };
                DrawTextW(hdc, line1, line1.Length, ref rect1, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);

                SetTextColor(hdc, 0x00D4D4D8);
                var rect2 = new RECT { Left = padX, Top = midY, Right = width - padX, Bottom = barHeight - topPad };
                DrawTextW(hdc, line2, line2.Length, ref rect2, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);

                GdiFlush();
                Marshal.Copy(bitsPtr, strip, 0, strip.Length);

                // Ensure alpha channel is 255 across the opaque metadata footer strip
                for (int i = 3; i < strip.Length; i += 4)
                {
                    strip[i] = 255;
                }

                return strip;
            }
            finally
            {
                if (hOldFont != IntPtr.Zero) SelectObject(hdc, hOldFont);
                if (hFont != IntPtr.Zero) DeleteObject(hFont);
                if (hOldBitmap != IntPtr.Zero) SelectObject(hdc, hOldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                DeleteDC(hdc);
            }
        }

        private static byte[] FillSolidFallback(byte[] strip)
        {
            for (int i = 0; i < strip.Length; i += 4)
            {
                strip[i] = 24;
                strip[i + 1] = 20;
                strip[i + 2] = 20;
                strip[i + 3] = 255;
            }
            return strip;
        }

        private const int FW_SEMIBOLD = 600;
        private const int DEFAULT_CHARSET = 1;
        private const int OUT_DEFAULT_PRECIS = 0;
        private const int CLIP_DEFAULT_PRECIS = 0;
        private const int ANTIALIASED_QUALITY = 4;
        private const int DEFAULT_PITCH = 0;
        private const int FF_SWISS = 2 << 4;
        private const int TRANSPARENT = 1;
        private const uint DT_LEFT = 0x00000000;
        private const uint DT_VCENTER = 0x00000004;
        private const uint DT_SINGLELINE = 0x00000020;
        private const uint DT_END_ELLIPSIS = 0x00008000;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int color);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight, uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

        [DllImport("gdi32.dll")]
        private static extern int SetBkMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        private static extern int SetTextColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        private static extern bool GdiFlush();

        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);
    }
}
