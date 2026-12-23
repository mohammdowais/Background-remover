using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using testing_in_app.Configuration;

namespace testing_in_app.Services
{
    /// <summary>
    /// Launches an isolated Google Chrome instance restricted strictly to hardcoded URLs
    /// defined in <see cref="CustomAppsConfig"/> and returns its HWND for embedding inside
    /// the WinUI "Custom Apps" tab.
    /// </summary>
    public sealed class ChromeHostService : IDisposable
    {
        private readonly string _profileDir;
        private Process? _chromeProcess;
        private IntPtr _chromeHwnd;

        public ChromeHostService()
        {
            _profileDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "testing-in-app",
                "ChromeCustomAppsProfile");
            Directory.CreateDirectory(_profileDir);
        }

        public static string? FindChromeExecutable()
        {
            string[] candidates =
            [
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
            ];
            return candidates.FirstOrDefault(File.Exists);
        }

        public IntPtr CurrentWindowHandle =>
            _chromeHwnd != IntPtr.Zero && IsWindow(_chromeHwnd) ? _chromeHwnd : IntPtr.Zero;

        public async Task<IntPtr> OpenHardcodedUrlAsync(string url, CancellationToken cancellationToken = default)
        {
            if (!CustomAppsConfig.IsAllowedUrl(url))
            {
                throw new InvalidOperationException(
                    $"Blocked URL '{url}'. Only hardcoded URLs in CustomAppsConfig.AllowedApps are permitted.");
            }

            string? chromeExe = FindChromeExecutable()
                ?? throw new FileNotFoundException("Google Chrome (chrome.exe) was not found on this device.");

            bool alreadyRunning = _chromeHwnd != IntPtr.Zero && IsWindow(_chromeHwnd);

            // In --app mode, replace the previous app window so the new hardcoded URL stays docked inside the tab.
            if (alreadyRunning && CustomAppsConfig.UseAppMode)
            {
                CloseChrome();
                await Task.Delay(250, cancellationToken);
                alreadyRunning = false;
            }

            var existingHwnds = GetAllVisibleChromeWindows();

            string urlArg = CustomAppsConfig.UseAppMode
                ? $"--app=\"{url}\""
                : $"--new-window \"{url}\"";

            string args = alreadyRunning
                ? $"--user-data-dir=\"{_profileDir}\" --no-first-run --no-default-browser-check \"{url}\""
                : $"--user-data-dir=\"{_profileDir}\" {urlArg} --no-first-run --no-default-browser-check --hide-crash-restore-bubble";

            var psi = new ProcessStartInfo
            {
                FileName = chromeExe,
                Arguments = args,
                UseShellExecute = false
            };

            var proc = Process.Start(psi);
            if (!alreadyRunning)
            {
                _chromeProcess = proc;
            }

            if (alreadyRunning)
            {
                return _chromeHwnd;
            }

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(10) && !cancellationToken.IsCancellationRequested)
            {
                var currentHwnds = GetAllVisibleChromeWindows();
                var added = currentHwnds.FirstOrDefault(h => !existingHwnds.Contains(h));
                if (added != IntPtr.Zero)
                {
                    _chromeHwnd = added;
                    return _chromeHwnd;
                }

                if (_chromeProcess is not null && !_chromeProcess.HasExited)
                {
                    _chromeProcess.Refresh();
                    if (_chromeProcess.MainWindowHandle != IntPtr.Zero && IsWindowVisible(_chromeProcess.MainWindowHandle))
                    {
                        _chromeHwnd = _chromeProcess.MainWindowHandle;
                        return _chromeHwnd;
                    }
                }

                await Task.Delay(150, cancellationToken);
            }

            return _chromeHwnd;
        }

        public void CloseChrome()
        {
            if (_chromeHwnd != IntPtr.Zero && IsWindow(_chromeHwnd))
            {
                PostMessage(_chromeHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
            _chromeHwnd = IntPtr.Zero;
            _chromeProcess = null;
        }

        public void Dispose()
        {
            CloseChrome();
        }

        private static HashSet<IntPtr> GetAllVisibleChromeWindows()
        {
            var pids = Process.GetProcessesByName("chrome").Select(p => (uint)p.Id).ToHashSet();
            var hwnds = new HashSet<IntPtr>();
            if (pids.Count == 0)
                return hwnds;

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd))
                    return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!pids.Contains(pid))
                    return true;

                if (GetWindowRect(hWnd, out RECT r) && (r.Right - r.Left) >= 150 && (r.Bottom - r.Top) >= 150)
                {
                    hwnds.Add(hWnd);
                }
                return true;
            }, IntPtr.Zero);

            return hwnds;
        }

        private const uint WM_CLOSE = 0x0010;
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    }
}
