// GlowCursor -- Ambient violet halo overlay for Windows.
//
// Architecture:
//   Windows caps system cursor bitmaps at SM_CXCURSOR x SM_CYCURSOR (32 DIP), which
//   clips wide ambient glow into a tight rim. GlowCursor therefore renders the halo
//   in a separate click-through layered window (WS_EX_LAYERED | WS_EX_TRANSPARENT)
//   while the .cur/.ani assets keep only the crisp arrow body and light rim.
//
// Performance:
//   The radial gradient bitmap (#B088FF, calibrated to reach exact 0.000 at 2.15 core
//   widths) is rasterised and uploaded once via UpdateLayeredWindow. Subsequent frames
//   only reposition the window with SetWindowPos (no pixel re-upload), keeping CPU
//   usage negligible even at 240 Hz.
//
// For calibration history and engineering lessons learned, see docs/LESSONS_LEARNED.md.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public sealed class GlowOptions
{
    public double RadiusCore = 2.15;    // Halo outer radius in arrow dark-core widths (must match PROF_R end)
    public double CoreFrac = 0.453;     // Arrow dark-core width as a fraction of cursor bitmap size
    public double AlphaScale = 1.0;     // Global opacity multiplier for live tuning
    public int PollHz = 240;            // Follow loop target frequency
    public bool Verbose = false;        // Console output and periodic STAT diagnostics
    public bool Topmost = true;         // Keep overlay above other topmost windows
    public string LogPath;              // Optional log file path (null/empty = no file logging)
    public string PidPath;              // File receiving "<pid>\r\n<hwnd>" on startup
    public string StopPath;             // Signal file whose presence triggers clean shutdown
    public string CapturePath;          // Optional PNG dump path for visual inspection
    public double RunSeconds = 0;       // 0 = run until stopped
}

public sealed class GlowOverlay
{
    // --------------------------------------------------------- calibrated halo profile
    // Radial alpha profile in core widths from halo centre.
    // Flat 0.250 plateau out to 0.70 cw (ambient bloom behind the arrow), decaying
    // smoothly to exact 0.000 at 2.15 cw so no hard outer ring can appear.
    static readonly double[] PROF_R = {
        0.00, 0.45, 0.60, 0.70, 0.80, 0.90, 1.00, 1.10, 1.20,
        1.30, 1.40, 1.50, 1.60, 1.70, 1.80, 1.90, 2.00, 2.08,
        2.15
    };
    static readonly double[] PROF_A = {
        0.250, 0.250, 0.250, 0.250, 0.215, 0.163, 0.125, 0.100, 0.075,
        0.060, 0.048, 0.037, 0.033, 0.030, 0.025, 0.015, 0.005, 0.002,
        0.000
    };

    // Straight (non-premultiplied) violet colour: #B088FF.
    const double COL_R = 176.0, COL_G = 136.0, COL_B = 255.0;

    // Baked arrow geometry (fractions of cursorPx) used as initial/fallback anchor.
    const double ARROW_CENTRE_FRAC_X = 0.4745, ARROW_CENTRE_FRAC_Y = 0.4672;
    const double ARROW_HOT_FRAC_X    = 0.3385, ARROW_HOT_FRAC_Y    = 0.3171;

    // 4x4 Bayer matrix for ordered dithering (prevents 8-bit alpha banding).
    static readonly double[] BAYER_4X4 = {
        0,  8,  2, 10,
        12, 4, 14,  6,
        3, 11,  1,  9,
        15, 7, 13,  5
    };

    // Timing constants (milliseconds).
    const long AnchorSampleMs = 100;    // Throttle centroid sampling; averages out spinning .ani frames
    const double AnchorSmooth = 0.34;   // Exponential smoothing factor (~300 ms convergence)
    const long RaiseEveryMs   = 120;    // Re-assert topmost z-order against newly opened topmost panels
    const long HideDelayMs    = 40;     // Grace period before hiding on transient cursor-hide blips
    const long StopCheckMs    = 50;     // Poll interval for _glow.stop (avoids 240 Hz filesystem stat)
    const long DpiCheckMs     = 1000;   // Interval for cursor pixel-size / DPI change detection
    const long MaxLogBytes    = 5 * 1024 * 1024;

    const string WNDCLASS  = "GlowCursorHaloOverlay";
    const string MutexName = @"Local\GlowCursorHaloOverlay.SingleInstance";
    static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    // ------------------------------------------------------------------------- options
    public GlowOptions Opt = new GlowOptions();

    // --------------------------------------------------------------------------- state
    IntPtr hwnd = IntPtr.Zero;
    IntPtr hBitmap = IntPtr.Zero;
    IntPtr pBits = IntPtr.Zero;
    int bmpW, bmpH;
    int winX = int.MinValue, winY = int.MinValue;
    int corePx;
    int pendingCursorPx;
    int offX, offY;

    // Live per-shape anchor (position-only offset; avoids surface rebuilds on shape swap).
    IntPtr anchorCursor = IntPtr.Zero;
    double anchorOffX, anchorOffY;
    double anchorTargetX, anchorTargetY;
    long lastAnchorMs;

    bool haloHidden;
    long hiddenSinceMs = -1;
    long frames, moves, skipped, visibilityChanges;

    string logPath;
    volatile bool quit;
    Mutex instanceMutex;

    // ========================================================================= interop
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight;
        public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    // CharSet.Unicode is mandatory: RegisterClassExW / CreateWindowExW expect UTF-16.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public uint cbSize, style; public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor,
            hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd; public uint message; public IntPtr wParam, lParam;
        public uint time; public int ptX, ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO
    {
        public bool fIcon; public int xHotspot, yHotspot;
        public IntPtr hbmMask, hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CURSORINFO
    {
        public uint cbSize; public uint flags; public IntPtr hCursor; public POINT ptScreenPos;
    }

    delegate IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO ii);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT ptDst,
        ref SIZE size, IntPtr hdcSrc, ref POINT ptSrc, uint crKey,
        ref BLENDFUNCTION blend, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr h, uint mn, uint mx, uint rm);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int v);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("winmm.dll")]  static extern uint timeBeginPeriod(uint p);
    [DllImport("winmm.dll")]  static extern uint timeEndPeriod(uint p);

    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bi, uint usage,
        out IntPtr bits, IntPtr sect, uint offset);
    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int cb, out BITMAP bm);
    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines,
        byte[] bits, ref BITMAPINFOHEADER bi, uint usage);

    const int WS_POPUP           = unchecked((int)0x80000000);
    const int WS_EX_LAYERED      = 0x00080000;
    const int WS_EX_TRANSPARENT  = 0x00000020;
    const int WS_EX_TOOLWINDOW   = 0x00000080;
    const int WS_EX_NOACTIVATE   = 0x08000000;
    const int WS_EX_TOPMOST      = 0x00000008;
    const uint ULW_ALPHA         = 0x00000002;
    const byte AC_SRC_OVER       = 0x00;
    const byte AC_SRC_ALPHA      = 0x01;
    const uint SWP_NOSIZE        = 0x0001;
    const uint SWP_NOMOVE        = 0x0002;
    const uint SWP_NOACTIVATE    = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;
    const uint WM_APP_QUIT       = 0x8000 + 1;
    const uint CURSOR_SHOWING    = 0x0001;
    static readonly IntPtr HWND_TOPMOST   = new IntPtr(-1);
    static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

    // ========================================================================= helpers
    void InitLog()
    {
        logPath = string.IsNullOrEmpty(Opt.LogPath) ? null : Opt.LogPath;
        if (logPath == null) return;
        try
        {
            var fi = new FileInfo(logPath);
            if (fi.Exists && fi.Length > MaxLogBytes)
                File.WriteAllText(logPath, string.Empty, Utf8NoBom);
        }
        catch { }
    }

    void Log(string s)
    {
        if (logPath == null) return;
        try
        {
            File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n", Utf8NoBom);
        }
        catch { }
    }

    void Say(string s)
    {
        if (Opt.Verbose) { try { Console.WriteLine(s); } catch { } }
        Log(s);
    }

    static double ProfileAlpha(double rc)
    {
        if (rc <= PROF_R[0]) return PROF_A[0];
        int n = PROF_R.Length;
        if (rc >= PROF_R[n - 1]) return 0.0;
        for (int i = 1; i < n; i++)
        {
            if (rc <= PROF_R[i])
            {
                double t = (rc - PROF_R[i - 1]) / (PROF_R[i] - PROF_R[i - 1]);
                return PROF_A[i - 1] + t * (PROF_A[i] - PROF_A[i - 1]);
            }
        }
        return 0.0;
    }

    static void EnableDpiAwareness()
    {
        // -4 == DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }
        try { if (SetProcessDpiAwareness(2) == 0) return; } catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    static bool QueryCursorInfo(out CURSORINFO ci)
    {
        ci = new CURSORINFO();
        ci.cbSize = (uint)Marshal.SizeOf(typeof(CURSORINFO));
        return GetCursorInfo(ref ci);
    }

    /// <summary>
    /// Measure physical pixel width, hotspot, and alpha-weighted centroid of a cursor handle.
    /// Falls back to SM_CXCURSOR (already physical px under Per-Monitor DPI Awareness).
    /// </summary>
    int MeasureCursor(IntPtr hCursor, out int hotX, out int hotY, out double centroidX, out double centroidY)
    {
        hotX = 0; hotY = 0;
        centroidX = centroidY = double.NaN;

        if (hCursor == IntPtr.Zero)
        {
            CURSORINFO ci;
            if (QueryCursorInfo(out ci)) hCursor = ci.hCursor;
        }

        if (hCursor != IntPtr.Zero)
        {
            ICONINFO ii;
            if (GetIconInfo(hCursor, out ii))
            {
                try
                {
                    hotX = ii.xHotspot;
                    hotY = ii.yHotspot;
                    if (ii.hbmColor != IntPtr.Zero)
                    {
                        BITMAP bm;
                        if (GetObject(ii.hbmColor, Marshal.SizeOf(typeof(BITMAP)), out bm) > 0 && bm.bmWidth > 0)
                        {
                            ReadCentroid(ii.hbmColor, bm.bmWidth, bm.bmHeight, out centroidX, out centroidY);
                            return bm.bmWidth;
                        }
                    }
                }
                finally
                {
                    if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                    if (ii.hbmMask  != IntPtr.Zero) DeleteObject(ii.hbmMask);
                }
            }
        }

        return Math.Max(1, GetSystemMetrics(13 /*SM_CXCURSOR*/));
    }

    int MeasureCursorSize()
    {
        int hx, hy; double cx, cy;
        return MeasureCursor(IntPtr.Zero, out hx, out hy, out cx, out cy);
    }

    void ReadCentroid(IntPtr hbmColor, int w, int h, out double cx, out double cy)
    {
        cx = cy = double.NaN;
        if (w <= 0 || h <= 0) return;

        BITMAPINFOHEADER bi = new BITMAPINFOHEADER();
        bi.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
        bi.biWidth = w;
        bi.biHeight = -h; // top-down
        bi.biPlanes = 1;
        bi.biBitCount = 32;
        bi.biCompression = 0;

        byte[] buf = new byte[w * h * 4];
        IntPtr dc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(dc, hbmColor, 0, (uint)h, buf, ref bi, 0) == 0) return;
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }

        double sw = 0, sx = 0, sy = 0;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                double a = buf[row + x * 4 + 3];
                if (a <= 0) continue;
                sw += a;
                sx += a * x;
                sy += a * y;
            }
        }
        if (sw <= 0) return;
        cx = sx / sw;
        cy = sy / sw;
    }

    /// <summary>
    /// Smoothly track the live cursor shape's visual centroid (position-only; no surface rebuild).
    /// Throttling + exponential smoothing prevents spinning .ani frames from making the halo orbit.
    /// </summary>
    void UpdateAnchor(long el, IntPtr liveCursor)
    {
        if (el - lastAnchorMs < AnchorSampleMs) return;
        if (liveCursor == IntPtr.Zero) return;
        lastAnchorMs = el;

        if (liveCursor != anchorCursor)
        {
            int hx, hy;
            double cx, cy;
            int cursorPx = MeasureCursor(liveCursor, out hx, out hy, out cx, out cy);
            anchorCursor = liveCursor;

            if (double.IsNaN(cx))
            {
                anchorTargetX = (ARROW_CENTRE_FRAC_X - ARROW_HOT_FRAC_X) * cursorPx;
                anchorTargetY = (ARROW_CENTRE_FRAC_Y - ARROW_HOT_FRAC_Y) * cursorPx;
            }
            else
            {
                anchorTargetX = cx - hx;
                anchorTargetY = cy - hy;
            }

            if (Opt.Verbose)
                Say(string.Format("anchor: canvas {0}px hotspot ({1},{2}) centroid ({3:F1},{4:F1}) -> target ({5:F1},{6:F1})",
                    cursorPx, hx, hy, cx, cy, anchorTargetX, anchorTargetY));
        }

        anchorOffX += (anchorTargetX - anchorOffX) * AnchorSmooth;
        anchorOffY += (anchorTargetY - anchorOffY) * AnchorSmooth;
    }

    // ========================================================================= surface
    void BuildSurface()
    {
        POINT p;
        GetCursorPos(out p);

        int cursorPx = MeasureCursorSize();
        corePx = Math.Max(4, (int)Math.Round(cursorPx * Opt.CoreFrac));
        int radius = (int)Math.Ceiling(Opt.RadiusCore * corePx);
        int size = 2 * radius + 1;

        offX = (int)Math.Round((ARROW_CENTRE_FRAC_X - ARROW_HOT_FRAC_X) * cursorPx);
        offY = (int)Math.Round((ARROW_CENTRE_FRAC_Y - ARROW_HOT_FRAC_Y) * cursorPx);
        anchorOffX = anchorTargetX = offX;
        anchorOffY = anchorTargetY = offY;
        anchorCursor = IntPtr.Zero;

        if (hBitmap != IntPtr.Zero)
        {
            DeleteObject(hBitmap);
            hBitmap = IntPtr.Zero;
            pBits = IntPtr.Zero;
        }

        BITMAPINFOHEADER bi = new BITMAPINFOHEADER();
        bi.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
        bi.biWidth = size;
        bi.biHeight = -size;
        bi.biPlanes = 1;
        bi.biBitCount = 32;
        bi.biCompression = 0;
        bi.biSizeImage = (uint)(size * size * 4);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        hBitmap = CreateDIBSection(screenDc, ref bi, 0, out pBits, IntPtr.Zero, 0);
        ReleaseDC(IntPtr.Zero, screenDc);
        if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero)
            throw new Exception("CreateDIBSection failed err=" + Marshal.GetLastWin32Error());

        // Rasterise premultiplied BGRA radial gradient with 4x4 ordered dithering.
        double ccx = radius, ccy = radius;
        byte[] buf = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            int bayerRow = (y & 3) << 2;
            double dy = y - ccy;
            for (int x = 0; x < size; x++)
            {
                double dx = x - ccx;
                double rc = Math.Sqrt(dx * dx + dy * dy) / corePx;
                double a = ProfileAlpha(rc) * Opt.AlphaScale;
                if (a <= 0.0) continue;
                if (a > 1.0) a = 1.0;

                double d = (BAYER_4X4[bayerRow | (x & 3)] + 0.5) / 16.0 - 0.5;
                a += d / 255.0;
                if (a <= 0.0) continue;
                if (a > 1.0) a = 1.0;

                int i = (y * size + x) * 4;
                buf[i + 0] = (byte)Math.Round(COL_B * a);
                buf[i + 1] = (byte)Math.Round(COL_G * a);
                buf[i + 2] = (byte)Math.Round(COL_R * a);
                buf[i + 3] = (byte)Math.Round(a * 255.0);
            }
        }
        Marshal.Copy(buf, 0, pBits, buf.Length);

        if (!string.IsNullOrEmpty(Opt.CapturePath))
            try { SavePng(buf, size, Opt.CapturePath); } catch { }

        // Reuse existing layered window in place (UpdateLayeredWindow resizes without flicker).
        int ex = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                 | (Opt.Topmost ? WS_EX_TOPMOST : 0);
        if (hwnd == IntPtr.Zero)
        {
            hwnd = CreateWindowEx(ex, WNDCLASS, "GlowCursorHalo", WS_POPUP,
                p.x - radius + offX, p.y - radius + offY, size, size,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                throw new Exception("CreateWindowEx failed err=" + Marshal.GetLastWin32Error());
        }

        IntPtr memDc = CreateCompatibleDC(IntPtr.Zero);
        IntPtr old = SelectObject(memDc, hBitmap);
        try
        {
            POINT dst = new POINT { x = p.x - radius + offX, y = p.y - radius + offY };
            SIZE sz = new SIZE { cx = size, cy = size };
            POINT src = new POINT { x = 0, y = 0 };
            BLENDFUNCTION bf = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };
            if (!UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref sz, memDc, ref src, 0, ref bf, ULW_ALPHA))
                throw new Exception("UpdateLayeredWindow failed err=" + Marshal.GetLastWin32Error());

            bmpW = size;
            bmpH = size;
            winX = dst.x;
            winY = dst.y;
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteDC(memDc);
        }

        ShowWindow(hwnd, 4 /*SW_SHOWNOACTIVATE*/);
        Say(string.Format("surface {0}x{0} cursorPx={1} corePx={2} radius={3} off=({4},{5})",
            size, cursorPx, corePx, radius, offX, offY));
    }

    static void SavePng(byte[] bgra, int size, string path)
    {
        using (Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        {
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, size, size),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            byte[] straight = new byte[bgra.Length];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                byte a = bgra[i + 3];
                straight[i + 3] = a;
                if (a > 0)
                {
                    straight[i + 0] = (byte)Math.Min(255, bgra[i + 0] * 255 / a);
                    straight[i + 1] = (byte)Math.Min(255, bgra[i + 1] * 255 / a);
                    straight[i + 2] = (byte)Math.Min(255, bgra[i + 2] * 255 / a);
                }
            }
            Marshal.Copy(straight, 0, bd.Scan0, straight.Length);
            bmp.UnlockBits(bd);

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            bmp.Save(path, ImageFormat.Png);
        }
    }

    // ===================================================================== window proc
    static WndProc procRef; // prevent GC collection of native callback

    IntPtr OnWndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        if (m == WM_APP_QUIT) { quit = true; return IntPtr.Zero; }
        return DefWindowProc(h, m, w, l);
    }

    void RegisterWindowClass()
    {
        procRef = new WndProc(OnWndProc);
        WNDCLASSEX wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX)),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(procRef),
            lpszClassName = WNDCLASS
        };
        if (RegisterClassEx(ref wc) == 0)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 1410 /*ERROR_CLASS_ALREADY_EXISTS*/)
                throw new Exception("RegisterClassEx failed err=" + err);
        }
    }

    void CleanupResources()
    {
        if (hwnd != IntPtr.Zero) { DestroyWindow(hwnd); hwnd = IntPtr.Zero; }
        if (hBitmap != IntPtr.Zero) { DeleteObject(hBitmap); hBitmap = IntPtr.Zero; pBits = IntPtr.Zero; }
    }

    // ======================================================================= main loop
    public int Run()
    {
        EnableDpiAwareness();
        InitLog();

        bool ownedMutex;
        try { instanceMutex = new Mutex(true, MutexName, out ownedMutex); }
        catch (UnauthorizedAccessException) { ownedMutex = false; }

        if (!ownedMutex)
        {
            if (instanceMutex != null) { try { instanceMutex.Dispose(); } catch { } instanceMutex = null; }
            Say("another overlay already owns " + MutexName + "; exiting instead of stacking a second halo");
            return 4;
        }

        try
        {
            timeBeginPeriod(1);
            if (!string.IsNullOrEmpty(Opt.StopPath) && File.Exists(Opt.StopPath)) File.Delete(Opt.StopPath);

            RegisterWindowClass();
            BuildSurface();

            if (!string.IsNullOrEmpty(Opt.PidPath))
            {
                string dir = Path.GetDirectoryName(Opt.PidPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(Opt.PidPath, Process.GetCurrentProcess().Id + "\r\n" + hwnd.ToInt64() + "\r\n");
            }

            var sw = Stopwatch.StartNew();
            int sleepMs = Math.Max(0, 1000 / Math.Max(1, Opt.PollHz) - 1);
            long t0 = sw.ElapsedMilliseconds;
            long nextStopCheck = StopCheckMs;
            long nextDpiCheck  = DpiCheckMs;
            long nextRaiseMs   = RaiseEveryMs;
            long statFrames = 0, lastStatMs = 0, raises = 0;

            while (!quit)
            {
                MSG msg;
                while (PeekMessage(out msg, IntPtr.Zero, 0, 0, 1 /*PM_REMOVE*/))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
                if (quit) break;

                long el = sw.ElapsedMilliseconds;
                if (el >= nextStopCheck)
                {
                    nextStopCheck = el + StopCheckMs;
                    if (!string.IsNullOrEmpty(Opt.StopPath) && File.Exists(Opt.StopPath))
                    {
                        Say("stop file seen");
                        break;
                    }
                }
                if (Opt.RunSeconds > 0 && el - t0 > Opt.RunSeconds * 1000)
                {
                    Say("run time up");
                    break;
                }

                CURSORINFO ci;
                bool gotCi = QueryCursorInfo(out ci);
                POINT p;
                if (!GetCursorPos(out p)) { Thread.Sleep(sleepMs); continue; }
                frames++;

                bool showing = gotCi && (ci.flags & CURSOR_SHOWING) != 0 && ci.hCursor != IntPtr.Zero;
                if (!showing)
                {
                    if (!haloHidden)
                    {
                        if (hiddenSinceMs < 0) hiddenSinceMs = el;
                        else if (el - hiddenSinceMs >= HideDelayMs)
                        {
                            if (IsWindowVisible(hwnd)) ShowWindow(hwnd, 0 /*SW_HIDE*/);
                            haloHidden = true;
                            visibilityChanges++;
                            if (Opt.Verbose) Say(string.Format("cursor hidden at ({0},{1}) -> halo off", p.x, p.y));
                        }
                    }
                    if (haloHidden) { skipped++; Thread.Sleep(sleepMs); continue; }
                }
                else
                {
                    hiddenSinceMs = -1;
                    if (haloHidden)
                    {
                        ShowWindow(hwnd, 4 /*SW_SHOWNOACTIVATE*/);
                        haloHidden = false;
                        visibilityChanges++;
                        winX = int.MinValue;
                        winY = int.MinValue;
                        if (Opt.Verbose) Say(string.Format("cursor visible at ({0},{1}) -> halo on", p.x, p.y));
                    }
                }

                // Debounced DPI / cursor pixel-size change check (requires 2 consecutive readings).
                if (el >= nextDpiCheck)
                {
                    nextDpiCheck = el + DpiCheckMs;
                    int want = MeasureCursorSize();
                    int have = (int)Math.Round(corePx / Opt.CoreFrac);
                    if (Math.Abs(want - have) > 1)
                    {
                        if (want == pendingCursorPx)
                        {
                            Say(string.Format("cursor pixel size changed {0} -> {1} (stable) -> rebuild", have, want));
                            pendingCursorPx = 0;
                            BuildSurface();
                        }
                        else
                        {
                            pendingCursorPx = want;
                        }
                    }
                    else
                    {
                        pendingCursorPx = 0;
                    }
                }

                if (gotCi) UpdateAnchor(el, ci.hCursor);

                int tx = p.x - bmpW / 2 + (int)Math.Round(anchorOffX);
                int ty = p.y - bmpH / 2 + (int)Math.Round(anchorOffY);
                if (tx != winX || ty != winY)
                {
                    SetWindowPos(hwnd, Opt.Topmost ? HWND_TOPMOST : HWND_NOTOPMOST,
                        tx, ty, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                    winX = tx;
                    winY = ty;
                    moves++;
                    if (Opt.Topmost) nextRaiseMs = el + RaiseEveryMs;
                }
                else
                {
                    skipped++;
                }

                if (Opt.Topmost && el >= nextRaiseMs)
                {
                    nextRaiseMs = el + RaiseEveryMs;
                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                    raises++;
                }

                if (Opt.Verbose && logPath != null && el - lastStatMs >= 500)
                {
                    long df = frames - statFrames;
                    double fps = df * 1000.0 / Math.Max(1, el - lastStatMs);
                    Log(string.Format(
                        "STAT fps={0:F0} cursor=({1},{2}) win=({3},{4}) moves={5} idle={6} total={7} raises={8} vis={9}",
                        fps, p.x, p.y, winX, winY, moves, skipped, frames, raises, visibilityChanges));
                    statFrames = frames;
                    lastStatMs = el;
                }

                if (sleepMs > 0) Thread.Sleep(sleepMs);
            }

            Say(string.Format("shutdown frames={0} moves={1} idle={2} raises={3} vis={4}",
                frames, moves, skipped, raises, visibilityChanges));
            return 0;
        }
        catch (Exception ex)
        {
            Say("FATAL " + ex.Message);
            if (Opt.Verbose) { try { Console.Error.WriteLine(ex); } catch { } }
            return 3;
        }
        finally
        {
            CleanupResources();
            if (!string.IsNullOrEmpty(Opt.PidPath)) { try { File.Delete(Opt.PidPath); } catch { } }
            timeEndPeriod(1);
            if (instanceMutex != null)
            {
                try { instanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
                try { instanceMutex.Dispose(); } catch { }
                instanceMutex = null;
            }
        }
    }

    // ======================================================================= self test
    public int SelfTest()
    {
        EnableDpiAwareness();
        InitLog();
        int fails = 0;
        Action<bool, string> chk = (ok, what) =>
        {
            Console.WriteLine("  {0,-34} {1}", what, ok ? "PASS" : "FAIL");
            if (!ok) fails++;
        };

        try
        {
            RegisterWindowClass();
            BuildSurface();

            int ex = GetWindowLong(hwnd, -20 /*GWL_EXSTYLE*/);
            chk((ex & WS_EX_LAYERED) != 0, "exstyle-layered");
            chk((ex & WS_EX_TRANSPARENT) != 0, "exstyle-clickthrough");
            chk((ex & WS_EX_TOOLWINDOW) != 0, "exstyle-toolwindow");
            chk((ex & WS_EX_NOACTIVATE) != 0, "exstyle-noactivate");
            chk((ex & WS_EX_TOPMOST) != 0, "exstyle-topmost");
            chk(IsWindowVisible(hwnd), "window-visible");

            IntPtr fg0 = GetForegroundWindow();
            Thread.Sleep(120);
            IntPtr fg1 = GetForegroundWindow();
            chk(fg0 == fg1, "focus-untouched");

            POINT p;
            GetCursorPos(out p);
            int hits = 0;
            int[][] probes = {
                new[] { 0, 0 }, new[] { 60, 0 }, new[] { 0, 60 },
                new[] { 60, 60 }, new[] { 90, 0 }
            };
            foreach (int[] o in probes)
            {
                POINT q = new POINT { x = p.x - bmpW / 2 + offX + o[0], y = p.y - bmpH / 2 + offY + o[1] };
                if (WindowFromPoint(q) == hwnd) hits++;
            }
            chk(hits == 0, "click-through (" + hits + "/5 hit us)");

            double aC = SampleAlpha(bmpW / 2, bmpH / 2);
            double a1 = SampleAlpha(bmpW / 2 + corePx, bmpH / 2);
            double aEdge = SampleAlpha(1, bmpH / 2);
            Console.WriteLine("  centre alpha {0:F3}  1-core-width alpha {1:F3}  rim alpha {2:F3}", aC, a1, aEdge);
            chk(aC > 0.22 && aC < 0.28, "centre alpha in 0.22..0.28");
            chk(a1 > 0.10 && a1 < 0.15, "1-core alpha in 0.10..0.15");
            chk(aEdge < 0.02, "outer rim fully transparent");

            bool mono = true;
            double prev = 1.0;
            for (int r = 0; r < bmpW / 2; r++)
            {
                double a = SampleAlpha(bmpW / 2 + r, bmpH / 2);
                if (a > prev + 0.004) { mono = false; break; }
                prev = a;
            }
            chk(mono, "alpha decays monotonically (no ring)");

            double peak = 0.0;
            for (int r = 0; r < bmpW / 2; r++)
                peak = Math.Max(peak, SampleAlpha(bmpW / 2 + r, bmpH / 2));
            int r15 = 0;
            for (int r = bmpW / 2 - 1; r >= 0; r--)
            {
                if (SampleAlpha(bmpW / 2 + r, bmpH / 2) >= 0.15 * peak) { r15 = r; break; }
            }
            double ratio = corePx > 0 ? (2.0 * r15) / corePx : 0.0;
            Console.WriteLine("  halo diameter at 15% peak = {0:F1}px = {1:F2}x core width ({2}px)",
                2.0 * r15, ratio, corePx);
            chk(ratio >= 2.6 && ratio <= 3.4, "halo diameter in 2.6..3.4x core");

            CURSORINFO visCheck;
            bool gotInfo = QueryCursorInfo(out visCheck);
            chk(gotInfo, "cursor-visibility query works");
            bool showingNow = gotInfo && (visCheck.flags & CURSOR_SHOWING) != 0 && visCheck.hCursor != IntPtr.Zero;
            Console.WriteLine("  pointer showing right now: {0}  (halo follows this)", showingNow);

            Console.WriteLine();
            Console.WriteLine(fails == 0 ? "VERDICT: PASS" : "VERDICT: FAIL (" + fails + ")");
            return fails == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL " + ex.Message);
            return 3;
        }
        finally
        {
            CleanupResources();
        }
    }

    double SampleAlpha(int x, int y)
    {
        if (pBits == IntPtr.Zero || x < 0 || y < 0 || x >= bmpW || y >= bmpH) return 0;
        return Marshal.ReadByte(pBits, (y * bmpW + x) * 4 + 3) / 255.0;
    }
}
