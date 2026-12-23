using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace testing_in_app.Services
{
    public enum OfficeAppKind
    {
        Excel,
        Word
    }

    /// <summary>
    /// Launches isolated Microsoft Excel (/x) and Microsoft Word (/w /q) instances
    /// and resolves their top-level HWND (XLMAIN / OpusApp) for smooth embedding.
    /// </summary>
    public sealed class OfficeHostService : IDisposable
    {
        private readonly OfficeAppKind _kind;
        private IntPtr _hwnd;

        public OfficeHostService(OfficeAppKind kind)
        {
            _kind = kind;
        }

        public static string? FindExecutable(OfficeAppKind kind)
        {
            string exeName = kind == OfficeAppKind.Excel ? "EXCEL.EXE" : "WINWORD.EXE";
            string[] candidates =
            [
                Path.Combine(@"C:\Program Files\Microsoft Office\root\Office16", exeName),
                Path.Combine(@"C:\Program Files (x86)\Microsoft Office\root\Office16", exeName),
                Path.Combine(@"C:\Program Files\Microsoft Office\Office16", exeName)
            ];
            return candidates.FirstOrDefault(File.Exists);
        }

        public IntPtr CurrentWindowHandle =>
            _hwnd != IntPtr.Zero && IsWindow(_hwnd) ? _hwnd : IntPtr.Zero;

        public async Task<IntPtr> LaunchOrOpenFileAsync(string? filePath = null, CancellationToken cancellationToken = default)
        {
            string? exe = FindExecutable(_kind)
                ?? throw new FileNotFoundException($"Microsoft {_kind} was not found on this device.");

            // Close any previous hosted instance if opening a fresh file so it stays docked smoothly.
            if (CurrentWindowHandle != IntPtr.Zero)
            {
                Close();
                await Task.Delay(250, cancellationToken);
            }

            string targetClass = _kind == OfficeAppKind.Excel ? "XLMAIN" : "OpusApp";
            var existingHwnds = FindWindowsByClass(targetClass);

            string baseFlags = _kind == OfficeAppKind.Excel ? "/x" : "/w /q";
            string args = string.IsNullOrWhiteSpace(filePath)
                ? baseFlags
                : $"{baseFlags} \"{filePath}\"";

            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false
            });

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(12) && !cancellationToken.IsCancellationRequested)
            {
                var current = FindWindowsByClass(targetClass);
                var added = current.FirstOrDefault(h => !existingHwnds.Contains(h));
                if (added != IntPtr.Zero)
                {
                    _hwnd = added;
                    return _hwnd;
                }

                await Task.Delay(150, cancellationToken);
            }

            return _hwnd;
        }

        public void Close()
        {
            if (_hwnd != IntPtr.Zero && IsWindow(_hwnd))
            {
                PostMessage(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
            _hwnd = IntPtr.Zero;
        }

        public void Dispose() => Close();

        private static HashSet<IntPtr> FindWindowsByClass(string className)
        {
            var result = new HashSet<IntPtr>();
            var sb = new System.Text.StringBuilder(128);

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd))
                    return true;

                sb.Clear();
                GetClassNameW(hWnd, sb, sb.Capacity);
                if (string.Equals(sb.ToString(), className, StringComparison.Ordinal))
                {
                    if (GetWindowRect(hWnd, out RECT r) && (r.Right - r.Left) >= 150 && (r.Bottom - r.Top) >= 150)
                    {
                        result.Add(hWnd);
                    }
                }
                return true;
            }, IntPtr.Zero);

            return result;
        }

        private const uint WM_CLOSE = 0x0010;
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    }
}
