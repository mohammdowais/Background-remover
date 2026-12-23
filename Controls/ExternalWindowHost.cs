using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using WinRT.Interop;

namespace testing_in_app.Controls
{
    /// <summary>
    /// Hosts an external Win32 / Windows app HWND cleanly inside a WinUI 3 layout slot.
    /// Handles un-maximizing, border stripping, DPI-accurate bounds synchronization,
    /// and optional floating Picture-in-Picture mode.
    /// </summary>
    public sealed class ExternalWindowHost : Grid
    {
        private Window? _ownerWindow;
        private IntPtr _ownerHwnd;
        private IntPtr _hostedHwnd;
        private IntPtr _originalStyle;
        private bool _isTabVisible = true;
        private bool _isFloatingPip;
        private DispatcherTimer? _syncTimer;

        public event EventHandler? HostedWindowClosed;

        public bool HasHostedWindow => _hostedHwnd != IntPtr.Zero && IsWindow(_hostedHwnd);
        public bool IsFloatingPip => _isFloatingPip;

        public ExternalWindowHost()
        {
            SizeChanged += (_, _) => SyncBounds();
            LayoutUpdated += (_, _) =>
            {
                if (_isTabVisible && HasHostedWindow)
                    SyncBounds();
            };
        }

        public void InitializeOwner(Window ownerWindow)
        {
            if (_ownerWindow is not null)
                return;

            _ownerWindow = ownerWindow;
            _ownerHwnd = WindowNative.GetWindowHandle(ownerWindow);

            _ownerWindow.AppWindow.Changed += AppWindow_Changed;
            _ownerWindow.Closed += (_, _) => Detach(closeHostedWindow: true);

            _syncTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _syncTimer.Tick += SyncTimer_Tick;
        }

        private void SyncTimer_Tick(object? sender, object e)
        {
            if (_hostedHwnd == IntPtr.Zero)
            {
                _syncTimer?.Stop();
                return;
            }

            if (!IsWindow(_hostedHwnd))
            {
                _hostedHwnd = IntPtr.Zero;
                _syncTimer?.Stop();
                HostedWindowClosed?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (_isTabVisible && !_isFloatingPip)
            {
                SyncBounds();
            }
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPositionChange || args.DidSizeChange || args.DidVisibilityChange)
            {
                SyncBounds();
            }
        }

        public async void AttachWindow(IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero || !IsWindow(targetHwnd))
                return;

            if (_hostedHwnd != IntPtr.Zero && _hostedHwnd != targetHwnd)
            {
                Detach(closeHostedWindow: false);
            }

            _hostedHwnd = targetHwnd;
            _originalStyle = GetWindowLongPtr(_hostedHwnd, GWL_STYLE);

            // Restore if the external window opened maximized (e.g., Windows Photos).
            if (IsZoomed(_hostedHwnd))
            {
                ShowWindow(_hostedHwnd, SW_RESTORE);
            }

            // Strip caption/borders/maximize state while keeping WS_CLIPCHILDREN | WS_CLIPSIBLINGS
            // so hardware-accelerated child surfaces (Chrome RenderWidget, WinUI Photos) paint properly.
            long style = _originalStyle.ToInt64();
            style &= ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_MAXIMIZE | WS_CHILD);
            style |= WS_POPUP | WS_CLIPCHILDREN | WS_CLIPSIBLINGS;

            SetWindowLongPtr(_hostedHwnd, GWL_STYLE, new IntPtr(style));

            if (_ownerHwnd != IntPtr.Zero)
            {
                SetWindowLongPtr(_hostedHwnd, GWLP_HWNDPARENT, _ownerHwnd);
            }

            SetWindowPos(
                _hostedHwnd,
                _isFloatingPip ? HWND_TOPMOST : HWND_TOP,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            SetHostVisible(_isTabVisible || _isFloatingPip);
            SyncBounds(forceRaiseZOrder: true);
            _syncTimer?.Start();

            // Re-sync briefly after attach in case the external app (Photos/Chrome) adjusts its own window on load.
            await Task.Delay(250);
            if (_hostedHwnd == targetHwnd) SyncBounds();
            await Task.Delay(450);
            if (_hostedHwnd == targetHwnd) SyncBounds();
        }

        public void SetFloatingPip(bool floating)
        {
            if (_isFloatingPip == floating)
                return;

            _isFloatingPip = floating;
            if (!HasHostedWindow)
                return;

            if (floating)
            {
                long style = GetWindowLongPtr(_hostedHwnd, GWL_STYLE).ToInt64();
                style = (style & ~WS_CHILD) | WS_POPUP | WS_THICKFRAME | WS_CAPTION | WS_SYSMENU | WS_CLIPCHILDREN;
                SetWindowLongPtr(_hostedHwnd, GWL_STYLE, new IntPtr(style));
                if (_ownerHwnd != IntPtr.Zero)
                    SetWindowLongPtr(_hostedHwnd, GWLP_HWNDPARENT, _ownerHwnd);

                if (_ownerHwnd != IntPtr.Zero && GetWindowRect(_ownerHwnd, out RECT ownerRect))
                {
                    double scale = XamlRoot?.RasterizationScale ?? 1.0;
                    int pipW = (int)Math.Round(460 * scale);
                    int pipH = (int)Math.Round(340 * scale);
                    int x = Math.Max(ownerRect.Left + 24, ownerRect.Right - pipW - 28);
                    int y = Math.Max(ownerRect.Top + 64, ownerRect.Bottom - pipH - 36);
                    SetWindowPos(
                        _hostedHwnd, HWND_TOPMOST,
                        x, y, pipW, pipH,
                        SWP_SHOWWINDOW | SWP_FRAMECHANGED | SWP_NOACTIVATE);
                }
            }
            else
            {
                IntPtr current = _hostedHwnd;
                _hostedHwnd = IntPtr.Zero;
                AttachWindow(current);
            }
        }

        public void SetTabActive(bool isActive)
        {
            _isTabVisible = isActive;
            if (!HasHostedWindow)
                return;

            if (_isFloatingPip)
            {
                SetHostVisible(true);
                return;
            }

            SetHostVisible(isActive);
            if (isActive)
            {
                SyncBounds(forceRaiseZOrder: true);
            }
        }

        public void SyncBounds(bool forceRaiseZOrder = false)
        {
            if (!HasHostedWindow || _ownerHwnd == IntPtr.Zero || XamlRoot is null)
                return;

            if (_isFloatingPip || !_isTabVisible)
                return;

            if (IsIconic(_ownerHwnd))
            {
                ShowWindow(_hostedHwnd, SW_HIDE);
                return;
            }

            if (ActualWidth < 32 || ActualHeight < 32)
                return;

            double scale = XamlRoot.RasterizationScale;
            int width = Math.Max(100, (int)Math.Round(ActualWidth * scale));
            int height = Math.Max(100, (int)Math.Round(ActualHeight * scale));

            Point origin = TransformToVisual(null).TransformPoint(new Point(0, 0));
            var screenPt = new POINT
            {
                X = (int)Math.Round(origin.X * scale),
                Y = (int)Math.Round(origin.Y * scale)
            };
            ClientToScreen(_ownerHwnd, ref screenPt);

            if (IsZoomed(_hostedHwnd))
            {
                ShowWindow(_hostedHwnd, SW_RESTORE);
            }

            // Compare against the hosted window's ACTUAL current rect so self-resizes are always corrected.
            if (!forceRaiseZOrder && GetWindowRect(_hostedHwnd, out RECT currentRect))
            {
                int curW = currentRect.Right - currentRect.Left;
                int curH = currentRect.Bottom - currentRect.Top;
                if (Math.Abs(currentRect.Left - screenPt.X) <= 1 &&
                    Math.Abs(currentRect.Top - screenPt.Y) <= 1 &&
                    Math.Abs(curW - width) <= 1 &&
                    Math.Abs(curH - height) <= 1 &&
                    IsWindowVisible(_hostedHwnd))
                {
                    return;
                }
            }

            uint flags = SWP_SHOWWINDOW | SWP_NOACTIVATE;
            if (!forceRaiseZOrder)
                flags |= SWP_NOZORDER;

            SetWindowPos(
                _hostedHwnd,
                HWND_TOP,
                screenPt.X, screenPt.Y, width, height,
                flags);
        }

        public void Detach(bool closeHostedWindow)
        {
            _syncTimer?.Stop();

            if (_hostedHwnd == IntPtr.Zero)
                return;

            IntPtr hwnd = _hostedHwnd;
            _hostedHwnd = IntPtr.Zero;

            if (!IsWindow(hwnd))
                return;

            if (closeHostedWindow)
            {
                PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                if (_originalStyle != IntPtr.Zero)
                    SetWindowLongPtr(hwnd, GWL_STYLE, _originalStyle);
                SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
                ShowWindow(hwnd, SW_SHOW);
            }
        }

        private void SetHostVisible(bool visible)
        {
            if (!HasHostedWindow)
                return;

            ShowWindow(_hostedHwnd, visible ? SW_SHOWNA : SW_HIDE);
        }

        #region Win32 P/Invoke

        private const int GWL_STYLE = -16;
        private const int GWLP_HWNDPARENT = -8;

        private const long WS_CAPTION = 0x00C00000L;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_MINIMIZEBOX = 0x00020000L;
        private const long WS_MAXIMIZEBOX = 0x00010000L;
        private const long WS_SYSMENU = 0x00080000L;
        private const long WS_MAXIMIZE = 0x01000000L;
        private const long WS_POPUP = 0x80000000L;
        private const long WS_CHILD = 0x40000000L;
        private const long WS_CLIPSIBLINGS = 0x04000000L;
        private const long WS_CLIPCHILDREN = 0x02000000L;

        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;
        private const int SW_SHOWNA = 8;
        private const int SW_RESTORE = 9;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint WM_CLOSE = 0x0010;

        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        private static readonly IntPtr HWND_TOPMOST = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
            IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

        #endregion
    }
}
