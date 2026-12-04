// GlowCursor -- ambient violet halo overlay.
//
// WHY THIS EXISTS
// ---------------
// Windows caps the system cursor bitmap at SM_CXCURSOR x SM_CYCURSOR, which is 32 DIP.
// On the 200% screen that is 64 physical px. Our arrow's dark core is 24 px of that
// canvas, so only (64 - 24) / 2 = 20 physical px of margin is left on any side.
// The reference recording's halo needs 91 px of margin (it dies at r = 3.80 core
// widths). 20/91 = 22%: the glow gets clipped to its own brightest inner fifth, and
// what survives on screen is exactly the "thin violet ring hugging the arrow" that
// the .cur could only ever produce. No .cur table, however tuned, can fix that -- the
// canvas is the ceiling. So the halo is drawn by a separate click-through layer and
// the .cur keeps only the arrow body and its light rim.
//
// WHY A SMALL WINDOW INSTEAD OF A FULL-SCREEN SURFACE
// ---------------------------------------------------
// The halo bitmap never changes -- it is one fixed radial gradient. So it is built
// once, pushed once with UpdateLayeredWindow, and afterwards the window is merely
// MOVED with SetWindowPos. Moving a layered window does not re-upload its pixels, so
// the per-frame cost is one GetCursorPos + one SetWindowPos (tens of microseconds),
// not the ~0.9 ms a dirty-rect full-screen push costs. That is what keeps this at a
// few thousandths of a core even at 240 Hz.
//
// The gradient itself is the measured profile from the reference video, not a guess:
// see analysis2/fit_layer.py, which solved obs = bg*(1-a) + C*a as a bilinear fit --
// one constant layer colour, one alpha per annulus, backdrop measured per annulus
// from the clean plate. It reproduces the reference's per-channel deltas to an rms of
// 0.8/255. Colour rgb(176,136,255) = #B088FF, alpha 0.394 at the arrow edge decaying
// smoothly to 0 at 3.92 core widths, with no plateau and no edge.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public sealed class GlowOptions
{
    // halo radius, in units of the arrow's dark-core width.
    //
    // 2.15 is where the fitted profile reaches exactly zero, so the surface ends where
    // there is nothing left to draw. Cutting it at 2.08 instead would leave a ring at
    // alpha 0.002 -- faint, but a hard circle is the one artefact the task forbids.
    //
    // 3.92 -> 2.45 -> 2.15 across three rounds of "it's too big". See PROF_R.
    public double RadiusCore = 2.15;    // arrow dark core as a fraction of the cursor bitmap (GLYPH_FRAC in render-assets.py)
    public double CoreFrac = 0.453;
    // multiplier on the whole alpha profile, for live tuning
    public double AlphaScale = 1.0;
    public int PollHz = 240;
    public bool Verbose = false;
    public bool Topmost = true;
    public string LogPath;
    public string PidPath;
    public string StopPath;
    public string CapturePath;      // dump the generated halo PNG here, for inspection
    public double RunSeconds = 0;   // 0 = run until stopped
    public bool SelfTest = false;
}

public sealed class GlowOverlay
{
    // ---------------------------------------------------------------- profile
    // r is in core widths measured from the halo centre; alpha is the layer opacity
    // there.
    //
    // The SHAPE comes from analysis2/layer_fit.json, which measured the reference
    // recording directly: the desktop is static and only the pointer moves, so frame
    // minus the median of far-away frames isolates the pointer's own contribution,
    // and a bilinear alternating-least-squares fit separates the constant layer colour
    // from the per-annulus alpha. The quantity carried across is the per-channel
    // delta, because it does NOT depend on the wallpaper behind the pointer.
    //
    // The SCALE was then cut for the user's follow-up: "他那个紫色没有那么大你整那个
    // 太大了" (the violet is not that big, yours is too big). The phone photo has both
    // pointers in one frame, so their RATIO is trustworthy even though the absolute
    // scale is not -- same lens, same exposure, same screen:
    //
    //   violet > +1.0 (the sensitive far-tail threshold, 2.75x vs 4.55x diameter)
    //        radius  -> 0.625x
    //   peak violet excess (+13.0 vs +18.0)
    //        alpha   -> 0.762x
    //
    // Applied to the fitted table, that was 3.92 -> 2.45 core widths and the 0.394
    // plateau -> 0.300. Nothing else changed, so the bloom kept the measured profile
    // (flat near the arrow, long soft tail, zero at the rim) rather than becoming a
    // rim or a disc. (A third round later re-derived the SHAPE from a side-by-side
    // clip -- see below -- taking it to 2.15 / 0.250 and the surface to 105 px.)
    //
    // Three shape facts the table encodes, all measured rather than guessed:
    //   * the halo does NOT fade near the arrow. It is flat out to 0.70 core widths --
    //     that near-field plateau is a measurement, not a bug, and it is what makes the
    //     bloom read as ambient light behind the pointer instead of a rim.
    //   * it reaches zero at 2.15 core widths: 2.00x diameter at the 50% contour,
    //     2.99x at 15%, 3.85x at full extent.
    //   * it MUST end at exactly 0.000. Ending at even 0.002 leaves a visible hard
    //     circle, which is the one thing the task forbids outright.
    //
    // ---- third calibration (2026-11-06 side-by-side clip) -------------------
    // The user sent a clip with the WANTED cursor on the left and OURS on the
    // right, both in one recording -- so no white balance to argue about. Measured
    // in core widths from the arrow's visual centre, normalised to each one's peak:
    //
    //   r_cw : 0.70 0.80 0.90 1.00 1.10 1.20 1.30 1.40 1.50 1.60 1.70 1.80 1.90 2.00
    //   want : 1.00 0.86 0.65 0.50 0.40 0.30 0.24 0.19 0.15 0.13 0.12 0.10 0.06 0.02
    //   ours : 1.00 0.98 0.93 0.86 0.78 0.70 0.63 0.53 0.46 0.38 0.30 0.24 0.19 0.16
    //
    // Two errors, and the SHAPE was the bigger one: the target hits 50% at 1.00 cw
    // and is gone by 2.05; ours hit 50% at 1.40 and dragged to 2.45. Ours was a long
    // shallow wash where the target is a tight bloom. The level was also ~17% hot
    // (peak B-R +18.8 vs +15.5). Both are fixed below: plateau 0.300 -> 0.250, and
    // the decay now follows the measured target instead of the older fit.
    //
    // The layer COLOUR did not change. `analysis4/solve_layer.py` recovers the
    // implied layer luminance from dLum/(B-R), which is alpha-independent: the
    // target's rings imply 167..187, ours imply 187..195, and the exact value for
    // rgb(176,136,255) is 161.5. Same colour family; the discrepancy is video
    // limited-range decoding, not a real difference.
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
    // Solved layer colour, straight (not premultiplied): #B088FF. This is a
    // bilinear fit (analysis2/fit_layer.py) against the reference recording --
    // one constant colour, one alpha per annulus, backdrop measured per annulus
    // from the clean plate -- and it reproduces the reference's per-channel deltas
    // to an rms of 0.8/255. Earlier guesses were wrong in G: rgb(152,140,220) had
    // G too high and B too low (grey-blue), and rgb(192,138,252) still had G too
    // high by ~10, which is why the bloom read pink-lavender instead of violet.
    const double COL_R = 176.0, COL_G = 136.0, COL_B = 255.0;

    // ------------------------------------------------------- arrow anchor (baked)
    // Where the halo sits relative to the cursor hotspot, as fractions of cursorPx.
    //
    // Both numbers are properties of the ASSET, not of whatever the pointer happens
    // to be hovering over, so they are constants. Reading the live cursor's hotspot
    // instead made the halo jump (see BuildSurface) and using cursorPx/2 as the
    // centre made it sit off-centre by a fixed amount, because the arrow's mass is
    // not centred in its canvas.
    //
    // ARROW_CENTRE_FRAC: alpha centroid of arrow.cur, measured by
    //   analysis3/glyph_anchor.py over all six entries.
    //   Pixel-index centroid at 64 px is (29.86, 29.40); adding 0.5 turns a pixel
    //   index into a continuous coordinate (pixel i spans [i, i+1)), giving
    //   (30.36, 29.90) / 64 = (0.4744, 0.4672). The same convention applied to the
    //   256 px entry gives (0.4746, 0.4672) -- the two agree to 2e-4, which is the
    //   check that the convention is right. The bbox centre, by contrast, is exactly
    //   canvas/2, so an earlier version that anchored there was 2.1/2.6 px off at
    //   64 px for every frame.
    //
    // ARROW_HOT_FRAC: render/manifest.json hotspot (0.3385, 0.3171), which rounds to
    //   the (22, 20) the live cursor reports at 64 px.
    const double ARROW_CENTRE_FRAC_X = 0.4745, ARROW_CENTRE_FRAC_Y = 0.4672;
    const double ARROW_HOT_FRAC_X = 0.3385, ARROW_HOT_FRAC_Y = 0.3171;

    // ---------------------------------------------------------------- options
    public GlowOptions Opt = new GlowOptions();

    // ---------------------------------------------------------------- state
    IntPtr hwnd = IntPtr.Zero;
    IntPtr hBitmap = IntPtr.Zero;
    IntPtr pBits = IntPtr.Zero;
    int bmpW, bmpH;
    int winX = int.MinValue, winY = int.MinValue;
    int corePx;
    // Pending cursor pixel size awaiting a second confirming measurement. See the
    // debounce comment in the poll loop: a single reading can be an .ani frame or a
    // cursor from another DPI monitor, and rebuilding on it makes the halo stutter.
    int pendingCursorPx = 0;
    int offX, offY;              // halo centre minus cursor hotspot, physical px
    int lastHotX = int.MinValue, lastHotY = int.MinValue;
    // Live anchor, re-derived whenever Windows swaps the cursor shape. Kept separate
    // from offX/offY, which stay the BAKED arrow anchor used for the surface itself.
    IntPtr anchorCursor = IntPtr.Zero;
    double anchorOffX, anchorOffY;            // current (smoothed) offset
    double anchorTargetX, anchorTargetY;      // where the current shape wants it
    long lastAnchorMs = 0;   // NOT long.MinValue: `el - long.MinValue` overflows and the
                             // comparison then always reports "too soon", silently
                             // disabling the whole anchor update. 0 is safe because the
                             // stopwatch starts near zero and the first sample is wanted
                             // immediately.
    // How often the anchor may be re-sampled, and how fast it converges. 100 ms keeps a
    // spinning .ani from being sampled on every one of its 12 frames (which would make
    // the halo orbit); 0.34 converges in ~3 samples = ~300 ms for a real shape change,
    // while a static shape settles on its exact centroid immediately.
    const long AnchorSampleMs = 100;
    const double AnchorSmooth = 0.34;
    int dpiScale = 2;
    long frames, moves, skipped;
    string logPath;
    volatile bool quit;

    const string WNDCLASS = "GlowCursorHaloOverlay";

    // ================================================================ interop
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int left, top, right, bottom; }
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
    // CharSet MUST be Unicode here. Without it the two string fields marshal as ANSI
    // while RegisterClassExW/CreateWindowExW read them as UTF-16, so the class gets
    // registered under a mangled name and CreateWindowEx fails with 1407
    // (ERROR_CANNOT_FIND_WND_CLASS) even though registration reported success.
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
    struct ULWINFO
    {
        public uint cbSize; public IntPtr hdcDst, pptDst, psize, hdcSrc, pptSrc;
        public uint crKey; public IntPtr pblend; public uint dwFlags; public IntPtr prcDirty;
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
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO ii);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindWindow(string cls, string name);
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
    static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr h,
        uint mn, uint mx, uint rm);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int v);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hm, int type,
        out uint dx, out uint dy);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint p);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint p);

    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bi, uint usage,
        out IntPtr bits, IntPtr sect, uint offset);
    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int cb, out BITMAP bm);
    // Read the live cursor bitmap back so the halo can be anchored on the shape that is
    // actually on screen, not just on the arrow. See MeasureAnchor.
    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines,
        byte[] bits, ref BITMAPINFOHEADER bi, uint usage);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);

    const int WS_POPUP = unchecked((int)0x80000000);
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_TOPMOST = 0x00000008;
    const uint ULW_ALPHA = 0x00000002;
    const byte AC_SRC_OVER = 0x00;
    const byte AC_SRC_ALPHA = 0x01;
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
    const uint WM_APP_QUIT = 0x8000 + 1;

    // Re-assert topmost on this cadence. Two topmost windows stack in creation
    // order, so anything created after us (a full-screen app, a screenshot
    // tool's panel, another overlay) covers the halo completely. Left alone that
    // reads as "the glow randomly vanished". Re-raising costs one SetWindowPos
    // and is a no-op when we are already on top.
    //
    // Was 700 ms. That is the second reported defect: the user said the halo
    // "直接就消失了一会儿" (disappeared for a moment) when the voice-input panel
    // appeared. A new topmost window takes z-order ahead of us, and until the next
    // raise the halo is completely hidden -- up to 700 ms of nothing, which is
    // exactly what that looks like. 120 ms is short enough that the halo is back
    // before the eye registers the gap, and at 240 Hz it is one SetWindowPos every
    // ~29 frames, so the cost stays negligible.
    const long RaiseEveryMs = 120;

    // CURSORINFO.flags has exactly one documented bit. When Windows hides the
    // pointer -- a video player or any window that answers WM_SETCURSOR with
    // SetCursor(NULL), a fullscreen app, or the touch/pen input path -- flags goes
    // to 0 and hCursor goes NULL, while GetCursorPos KEEPS RETURNING THE LAST
    // POSITION. The follow loop only ever read the position, so it could not tell
    // "pointer here" from "pointer gone" and the halo stayed lit on screen with no
    // arrow under it. That is the defect the user photographed.
    //
    // Measured with analysis6/probe_hidden_cursor.cs: over a window whose class
    // cursor is NULL, GetCursorInfo reports flags=0x0000 hCursor=0x00000000 at the
    // same time GetCursorPos still reports the old coordinates. Reproduced end to
    // end by analysis6/test_hide_follow.py, which measured violet excess +11.75
    // with the pointer showing and +11.78 with it hidden -- i.e. no change at all.
    //
    // Hiding the window rather than fading it out: the halo is light BEHIND the
    // arrow, so with no arrow there is nothing for it to be behind. A fade would
    // read as the glow lingering after the pointer left, which is the same
    // complaint in slower motion.
    const uint CURSOR_SHOWING = 0x0001;

    // Wait this long before hiding, so a one-frame visibility blip while moving
    // between windows cannot make the halo flicker. Showing is immediate -- there
    // is no reason to make the user wait for light.
    const long HideDelayMs = 40;

    bool haloHidden;
    long hiddenSinceMs = -1;   // -1 = not currently in the hide grace window
    long visibilityChanges;

    // Kernel-enforced single instance. See the comment at the top of Run() for why a
    // pid file is not good enough. "Global\" would need admin rights; per-session is
    // exactly the scope we want, since a halo belongs to one interactive desktop.
    const string MutexName = @"Local\GlowCursorHaloOverlay.SingleInstance";
    System.Threading.Mutex instanceMutex;

    // ================================================================ helpers
    void Log(string s)
    {
        if (logPath == null) return;
        try
        {
            File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n",
                new UTF8Encoding(false));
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

    int DpiScaleAt(POINT p)
    {
        try
        {
            IntPtr mon = MonitorFromPoint(p, 2 /*NEAREST*/);
            uint dx, dy;
            if (GetDpiForMonitor(mon, 0 /*EFFECTIVE*/, out dx, out dy) == 0 && dx > 0)
                return (int)Math.Round(dx / 96.0);
        }
        catch { }
        IntPtr dc = GetDC(IntPtr.Zero);
        int dpi = 96;
        try { dpi = GetDeviceCapsSafe(dc, 88); } catch { }
        ReleaseDC(IntPtr.Zero, dc);
        return dpi > 0 ? Math.Max(1, (int)Math.Round(dpi / 96.0)) : 1;
    }
    [DllImport("gdi32.dll", EntryPoint = "GetDeviceCaps")]
    static extern int GetDeviceCapsSafe(IntPtr hdc, int idx);

    /// <summary>
    /// Physical size of the bitmap Windows is drawing for the cursor, and its hotspot.
    ///
    /// Only the SIZE is used now (to detect a DPI change). The hotspot is read but not
    /// used for geometry: the halo's anchor is the baked ARROW_*_FRAC constants, because
    /// the live hotspot changes with the cursor SHAPE, not just its size, and that was
    /// the root cause of the "halo separates from the arrow" defect -- see BuildSurface.
    /// </summary>
    int MeasureCursor(out int hotX, out int hotY)
    {
        hotX = 0; hotY = 0;
        double cx, cy;
        return MeasureCursor(out hotX, out hotY, out cx, out cy);
    }

    /// <summary>
    /// Read the live cursor: its pixel width, its hotspot, and the alpha centroid of the
    /// shape actually on screen.
    ///
    /// The centroid is what the halo should be centred on. Baking the ARROW's centroid
    /// fixed the teleport (the hotspot no longer matters) but left a static error for
    /// every other shape: the arrow's mass sits at (0.4745, 0.4672) of the canvas, while
    /// an I-beam's sits at roughly (0.5, 0.5) and a hand's lower still. On the live
    /// desktop that showed up as the bloom hanging low and right of an I-beam -- the
    /// same "separated" complaint, just slower.
    ///
    /// Reading it live is safe HERE (unlike the hotspot) because the centroid is a
    /// property of the shape, and a shape change is exactly what we want to follow. It
    /// only feeds the window POSITION, never the surface geometry, so following it costs
    /// no rebuild -- see the follow loop.
    /// </summary>
    int MeasureCursor(out int hotX, out int hotY, out double centroidX, out double centroidY)
    {
        hotX = 0; hotY = 0;
        centroidX = centroidY = double.NaN;   // NaN = not measurable, caller falls back
        CURSORINFO ci = new CURSORINFO();
        ci.cbSize = (uint)Marshal.SizeOf(typeof(CURSORINFO));
        if (GetCursorInfo(ref ci) && ci.hCursor != IntPtr.Zero)
        {
            ICONINFO ii;
            if (GetIconInfo(ci.hCursor, out ii))
            {
                try
                {
                    hotX = ii.xHotspot; hotY = ii.yHotspot;
                    if (ii.hbmColor != IntPtr.Zero)
                    {
                        BITMAP bm;
                        if (GetObject(ii.hbmColor, Marshal.SizeOf(typeof(BITMAP)), out bm) > 0
                            && bm.bmWidth > 0)
                        {
                            ReadCentroid(ii.hbmColor, bm.bmWidth, bm.bmHeight,
                                         out centroidX, out centroidY);
                            return bm.bmWidth;
                        }
                    }
                }
                finally
                {
                    if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                    if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                }
            }
        }
        // Fallback: SM_CXCURSOR.
        //
        // Do NOT multiply by dpiScale. This process is per-monitor DPI aware (see
        // EnableDpiAwareness), and for a DPI-aware process SM_CXCURSOR already
        // reports PHYSICAL pixels -- measured on this 200% display as 64, which is
        // exactly the slot Windows draws into. The old code multiplied that by 2
        // and returned 128, so any measurement failure produced a surface built for
        // a cursor twice the real size (251x251 instead of 127x127, core 58 instead
        // of 29). It stayed hidden because the fallback only ran when GetCursorInfo
        // could not read a bitmap -- which is exactly what happens while the pointer
        // is hidden, i.e. the common case at startup.
        return Math.Max(1, GetSystemMetrics(13));
    }

    /// <summary>
    /// True when Windows is actually drawing the pointer.
    ///
    /// CURSOR_SHOWING (0x0001) goes to 0 and hCursor goes NULL while the pointer is
    /// hidden, at the same time GetCursorPos keeps returning the last position -- so
    /// this is the only reliable way to tell "pointer here" from "pointer gone".
    /// </summary>
    bool CursorShowing()
    {
        CURSORINFO ci = new CURSORINFO();
        ci.cbSize = (uint)Marshal.SizeOf(typeof(CURSORINFO));
        if (!GetCursorInfo(ref ci)) return false;
        return (ci.flags & CURSOR_SHOWING) != 0 && ci.hCursor != IntPtr.Zero;
    }

    /// <summary>
    /// Alpha-weighted centroid of a cursor bitmap, in canvas pixel indices.
    /// Returns NaN when the bitmap has no measurable mass (all-zero alpha).
    /// </summary>
    void ReadCentroid(IntPtr hbmColor, int w, int h, out double cx, out double cy)
    {
        cx = cy = double.NaN;
        if (w <= 0 || h <= 0) return;
        BITMAPINFOHEADER bi = new BITMAPINFOHEADER();
        bi.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
        bi.biWidth = w;
        bi.biHeight = -h;            // top-down: row 0 is the top row
        bi.biPlanes = 1;
        bi.biBitCount = 32;
        bi.biCompression = 0;        // BI_RGB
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
                // BGRA; alpha is the 4th byte. Premultiplied cursors still give a
                // correct centroid because the alpha channel is what we weight by.
                double a = buf[row + x * 4 + 3];
                if (a <= 0) continue;
                sw += a; sx += a * x; sy += a * y;
            }
        }
        if (sw <= 0) return;
        cx = sx / sw;
        cy = sy / sw;
    }

    /// <summary>
    /// Track the shape on screen and recompute the halo's offset from the hotspot to that
    /// shape's visual centre. Cached on the cursor handle, so a 240 Hz loop costs one
    /// GetCursorInfo per frame and a bitmap read only when Windows actually swaps shape.
    ///
    /// This feeds the window POSITION only -- never the surface geometry -- so following
    /// a shape change is free: no rebuild, no blink, no stutter.
    ///
    /// Two reasons the samples are THROTTLED and SMOOTHED rather than applied raw:
    ///
    ///  1. An .ani is a SEQUENCE of cursor handles, one per frame, and our busy/work
    ///     animation is a 290-degree arc rotating in place. The arc's alpha centroid
    ///     orbits the ring as it spins, so a raw per-frame centroid makes the halo
    ///     wobble in a small circle at the animation's frame rate. Measured on the live
    ///     desktop: the window position alternated between two values exactly (8,8) px
    ///     apart while the pointer never moved.
    ///  2. Averaging over several samples recovers the ring's true centre, because the
    ///     missing 70 degrees sweeps around too, so the time-average of the centroid is
    ///     the geometric centre -- which is what the halo should sit on.
    ///
    /// For a static shape the average is just the centroid itself, so the arrow keeps the
    /// exact measured anchor. A genuine shape change converges in about a third of a
    /// second, and it slides rather than jumps, which reads as the light following the
    /// pointer rather than as a defect.
    /// </summary>
    void UpdateAnchor(long el)
    {
        if (el - lastAnchorMs < AnchorSampleMs) return;

        CURSORINFO ci = new CURSORINFO();
        ci.cbSize = (uint)Marshal.SizeOf(typeof(CURSORINFO));
        if (!GetCursorInfo(ref ci) || ci.hCursor == IntPtr.Zero) return;
        lastAnchorMs = el;

        // Re-read the bitmap only when Windows actually swapped the shape. A spinning
        // .ani presents a different handle per frame, so this fires once per frame for an
        // animation and exactly once for a static cursor.
        if (ci.hCursor != anchorCursor)
        {
            int hx, hy;
            double cx, cy;
            int cursorPx = MeasureCursor(out hx, out hy, out cx, out cy);
            anchorCursor = ci.hCursor;

            if (double.IsNaN(cx))
            {
                // Bitmap unreadable (mask-only cursor). The arrow anchor is the best guess
                // and is what every shape used to get, so this is never worse than before.
                anchorTargetX = (ARROW_CENTRE_FRAC_X - ARROW_HOT_FRAC_X) * cursorPx;
                anchorTargetY = (ARROW_CENTRE_FRAC_Y - ARROW_HOT_FRAC_Y) * cursorPx;
            }
            else
            {
                // centroid and hotspot are both pixel indices inside the same canvas, so
                // the half-pixel offset of the coordinate convention cancels out.
                anchorTargetX = cx - hx;
                anchorTargetY = cy - hy;
            }
            if (Opt.Verbose)
                Say(string.Format("anchor: canvas {0}px hotspot ({1},{2}) centroid ({3:F1},{4:F1}) -> target ({5:F1},{6:F1})",
                    cursorPx, hx, hy, cx, cy, anchorTargetX, anchorTargetY));
        }

        // Converge EVERY tick, not only when the handle changes. Applying the weight once
        // per shape change would leave the offset frozen part-way between the old anchor
        // and the new one -- measured on the live desktop as an anchor that stopped at
        // (6.71, 7.76) when its target was (7.90, 9.40) -- which is a static misplacement
        // of exactly the kind this whole routine exists to remove.
        anchorOffX += (anchorTargetX - anchorOffX) * AnchorSmooth;
        anchorOffY += (anchorTargetY - anchorOffY) * AnchorSmooth;
    }

    // ================================================================ surface
    /// <summary>Build the halo bitmap and push it into the layered window.</summary>
    void BuildSurface()
    {
        POINT p;
        GetCursorPos(out p);
        dpiScale = DpiScaleAt(p);

        int hotX, hotY;
        int cursorPx = MeasureCursor(out hotX, out hotY);
        corePx = Math.Max(4, (int)Math.Round(cursorPx * Opt.CoreFrac));
        int radius = (int)Math.Ceiling(Opt.RadiusCore * corePx);
        int size = 2 * radius + 1;

        // Halo centre relative to the hotspot.
        //
        // This used to be `cursorPx/2 - hotX` with the hotspot read from the LIVE
        // cursor, and that was wrong twice over:
        //
        //  1. The glyph is NOT centred in its canvas. Our arrow's alpha centroid at
        //     64 px is (29.9, 29.4) against a canvas centre of (32, 32), so anchoring
        //     on cursorPx/2 parked the halo 2.1 px right and 2.6 px down of the arrow
        //     at all times -- a constant, visible separation.
        //
        //  2. Reading the hotspot live means the offset changes whenever Windows swaps
        //     the cursor shape. Measured on the live desktop: the arrow reports
        //     hotspot (22,20) -> off (10,12), while the I-beam/text/cross shapes report
        //     (32,32) -> off (0,0). The two states alternated about twice a second in
        //     the log (361 rebuilds, every one of them off=(10,12) or off=(0,0)), so
        //     the halo TELEPORTED 15.6 physical px (7.8 DIP) back and forth -- exactly
        //     the "purple separates from the arrow" the user reported.
        //
        // The arrow's geometry is a constant of the asset pack, so it is baked in as
        // fractions of cursorPx (from render/manifest.json hotspot 0.3385,0.3171 and
        // the measured 64 px centroid 29.9,29.4).
        //
        // This baked value is the SURFACE anchor -- where the gradient's centre sits
        // inside the bitmap, which must not change without a rebuild. The live, per-shape
        // correction is applied at POSITION time (see UpdateAnchor / the follow loop), so
        // a shape change costs no rebuild.
        offX = (int)Math.Round((ARROW_CENTRE_FRAC_X - ARROW_HOT_FRAC_X) * cursorPx);
        offY = (int)Math.Round((ARROW_CENTRE_FRAC_Y - ARROW_HOT_FRAC_Y) * cursorPx);
        // Seed the live anchor with the baked arrow value so the very first frame is
        // already sane even if GetCursorInfo fails; UpdateAnchor refines it as soon as it
        // can read the real shape. Reset the cache too: a rebuild usually means the DPI
        // (and therefore cursorPx) changed, which invalidates any cached pixel offset.
        anchorOffX = offX;
        anchorOffY = offY;
        anchorTargetX = offX;
        anchorTargetY = offY;
        anchorCursor = IntPtr.Zero;

        if (hBitmap != IntPtr.Zero) { DeleteObject(hBitmap); hBitmap = IntPtr.Zero; pBits = IntPtr.Zero; }

        BITMAPINFOHEADER bi = new BITMAPINFOHEADER();
        bi.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
        bi.biWidth = size; bi.biHeight = -size;      // top-down
        bi.biPlanes = 1; bi.biBitCount = 32; bi.biCompression = 0;
        bi.biSizeImage = (uint)(size * size * 4);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        hBitmap = CreateDIBSection(screenDc, ref bi, 0, out pBits, IntPtr.Zero, 0);
        ReleaseDC(IntPtr.Zero, screenDc);
        if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero)
            throw new Exception("CreateDIBSection failed err=" + Marshal.GetLastWin32Error());

        // ---- paint the radial gradient, premultiplied BGRA
        double ccx = radius, ccy = radius;
        double maxR = Opt.RadiusCore;
        // ordered dither keeps a 185 px alpha ramp from banding in 8-bit
        double[] bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
        byte[] buf = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = x - ccx, dy = y - ccy;
                double rp = Math.Sqrt(dx * dx + dy * dy);
                double rc = rp / corePx;
                double a = ProfileAlpha(rc) * Opt.AlphaScale;
                if (a > 1.0) a = 1.0;
                if (a < 0.0) a = 0.0;
                if (a > 0.0)
                {
                    double d = (bayer[((y & 3) << 2) | (x & 3)] + 0.5) / 16.0 - 0.5;
                    a += d / 255.0;
                    if (a < 0) a = 0; if (a > 1) a = 1;
                }
                int i = (y * size + x) * 4;
                if (a <= 0) continue;
                // premultiplied
                buf[i + 0] = (byte)Math.Round(COL_B * a);
                buf[i + 1] = (byte)Math.Round(COL_G * a);
                buf[i + 2] = (byte)Math.Round(COL_R * a);
                buf[i + 3] = (byte)Math.Round(a * 255.0);
            }
        }
        Marshal.Copy(buf, 0, pBits, buf.Length);

        if (!string.IsNullOrEmpty(Opt.CapturePath))
            try { SavePng(buf, size, Opt.CapturePath); } catch { }

        // ---- (re)create the window at the right size
        //
        // The window is created ONCE and then reused. It used to be destroyed and
        // recreated on every rebuild, which put a blank frame on screen each time --
        // and rebuilds do happen (DPI change, or the debounced size check below).
        // UpdateLayeredWindow can resize a layered window in place (the SIZE argument
        // is not just informational), so there is no reason to pay for a new window.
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
        POINT dst = new POINT();
        dst.x = p.x - radius + offX; dst.y = p.y - radius + offY;
        SIZE sz = new SIZE(); sz.cx = size; sz.cy = size;
        POINT src = new POINT(); src.x = 0; src.y = 0;
        BLENDFUNCTION bf = new BLENDFUNCTION();
        bf.BlendOp = AC_SRC_OVER; bf.BlendFlags = 0;
        bf.SourceConstantAlpha = 255; bf.AlphaFormat = AC_SRC_ALPHA;
        if (!UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref sz, memDc, ref src, 0,
                ref bf, ULW_ALPHA))
        {
            int err = Marshal.GetLastWin32Error();
            SelectObject(memDc, old); DeleteDC(memDc);
            throw new Exception("UpdateLayeredWindow failed err=" + err);
        }
        SelectObject(memDc, old);
        DeleteDC(memDc);
        ShowWindow(hwnd, 4 /*SW_SHOWNOACTIVATE*/);

        bmpW = size; bmpH = size;
        winX = dst.x; winY = dst.y;
        Say(string.Format("surface {0}x{0}  cursorPx={1} corePx={2} radius={3} off=({4},{5}) dpi={6}x",
            size, cursorPx, corePx, radius, offX, offY, dpiScale));
    }

    static void SavePng(byte[] bgra, int size, string path)
    {
        using (Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        {
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, size, size),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            // our buffer is premultiplied BGRA; un-premultiply for a viewable PNG
            byte[] straight = new byte[bgra.Length];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                byte a = bgra[i + 3];
                straight[i + 0] = bgra[i + 0];
                straight[i + 1] = bgra[i + 1];
                straight[i + 2] = bgra[i + 2];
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

    // ================================================================ window proc
    IntPtr OnWndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        if (m == WM_APP_QUIT) { quit = true; return IntPtr.Zero; }
        return DefWindowProc(h, m, w, l);
    }

    static WndProc procRef;   // keep alive: the delegate must not be collected

    void RegisterWindowClass()
    {
        procRef = new WndProc(OnWndProc);
        WNDCLASSEX wc = new WNDCLASSEX();
        wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
        wc.style = 0;
        wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(procRef);
        wc.lpszClassName = WNDCLASS;
        ushort atom = RegisterClassEx(ref wc);
        if (atom == 0)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 1410 /*ERROR_CLASS_ALREADY_EXISTS*/)
                throw new Exception("RegisterClassEx failed err=" + err);
        }
    }

    // ================================================================ main loop
    public int Run()
    {
        EnableDpiAwareness();
        logPath = Opt.LogPath;

        // Single instance, enforced by the kernel rather than by a pid file.
        //
        // This used to be checked only by start-glow.ps1 reading _glow.pid, and that
        // is not enough: verify-live.ps1 deletes the pid file before launching, so a
        // leftover overlay whose pid file had been removed was invisible to the
        // check. The second instance then started on top of the first, and because
        // two layered windows STACK instead of replacing each other, the violet
        // excess nearly doubled (29.2 -> 47.2) and a healthy halo measured as
        // "blown out" (0.640 > 0.60 FAIL). A real overlay from a logon session had
        // been sitting there for 12 hours (10743353 frames) when that happened.
        //
        // A named mutex cannot be defeated by deleting a file, and the OS releases it
        // automatically when the process dies -- no stale lock to clean up.
        bool ownedMutex;
        try
        {
            instanceMutex = new System.Threading.Mutex(true, MutexName, out ownedMutex);
        }
        catch (UnauthorizedAccessException)
        {
            // exists but owned by another user/session; treat as "already running"
            ownedMutex = false;
        }
        if (!ownedMutex)
        {
            // We still hold a handle to the existing mutex; drop it before leaving so
            // we do not keep the kernel object alive on the winner's behalf.
            if (instanceMutex != null) { try { instanceMutex.Dispose(); } catch { } instanceMutex = null; }
            Say("another overlay already owns " + MutexName + "; exiting instead of stacking a second halo");
            return 4;
        }

        try
        {
            timeBeginPeriod(1);   // only after we know we are the sole instance
            if (Opt.StopPath != null && File.Exists(Opt.StopPath)) File.Delete(Opt.StopPath);
            RegisterWindowClass();
            BuildSurface();
            if (Opt.PidPath != null)
            {
                string dir = Path.GetDirectoryName(Opt.PidPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(Opt.PidPath,
                    Process.GetCurrentProcess().Id + "\r\n" + hwnd.ToInt64() + "\r\n");
            }

            var sw = Stopwatch.StartNew();
            long statFrames = 0;
            long lastStatMs = 0;
            int sleepMs = Math.Max(0, 1000 / Math.Max(1, Opt.PollHz) - 1);
            var t0 = sw.ElapsedMilliseconds;
            long nextDpiCheck = 1000;
            long nextRaiseMs = RaiseEveryMs;
            long raises = 0;

            while (!quit)
            {
                // pump window messages so WM_APP_QUIT lands
                MSG msg;
                while (PeekMessage(out msg, IntPtr.Zero, 0, 0, 1 /*PM_REMOVE*/))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
                if (quit) break;

                if (Opt.StopPath != null && File.Exists(Opt.StopPath)) { Say("stop file seen"); break; }
                long el = sw.ElapsedMilliseconds;
                if (Opt.RunSeconds > 0 && el - t0 > Opt.RunSeconds * 1000) { Say("run time up"); break; }

                POINT p;
                if (!GetCursorPos(out p)) { Thread.Sleep(sleepMs); continue; }
                frames++;

                // Is the pointer actually on screen?
                //
                // GetCursorPos keeps returning the last position after Windows
                // hides the pointer, so position alone cannot answer this. The
                // halo is light behind the arrow; with no arrow it must not be on
                // screen at all. See CURSOR_SHOWING above.
                bool showing = CursorShowing();

                if (!showing)
                {
                    // Hold off briefly: crossing a window that hides the cursor for
                    // a frame or two must not make the halo blink.
                    if (!haloHidden)
                    {
                        // -1, not 0: the stopwatch is near zero at startup, so 0 is a
                        // real timestamp and would re-arm the delay every frame.
                        if (hiddenSinceMs < 0) hiddenSinceMs = el;
                        else if (el - hiddenSinceMs >= HideDelayMs)
                        {
                            if (IsWindowVisible(hwnd)) ShowWindow(hwnd, 0 /*SW_HIDE*/);
                            haloHidden = true;
                            visibilityChanges++;
                            Say(string.Format("cursor hidden at ({0},{1}) -> halo off", p.x, p.y));
                        }
                    }
                    if (haloHidden) { skipped++; Thread.Sleep(sleepMs); continue; }
                    // still inside the grace window: fall through and keep following
                }
                else
                {
                    hiddenSinceMs = -1;
                    if (haloHidden)
                    {
                        ShowWindow(hwnd, 4 /*SW_SHOWNOACTIVATE*/);
                        haloHidden = false;
                        visibilityChanges++;
                        winX = int.MinValue; winY = int.MinValue;   // force a reposition
                        Say(string.Format("cursor visible at ({0},{1}) -> halo on", p.x, p.y));
                    }
                }

                // Rebuild ONLY when the cursor's pixel size actually changes (DPI change).
                //
                // This used to also rebuild whenever the hotspot changed, and that was
                // the cause of both reported defects:
                //
                //   * "it disappears for a moment" -- BuildSurface() destroys the window
                //     and creates a new one, so the halo is off screen for the whole
                //     rebuild. Windows swaps cursor shapes constantly (arrow over the
                //     desktop, I-beam over text, hand over a link), the hotspot differs
                //     between them, so this fired about twice a second. The overlay log
                //     recorded 361 rebuilds in 31 minutes and the halo blinked each time.
                //
                //   * "it lags behind" -- each rebuild also re-reads the cursor bitmap
                //     and re-rasterises a 191x191 surface with a per-pixel profile
                //     lookup, which takes milliseconds. At 2 Hz that is a constant
                //     stutter on top of the 240 Hz follow loop.
                //
                // The size test is now the only trigger, and the hotspot is not read at
                // all: the halo's anchor is baked (ARROW_*_FRAC above). A shape change
                // with the same pixel size -- which is every shape change at a fixed DPI
                // -- therefore costs nothing.
                if (el >= nextDpiCheck)
                {
                    nextDpiCheck = el + 1000;
                    int hx, hy;
                    int want = MeasureCursor(out hx, out hy);
                    int have = (int)Math.Round(corePx / Opt.CoreFrac);
                    if (Math.Abs(want - have) > 1)
                    {
                        // Debounce. The log showed 64 -> 128 -> 64 -> 128 within 3 s
                        // (00:49:00, 00:49:02, 00:49:03), i.e. a size flip-flop, and
                        // each one rebuilt the surface. Two different shapes can be
                        // reported at different pixel sizes -- an .ani frame, or a
                        // system cursor from another DPI monitor -- so a single
                        // measurement is not trustworthy. Require the SAME new size on
                        // two consecutive checks (1 s apart) before rebuilding.
                        //
                        // Without this, a flip-flopping size means a rebuild every
                        // second, and a rebuild is the one thing that can still make
                        // the halo visibly stutter.
                        if (want == pendingCursorPx)
                        {
                            Say(string.Format("cursor pixel size changed {0} -> {1} (stable) -> rebuild",
                                have, want));
                            pendingCursorPx = 0;
                            BuildSurface();
                        }
                        else
                        {
                            pendingCursorPx = want;
                            Say(string.Format("cursor pixel size {0} -> {1} seen once, waiting for confirmation",
                                have, want));
                        }
                    }
                    else
                    {
                        pendingCursorPx = 0;
                    }
                    lastHotX = hx; lastHotY = hy;   // recorded for the log, no longer a trigger
                }

                // Follow the shape that is actually on screen. This is a position-only
                // correction, so a shape swap costs one cached bitmap read -- no rebuild,
                // no blink. See UpdateAnchor.
                UpdateAnchor(el);

                int tx = p.x - bmpW / 2 + (int)Math.Round(anchorOffX);
                int ty = p.y - bmpH / 2 + (int)Math.Round(anchorOffY);
                if (tx != winX || ty != winY)
                {
                    SetWindowPos(hwnd, Opt.Topmost ? HWND_TOPMOST : HWND_NOTOPMOST,
                        tx, ty, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                    winX = tx; winY = ty;
                    moves++;
                    if (Opt.Topmost) nextRaiseMs = el + RaiseEveryMs;
                }
                else { skipped++; }

                // Positional moves do NOT restore z-order against windows created
                // later, so re-raise on its own cadence as well.
                if (Opt.Topmost && el >= nextRaiseMs)
                {
                    nextRaiseMs = el + RaiseEveryMs;
                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                    raises++;
                }

                if (el - lastStatMs >= 500)
                {
                    long df = frames - statFrames;
                    double fps = df * 1000.0 / Math.Max(1, el - lastStatMs);
                    Log(string.Format(
                        "STAT fps={0:F0} cursor=({1},{2}) win=({3},{4}) moves={5} idle={6} total={7} raises={8} vis={9}",
                        fps, p.x, p.y, winX, winY, moves, skipped, frames, raises, visibilityChanges));
                    statFrames = frames; lastStatMs = el;
                }
                if (sleepMs > 0) Thread.Sleep(sleepMs);
            }

            Say(string.Format("shutdown frames={0} moves={1} idle={2} raises={3} vis={4}",
                frames, moves, skipped, raises, visibilityChanges));
            if (hwnd != IntPtr.Zero) { DestroyWindow(hwnd); hwnd = IntPtr.Zero; }
            if (Opt.PidPath != null) { try { File.Delete(Opt.PidPath); } catch { } }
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
            timeEndPeriod(1);
            // Release only if this thread actually owns it; a loser of the race must
            // not AbandonMutex the winner's lock.
            if (instanceMutex != null)
            {
                try { instanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
                try { instanceMutex.Dispose(); } catch { }
                instanceMutex = null;
            }
        }
    }

    // ================================================================ self test
    public int SelfTest()
    {
        EnableDpiAwareness();
        logPath = Opt.LogPath;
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

            // click-through: sample points over the glow and ask who owns them
            POINT p; GetCursorPos(out p);
            int hits = 0;
            int[][] probes = new int[][] {
                new int[]{ 0,0 }, new int[]{ 60,0 }, new int[]{ 0,60 },
                new int[]{ 60,60 }, new int[]{ 90,0 } };
            foreach (int[] o in probes)
            {
                POINT q; q.x = p.x - bmpW / 2 + offX + o[0]; q.y = p.y - bmpH / 2 + offY + o[1];
                if (WindowFromPoint(q) == hwnd) hits++;
            }
            chk(hits == 0, "click-through (" + hits + "/5 hit us)");

            // bitmap sanity: centre alpha, alpha at 1 core width, alpha at the rim
            double aC = SampleAlpha(bmpW / 2, bmpH / 2);
            double a1 = SampleAlpha(bmpW / 2 + corePx, bmpH / 2);
            double aEdge = SampleAlpha(1, bmpH / 2);
            Console.WriteLine("  centre alpha {0:F3}  1-core-width alpha {1:F3}  rim alpha {2:F3}",
                aC, a1, aEdge);
            // Bounds bracket the current table (flat 0.250 out to 0.70 core widths,
            // then decaying). Three profiles have been in this file, so the history is
            // worth keeping straight:
            //   0.394 plateau / 3.92 cw : fitted to the reference recording
            //   0.300 plateau / 2.45 cw : rescaled 0.625x when the user said "too big"
            //   0.250 plateau / 2.15 cw : re-fitted to the side-by-side clip, which put
            //                             the target's peak at B-R +15.5 and its 50% point
            //                             at 1.00 core widths
            //
            // These are deliberately narrow. A wide bracket would still "pass" if
            // someone reverted half the rescale, which is exactly the mistake this
            // check exists to catch.
            chk(aC > 0.22 && aC < 0.28, "centre alpha in 0.22..0.28");
            chk(a1 > 0.10 && a1 < 0.15, "1-core alpha in 0.10..0.15");
            chk(aEdge < 0.02, "outer rim fully transparent");

            // the ramp must be monotone: no ring
            bool mono = true;
            double prev = 1.0;
            for (int r = 0; r < bmpW / 2; r++)
            {
                double a = SampleAlpha(bmpW / 2 + r, bmpH / 2);
                if (a > prev + 0.004) { mono = false; break; }
                prev = a;
            }
            chk(mono, "alpha decays monotonically (no ring)");

            // The headline geometric requirement. It used to be "5-7x the arrow's
            // core width", taken from the reference recording; the user then said the
            // bloom was too big, and the phone photo (both pointers in one frame, so
            // the ratio is trustworthy) put the wanted bloom at 2.75x core diameter
            // against our 4.55x. The side-by-side clip then measured it properly on a
            // common optical system: the target reaches 50% at 1.00 core widths and is
            // gone by 2.05, giving a 15% contour at 3.10x.
            //
            // The profile below was generated to match that shape, and lands at 2.92x.
            // The 5.0..7.5 bracket is kept in the comment as history: it was correct
            // for the reference recording, and it is why the bloom was too big -- the
            // reference and the user's preferred look are not the same thing.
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

            // Visibility plumbing. The halo must be able to tell "pointer here" from
            // "pointer gone", and CURSORINFO is the only source that knows. This does
            // not assert the current state (the pointer may legitimately be hidden
            // right now) -- it asserts the query works and agrees with itself, which
            // is what the follow loop depends on.
            CURSORINFO visCheck = new CURSORINFO();
            visCheck.cbSize = (uint)Marshal.SizeOf(typeof(CURSORINFO));
            bool gotInfo = GetCursorInfo(ref visCheck);
            chk(gotInfo, "cursor-visibility query works");
            bool showingNow = CursorShowing();
            chk(showingNow == ((visCheck.flags & CURSOR_SHOWING) != 0 && visCheck.hCursor != IntPtr.Zero),
                "visibility flag agrees with hCursor");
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
            if (hwnd != IntPtr.Zero) { DestroyWindow(hwnd); hwnd = IntPtr.Zero; }
        }
    }

    double SampleAlpha(int x, int y)
    {
        if (pBits == IntPtr.Zero || x < 0 || y < 0 || x >= bmpW || y >= bmpH) return 0;
        byte a = Marshal.ReadByte(pBits, (y * bmpW + x) * 4 + 3);
        return a / 255.0;
    }
}
