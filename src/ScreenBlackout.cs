using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

namespace USBGuard
{
    public static class ScreenBlackout
    {
        private const int NoiseTileSize = 256;
        private const int DryRunNoiseDurationMs = 120;
        private const int DryRunBlackDurationMs = 230;

        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const int WM_SETCURSOR = 0x0020;
        private const int WM_GETMINMAXINFO = 0x0024;
        private const int WM_DPICHANGED = 0x02E0;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const int SC_MONITORPOWER = 0xF170;
        private const int MONITOR_POWER_OFF = 2;

        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_NOOWNERZORDER = 0x0200;
        private const uint SWP_NOSENDCHANGING = 0x0400;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private static readonly object OverlayLock = new object();
        private static readonly List<BlackoutOverlayForm> ActiveOverlays = new List<BlackoutOverlayForm>();
        private static bool _cursorHiddenByActiveOverlays = false;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(
            IntPtr hdc,
            IntPtr lprcClip,
            MonitorEnumProc lpfnEnum,
            IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr hCursor);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd,
            int dwAttribute,
            ref int pvAttribute,
            int cbAttribute);

        /// <summary>
        /// Enumerates exact physical monitor rectangles via Win32 EnumDisplayMonitors + GetMonitorInfoW
        /// (MONITORINFO.rcMonitor, covering the full monitor including taskbar), falling back to
        /// Screen.AllScreens and virtual desktop metrics only if Win32 enumeration yields none.
        /// </summary>
        public static List<Rectangle> GetMonitorBounds()
        {
            List<Rectangle> raw = new List<Rectangle>();

            try
            {
                MonitorEnumProc callback = delegate(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData)
                {
                    MONITORINFO info = new MONITORINFO();
                    info.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                    if (GetMonitorInfoW(hMonitor, ref info))
                    {
                        int width = info.rcMonitor.Right - info.rcMonitor.Left;
                        int height = info.rcMonitor.Bottom - info.rcMonitor.Top;
                        if (width > 0 && height > 0)
                        {
                            raw.Add(new Rectangle(info.rcMonitor.Left, info.rcMonitor.Top, width, height));
                        }
                    }
                    return true;
                };

                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
                GC.KeepAlive(callback);
            }
            catch
            {
                // Fall back to managed Screen.AllScreens below.
            }

            List<Rectangle> normalized = NormalizeMonitorBounds(raw);
            if (normalized.Count > 0)
            {
                return normalized;
            }

            // Fallback 1: System.Windows.Forms.Screen.AllScreens
            raw.Clear();
            try
            {
                Screen[] screens = Screen.AllScreens;
                if (screens != null)
                {
                    for (int i = 0; i < screens.Length; i++)
                    {
                        if (screens[i] != null)
                        {
                            raw.Add(screens[i].Bounds);
                        }
                    }
                }
            }
            catch
            {
                // Fall back to virtual desktop metrics below.
            }

            normalized = NormalizeMonitorBounds(raw);
            if (normalized.Count > 0)
            {
                return normalized;
            }

            // Fallback 2: Win32 virtual screen metrics
            try
            {
                int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
                int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
                if (vw > 0 && vh > 0)
                {
                    normalized.Add(new Rectangle(vx, vy, vw, vh));
                    return normalized;
                }
            }
            catch
            {
            }

            // Fallback 3: SystemInformation.VirtualScreen
            try
            {
                Rectangle vs = SystemInformation.VirtualScreen;
                if (vs.Width > 0 && vs.Height > 0)
                {
                    normalized.Add(vs);
                }
            }
            catch
            {
            }

            return normalized;
        }

        /// <summary>
        /// Filters invalid (non-positive width/height) and duplicate rectangles while faithfully
        /// preserving negative X/Y coordinates used by secondary monitors left/above the primary display.
        /// </summary>
        public static List<Rectangle> NormalizeMonitorBounds(IEnumerable<Rectangle> rawBounds)
        {
            List<Rectangle> result = new List<Rectangle>();
            if (rawBounds == null)
            {
                return result;
            }

            foreach (Rectangle rect in rawBounds)
            {
                if (rect.Width <= 0 || rect.Height <= 0)
                {
                    continue;
                }

                bool duplicate = false;
                for (int i = 0; i < result.Count; i++)
                {
                    if (result[i] == rect)
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (!duplicate)
                {
                    result.Add(rect);
                }
            }

            return result;
        }

        /// <summary>
        /// Computes the bounding union rectangle covering all valid monitor rectangles,
        /// properly handling negative coordinates.
        /// </summary>
        public static Rectangle ComputeVirtualBounds(IEnumerable<Rectangle> monitorBounds)
        {
            List<Rectangle> valid = NormalizeMonitorBounds(monitorBounds);
            if (valid.Count == 0)
            {
                return Rectangle.Empty;
            }

            int minLeft = valid[0].Left;
            int minTop = valid[0].Top;
            int maxRight = valid[0].Right;
            int maxBottom = valid[0].Bottom;

            for (int i = 1; i < valid.Count; i++)
            {
                Rectangle r = valid[i];
                if (r.Left < minLeft)
                {
                    minLeft = r.Left;
                }
                if (r.Top < minTop)
                {
                    minTop = r.Top;
                }
                if (r.Right > maxRight)
                {
                    maxRight = r.Right;
                }
                if (r.Bottom > maxBottom)
                {
                    maxBottom = r.Bottom;
                }
            }

            return Rectangle.FromLTRB(minLeft, minTop, maxRight, maxBottom);
        }

        public static int GetMonitorCount()
        {
            return GetMonitorBounds().Count;
        }

        /// <summary>
        /// Covers every connected monitor with borderless topmost opaque overlays,
        /// painting one pass of random visual noise followed by solid black (0x000000),
        /// and flushing DWM after each pass.
        /// In dry-run preview mode, briefly displays the noise->black transition (~350ms)
        /// and guarantees full disposal and cursor restoration.
        /// In real shutdown mode, keeps the solid-black overlays covering all screens
        /// until shutdown completes (or ReleaseOverlays is called).
        /// </summary>
        public static int FloodAllScreens(bool briefPreviewForDryRun)
        {
            List<Rectangle> screenBounds = GetMonitorBounds();
            if (screenBounds.Count == 0)
            {
                return 0;
            }

            if (briefPreviewForDryRun)
            {
                return RunDryRunPreview(screenBounds);
            }

            return ActivatePersistentBlackout(screenBounds);
        }

        /// <summary>
        /// Sends a non-blocking WM_SYSCOMMAND SC_MONITORPOWER (2 = power off) request
        /// right before system shutdown. Only targets an active overlay HWND and never
        /// broadcasts with SendMessageTimeout when no overlay window exists.
        /// </summary>
        public static void TryPowerOffMonitors()
        {
            try
            {
                IntPtr targetHwnd = IntPtr.Zero;
                lock (OverlayLock)
                {
                    for (int i = 0; i < ActiveOverlays.Count; i++)
                    {
                        BlackoutOverlayForm overlay = ActiveOverlays[i];
                        if (overlay != null && !overlay.IsDisposed && overlay.IsHandleCreated)
                        {
                            targetHwnd = overlay.Handle;
                            break;
                        }
                    }
                }

                if (targetHwnd == IntPtr.Zero)
                {
                    return;
                }

                IntPtr result;
                SendMessageTimeout(
                    targetHwnd,
                    WM_SYSCOMMAND,
                    new IntPtr(SC_MONITORPOWER),
                    new IntPtr(MONITOR_POWER_OFF),
                    SMTO_ABORTIFHUNG,
                    100,
                    out result);
            }
            catch
            {
                // Best-effort only; never stall shutdown.
            }
        }

        /// <summary>
        /// Disposes any persistent blackout overlays and restores cursor visibility.
        /// </summary>
        public static void ReleaseOverlays()
        {
            List<BlackoutOverlayForm> toDispose = new List<BlackoutOverlayForm>();
            bool shouldRestoreCursor = false;

            lock (OverlayLock)
            {
                if (ActiveOverlays.Count > 0)
                {
                    toDispose.AddRange(ActiveOverlays);
                    ActiveOverlays.Clear();
                }
                if (_cursorHiddenByActiveOverlays)
                {
                    shouldRestoreCursor = true;
                    _cursorHiddenByActiveOverlays = false;
                }
            }

            DisposeOverlayList(toDispose);

            if (shouldRestoreCursor)
            {
                TryShowCursor();
            }
        }

        private static int RunDryRunPreview(List<Rectangle> screenBounds)
        {
            List<BlackoutOverlayForm> overlays = new List<BlackoutOverlayForm>();
            Bitmap noiseTile = null;
            bool cursorHidden = false;

            try
            {
                noiseTile = CreateNoiseTile(NoiseTileSize, NoiseTileSize);
                cursorHidden = TryHideCursor();

                // Pass 1: Random visual noise across all monitors
                CreateAndShowOverlays(screenBounds, noiseTile, overlays);
                TryDwmFlush();
                Thread.Sleep(DryRunNoiseDurationMs);

                // Pass 2: Solid black (0x000000) across all monitors
                SwitchOverlaysToSolidBlack(overlays);
                TryDwmFlush();
                Thread.Sleep(DryRunBlackDurationMs);

                return overlays.Count;
            }
            catch
            {
                return overlays.Count;
            }
            finally
            {
                DisposeOverlayList(overlays);
                if (noiseTile != null)
                {
                    try
                    {
                        noiseTile.Dispose();
                    }
                    catch
                    {
                    }
                }
                if (cursorHidden)
                {
                    TryShowCursor();
                }
            }
        }

        private static int ActivatePersistentBlackout(List<Rectangle> screenBounds)
        {
            try
            {
                ReleaseOverlays();
            }
            catch
            {
            }

            List<BlackoutOverlayForm> overlays = new List<BlackoutOverlayForm>();
            Bitmap noiseTile = null;
            bool cursorHidden = false;

            try
            {
                noiseTile = CreateNoiseTile(NoiseTileSize, NoiseTileSize);
                cursorHidden = TryHideCursor();

                // Pass 1: Immediate random visual noise across all monitors
                CreateAndShowOverlays(screenBounds, noiseTile, overlays);
                TryDwmFlush();

                // Pass 2: Immediate solid black (0x000000) across all monitors
                SwitchOverlaysToSolidBlack(overlays);
                TryDwmFlush();

                lock (OverlayLock)
                {
                    ActiveOverlays.AddRange(overlays);
                    _cursorHiddenByActiveOverlays = cursorHidden;
                }

                return overlays.Count;
            }
            catch
            {
                if (overlays.Count > 0)
                {
                    // Keep whatever blackout overlays were already shown on screen.
                    try
                    {
                        SwitchOverlaysToSolidBlack(overlays);
                    }
                    catch
                    {
                    }

                    lock (OverlayLock)
                    {
                        ActiveOverlays.AddRange(overlays);
                        _cursorHiddenByActiveOverlays = cursorHidden;
                    }
                }
                else if (cursorHidden)
                {
                    TryShowCursor();
                }

                return overlays.Count;
            }
            finally
            {
                ClearNoiseReferences(overlays);
                if (noiseTile != null)
                {
                    try
                    {
                        noiseTile.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void CreateAndShowOverlays(
            List<Rectangle> screenBounds,
            Bitmap noiseTile,
            List<BlackoutOverlayForm> overlays)
        {
            for (int i = 0; i < screenBounds.Count; i++)
            {
                Rectangle bounds = screenBounds[i];
                BlackoutOverlayForm overlay = new BlackoutOverlayForm(bounds, noiseTile);
                overlays.Add(overlay);

                overlay.CreateControl();
                overlay.Show();
                overlay.EnforceTargetBounds();
                overlay.Invalidate();
                overlay.Update();
            }

            // Re-verify all overlays after all monitors are created so cross-monitor
            // DPI notifications or z-order changes never leave a secondary monitor partially uncovered.
            for (int i = 0; i < overlays.Count; i++)
            {
                BlackoutOverlayForm overlay = overlays[i];
                if (overlay != null && !overlay.IsDisposed && !overlay.MatchesTargetWindowRect())
                {
                    overlay.EnforceTargetBounds();
                    overlay.Invalidate();
                    overlay.Update();
                }
            }
        }

        private static void SwitchOverlaysToSolidBlack(List<BlackoutOverlayForm> overlays)
        {
            for (int i = 0; i < overlays.Count; i++)
            {
                BlackoutOverlayForm overlay = overlays[i];
                if (overlay != null && !overlay.IsDisposed)
                {
                    try
                    {
                        overlay.SwitchToSolidBlack();
                    }
                    catch
                    {
                        try
                        {
                            overlay.ClearNoiseReference();
                        }
                        catch
                        {
                        }
                    }
                }
            }
        }

        private static void ClearNoiseReferences(List<BlackoutOverlayForm> overlays)
        {
            for (int i = 0; i < overlays.Count; i++)
            {
                BlackoutOverlayForm overlay = overlays[i];
                if (overlay != null)
                {
                    try
                    {
                        overlay.ClearNoiseReference();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void DisposeOverlayList(List<BlackoutOverlayForm> overlays)
        {
            for (int i = 0; i < overlays.Count; i++)
            {
                BlackoutOverlayForm overlay = overlays[i];
                if (overlay != null && !overlay.IsDisposed)
                {
                    try
                    {
                        overlay.ClearNoiseReference();
                        overlay.Hide();
                        overlay.Close();
                        overlay.Dispose();
                    }
                    catch
                    {
                        // Best-effort disposal.
                    }
                }
            }
        }

        private static Bitmap CreateNoiseTile(int width, int height)
        {
            Bitmap bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            try
            {
                bmp.SetResolution(96F, 96F);
                Rectangle rect = new Rectangle(0, 0, width, height);
                BitmapData data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    int byteCount = Math.Abs(data.Stride) * height;
                    byte[] noiseBytes = new byte[byteCount];

                    using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
                    {
                        rng.GetBytes(noiseBytes);
                    }

                    Marshal.Copy(noiseBytes, 0, data.Scan0, byteCount);
                }
                finally
                {
                    bmp.UnlockBits(data);
                }

                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }

        private static void TryDwmFlush()
        {
            try
            {
                DwmFlush();
            }
            catch
            {
                // DWM may be disabled or unavailable; ignore safely.
            }
        }

        private static bool TryHideCursor()
        {
            try
            {
                Cursor.Hide();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryShowCursor()
        {
            try
            {
                Cursor.Show();
            }
            catch
            {
            }
        }

        private sealed class BlackoutOverlayForm : Form
        {
            private readonly Rectangle _targetBounds;
            private Bitmap _noiseTile;
            private bool _enforcingBounds;

            public BlackoutOverlayForm(Rectangle bounds, Bitmap noiseTile)
            {
                _targetBounds = bounds;
                _noiseTile = noiseTile;

                AutoScaleMode = AutoScaleMode.None;
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                WindowState = FormWindowState.Normal;
                ShowInTaskbar = false;
                TopMost = true;
                BackColor = Color.Black;
                Location = bounds.Location;
                Size = bounds.Size;
                Bounds = bounds;

                SetStyle(
                    ControlStyles.Opaque |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint,
                    true);
            }

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.X = _targetBounds.X;
                    cp.Y = _targetBounds.Y;
                    cp.Width = _targetBounds.Width;
                    cp.Height = _targetBounds.Height;
                    cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                TryDisableDwmTransitions();
            }

            private void TryDisableDwmTransitions()
            {
                try
                {
                    int forceDisabled = 1;
                    DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref forceDisabled, sizeof(int));
                }
                catch
                {
                    // Best-effort only; DWM may be disabled on older systems.
                }
            }

            public bool MatchesTargetWindowRect()
            {
                if (!IsHandleCreated || IsDisposed)
                {
                    return false;
                }

                RECT actual;
                if (!GetWindowRect(Handle, out actual))
                {
                    return false;
                }

                return actual.Left == _targetBounds.Left &&
                       actual.Top == _targetBounds.Top &&
                       (actual.Right - actual.Left) == _targetBounds.Width &&
                       (actual.Bottom - actual.Top) == _targetBounds.Height;
            }

            public void EnforceTargetBounds()
            {
                if (!IsHandleCreated || IsDisposed || _enforcingBounds)
                {
                    return;
                }

                _enforcingBounds = true;
                try
                {
                    SetWindowPos(
                        Handle,
                        HWND_TOPMOST,
                        _targetBounds.X,
                        _targetBounds.Y,
                        _targetBounds.Width,
                        _targetBounds.Height,
                        SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

                    if (!MatchesTargetWindowRect())
                    {
                        SetWindowPos(
                            Handle,
                            HWND_TOPMOST,
                            _targetBounds.X,
                            _targetBounds.Y,
                            _targetBounds.Width,
                            _targetBounds.Height,
                            SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
                    }
                }
                finally
                {
                    _enforcingBounds = false;
                }
            }

            public void SwitchToSolidBlack()
            {
                _noiseTile = null;
                EnforceTargetBounds();
                Invalidate();
                Update();
            }

            public void ClearNoiseReference()
            {
                _noiseTile = null;
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                // Intentionally empty to prevent any white background flash before noise/black paints.
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.PageUnit = GraphicsUnit.Pixel;
                e.Graphics.ResetTransform();

                Rectangle client = ClientRectangle;
                int paintWidth = Math.Max(client.Width, _targetBounds.Width);
                int paintHeight = Math.Max(client.Height, _targetBounds.Height);
                Rectangle paintRect = new Rectangle(0, 0, paintWidth, paintHeight);

                Bitmap tile = _noiseTile;
                if (tile != null)
                {
                    using (TextureBrush brush = new TextureBrush(tile))
                    {
                        e.Graphics.FillRectangle(brush, paintRect);
                    }
                }
                else
                {
                    using (SolidBrush black = new SolidBrush(Color.Black))
                    {
                        e.Graphics.FillRectangle(black, paintRect);
                    }
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_SETCURSOR)
                {
                    SetCursor(IntPtr.Zero);
                    m.Result = new IntPtr(1);
                    return;
                }

                if (m.Msg == WM_DPICHANGED)
                {
                    // Ignore Windows' DPI-suggested resize/reposition and keep exact physical monitor bounds.
                    m.Result = IntPtr.Zero;
                    EnforceTargetBounds();
                    return;
                }

                if (m.Msg == WM_GETMINMAXINFO)
                {
                    base.WndProc(ref m);
                    if (m.LParam != IntPtr.Zero)
                    {
                        try
                        {
                            MINMAXINFO mmi = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
                            if (mmi.ptMaxTrackSize.X < _targetBounds.Width)
                            {
                                mmi.ptMaxTrackSize.X = _targetBounds.Width;
                            }
                            if (mmi.ptMaxTrackSize.Y < _targetBounds.Height)
                            {
                                mmi.ptMaxTrackSize.Y = _targetBounds.Height;
                            }
                            if (mmi.ptMaxSize.X < _targetBounds.Width)
                            {
                                mmi.ptMaxSize.X = _targetBounds.Width;
                            }
                            if (mmi.ptMaxSize.Y < _targetBounds.Height)
                            {
                                mmi.ptMaxSize.Y = _targetBounds.Height;
                            }
                            Marshal.StructureToPtr(mmi, m.LParam, false);
                        }
                        catch
                        {
                        }
                    }
                    return;
                }

                base.WndProc(ref m);
            }
        }
    }
}
