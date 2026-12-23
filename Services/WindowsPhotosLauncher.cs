using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.System;

namespace testing_in_app.Services
{
    public sealed record PhotosLaunchResult(bool Success, IntPtr WindowHandle);

    /// <summary>
    /// Opens image files in the Windows Photos app and locates its window handle
    /// so it can be embedded Picture-in-Picture inside the Photo tab.
    /// </summary>
    public static class WindowsPhotosLauncher
    {
        private const string WindowsPhotosPackageFamilyName = "Microsoft.Windows.Photos_8wekyb3d8bbwe";

        public static async Task<PhotosLaunchResult> OpenInWindowsPhotosAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new PhotosLaunchResult(false, IntPtr.Zero);

            bool launched = false;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(filePath));
                var options = new LauncherOptions
                {
                    TargetApplicationPackageFamilyName = WindowsPhotosPackageFamilyName
                };

                launched = await Launcher.LaunchFileAsync(file, options);
                if (!launched)
                {
                    launched = await Launcher.LaunchFileAsync(file);
                }
            }
            catch
            {
                // Fall back to ShellExecute below.
            }

            if (!launched)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
                    launched = true;
                }
                catch
                {
                    return new PhotosLaunchResult(false, IntPtr.Zero);
                }
            }

            // Poll briefly for the Windows Photos window handle so we can dock it inside the Photo tab.
            string fileNameNoExt = Path.GetFileNameWithoutExtension(filePath);
            IntPtr hwnd = await WaitForPhotosWindowAsync(fileNameNoExt, TimeSpan.FromSeconds(6), cancellationToken);
            return new PhotosLaunchResult(launched, hwnd);
        }

        private static async Task<IntPtr> WaitForPhotosWindowAsync(
            string expectedTitlePart,
            TimeSpan timeout,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            IntPtr bestMatch = IntPtr.Zero;

            while (sw.Elapsed < timeout && !ct.IsCancellationRequested)
            {
                var photosPids = Process.GetProcessesByName("Photos")
                    .Select(p => (uint)p.Id)
                    .ToHashSet();

                if (photosPids.Count > 0)
                {
                    var candidates = FindTopLevelWindowsForPids(photosPids);
                    if (candidates.Count > 0)
                    {
                        var titleMatch = candidates.FirstOrDefault(c =>
                            c.Title.Contains(expectedTitlePart, StringComparison.OrdinalIgnoreCase));
                        bestMatch = titleMatch.Hwnd != IntPtr.Zero ? titleMatch.Hwnd : candidates[0].Hwnd;
                        if (bestMatch != IntPtr.Zero)
                            return bestMatch;
                    }
                }

                await Task.Delay(120, ct);
            }

            return bestMatch;
        }

        private static List<(IntPtr Hwnd, string Title)> FindTopLevelWindowsForPids(HashSet<uint> targetPids)
        {
            var results = new List<(IntPtr Hwnd, string Title)>();
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd))
                    return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!targetPids.Contains(pid))
                    return true;

                if (GetWindowRect(hWnd, out RECT rect))
                {
                    if ((rect.Right - rect.Left) < 100 || (rect.Bottom - rect.Top) < 100)
                        return true;
                }

                int len = GetWindowTextLength(hWnd);
                var sb = new System.Text.StringBuilder(Math.Max(1, len + 1));
                GetWindowText(hWnd, sb, sb.Capacity);
                results.Add((hWnd, sb.ToString()));
                return true;
            }, IntPtr.Zero);

            return results;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
    }
}
