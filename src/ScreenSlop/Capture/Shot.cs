using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenSlop;

public sealed unsafe partial class Shot
{
    internal readonly record struct DirectGrab(RawBuf Raw, int W, int H, int Stride, PxRect GlobalRc, NameFmt.CaptureMeta Meta);

    public int Vx { get; private set; }
    public int Vy { get; private set; }
    internal void SetGlobalOrigin(int vx, int vy) { Vx = vx; Vy = vy; }
    public int W { get; private set; }
    public int H { get; private set; }
    public int PixelStride { get; private set; }
    public IntPtr PixelData { get; private set; }
    public byte* PixelPtr => (byte*) PixelData;
    public BitmapSource Bmp { get; private set; } = null!;
    public IntPtr MemDc => _buf?.Mdc ?? IntPtr.Zero;
    public List<MonInfo> Mons { get; private set; } = new();
    public List<SnapWin> SnapWins { get; private set; } = new();
    public string ActiveTitle { get; private set; } = "";
    public string ActiveProcess { get; private set; } = "";

    public NameFmt.CaptureMeta BuildMeta(int width, int height, PxRect? localBox = null, IntPtr hintHwnd = default)
    {
        string title = ActiveTitle;
        string proc = ActiveProcess;
        if (localBox is { Empty: false } box)
        {
            IntPtr h = ResolveWinForBox(box, hintHwnd);
            if (h != IntPtr.Zero)
            {
                var (t, p) = Win32.ReadWindowMeta(h);
                if (!string.IsNullOrEmpty(t)) title = t;
                if (!string.IsNullOrEmpty(p)) proc = p;
            }
        }
        return new NameFmt.CaptureMeta(width, height, title, proc);
    }

    public Color PixelAt(int x, int y)
    {
        if (PixelData == IntPtr.Zero) return Colors.Black;
        x = Math.Clamp(x, 0, W - 1);
        y = Math.Clamp(y, 0, H - 1);
        byte* p = PixelPtr + (long) y * PixelStride + (x << 2);
        return Color.FromArgb(255, p[2], p[1], p[0]);
    }

    public (int X, int Y) CursorPx()
    {
        Win32.GetCursorPos(out var p);
        return (Math.Clamp(p.X - Vx, 0, W - 1), Math.Clamp(p.Y - Vy, 0, H - 1));
    }

    private void RebindInteropBitmap()
    {
        IntPtr sec = _buf?.Section ?? _standalone?.Section ?? IntPtr.Zero;
        if (sec == IntPtr.Zero) return;
        var bmp = (InteropBitmap) Imaging.CreateBitmapSourceFromMemorySection(sec, W, H, PixelFormats.Bgra32, PixelStride, 0);
        if (_buf != null) _buf.Bmp = bmp;
        if (_standalone != null) _standalone.Bmp = bmp;
        Bmp = bmp;
    }

    public void BlitCropped(BitmapSource cropped, PxRect dstLocal)
    {
        if (PixelData == IntPtr.Zero) return;
        _mosCache.Clear();
        _gaussCache.Clear();
        dstLocal = dstLocal.Clamp(W, H);
        int cw = Math.Min(dstLocal.W, cropped.PixelWidth);
        int ch = Math.Min(dstLocal.H, cropped.PixelHeight);
        if (cw <= 0 || ch <= 0) return;

        BitmapSource bsrc = cropped.Format == PixelFormats.Bgra32 || cropped.Format == PixelFormats.Pbgra32
            ? cropped
            : new FormatConvertedBitmap(cropped, PixelFormats.Bgra32, null, 0);

        int srcStride = cw * 4;
        using var patch = RawBuf.Rent(ch * srcStride);
        bsrc.CopyPixels(new Int32Rect(0, 0, cw, ch), patch.Handle, patch.Length, srcStride);

        byte* pDstBase = PixelPtr;
        for (int y = 0; y < ch; y++)
        {
            uint* sp = (uint*) (patch.Ptr + (long) y * srcStride);
            uint* dp = (uint*) (pDstBase + (long) (dstLocal.Y + y) * PixelStride) + dstLocal.X;
            for (int x = 0; x < cw; x++)
                dp[x] = sp[x] | 0xFF000000u;
        }
        RebindInteropBitmap();
    }

    public void BlitRaw(byte[] srcBgra, int srcW, int srcH, PxRect dstLocal)
    {
        if (PixelData == IntPtr.Zero) return;
        _mosCache.Clear();
        _gaussCache.Clear();
        dstLocal = dstLocal.Clamp(W, H);
        int cw = Math.Min(dstLocal.W, srcW);
        int ch = Math.Min(dstLocal.H, srcH);
        if (cw <= 0 || ch <= 0) return;

        int srcStride = srcW * 4;
        byte* pDstBase = PixelPtr;
        fixed (byte* pPatch = srcBgra)
        {
            for (int y = 0; y < ch; y++)
            {
                uint* sp = (uint*) (pPatch + (long) y * srcStride);
                uint* dp = (uint*) (pDstBase + (long) (dstLocal.Y + y) * PixelStride) + dstLocal.X;
                for (int x = 0; x < cw; x++)
                    dp[x] = sp[x] | 0xFF000000u;
            }
        }
        RebindInteropBitmap();
    }

    public static Shot FromStandaloneBgra(byte[] bgra, int w, int h, int globalX, int globalY, double monScale, IntPtr hMon, string activeTitle = "", string activeProcess = "")
    {
        fixed (byte* pSrc = bgra)
            return FromStandalonePtr(pSrc, w, h, w * 4, globalX, globalY, monScale, hMon, activeTitle, activeProcess);
    }

    internal static Shot FromStandalonePtr(byte* srcPtr, int w, int h, int srcStride, int globalX, int globalY, double monScale, IntPtr hMon, string activeTitle = "", string activeProcess = "")
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        int dstStride = w * 4;

        var mem = new StandaloneMem(w, h, dstStride);
        byte* dstBase = (byte*) mem.View;
        for (int y = 0; y < h; y++)
        {
            uint* sp = (uint*) (srcPtr + (long) y * srcStride);
            uint* dp = (uint*) (dstBase + (long) y * dstStride);
            for (int x = 0; x < w; x++)
                dp[x] = sp[x] | 0xFF000000u;
        }
        mem.Bmp!.Invalidate();

        if (string.IsNullOrEmpty(activeTitle) && string.IsNullOrEmpty(activeProcess))
            (activeTitle, activeProcess) = Win32.ReadWindowMeta(Win32.GetForegroundWindow());

        return new Shot
        {
            _buf = null,
            _standalone = mem,
            Vx = globalX,
            Vy = globalY,
            W = w,
            H = h,
            PixelStride = dstStride,
            PixelData = mem.View,
            Bmp = mem.Bmp,
            Mons = [new MonInfo(hMon, new PxRect(0, 0, w, h), monScale > 0 ? monScale : 1.0)],
            SnapWins = [],
            ActiveTitle = activeTitle,
            ActiveProcess = activeProcess
        };
    }

    // Sub-5ms direct screen grab for rapid PrtScn / Alt+PrtScn: VirtualAlloc RawBuf (0 LOH), skips EnumWindows/WriteableBitmap/RTB
    internal static DirectGrab GrabDirect(int mode, bool fullAllMonitors, IntPtr ignoreHwnd, PxRect? activeOverlayLocalBox, bool includeCursor = false)
    {
        PxRect globalRc = ResolveDirectGlobalRect(mode, fullAllMonitors, ignoreHwnd, activeOverlayLocalBox, out IntPtr activeHwnd);
        var (winTitle, winProc) = Win32.ReadWindowMeta(activeHwnd != IntPtr.Zero ? activeHwnd : ResolveActiveDesktopHwnd(ignoreHwnd));
        int w = Math.Max(1, globalRc.W);
        int h = Math.Max(1, globalRc.H);
        int stride = w * 4;
        int rawBytes = h * stride;

        if (_fastDib == null || _fastDib.W < w || _fastDib.H < h || _fastDib.Mdc == IntPtr.Zero)
        {
            int allocW = Math.Max(w, _fastDib?.W ?? 0);
            int allocH = Math.Max(h, _fastDib?.H ?? 0);
            _fastDib?.Dispose();
            _fastDib = new DirectDib(allocW, allocH);
        }

        var dib = _fastDib;
        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        Win32.BitBlt(dib.Mdc, 0, 0, w, h, sdc, globalRc.X, globalRc.Y, Win32.SRCCOPY | Win32.CAPTUREBLT);
        Win32.ReleaseDC(IntPtr.Zero, sdc);

        if (includeCursor)
            DrawCursorOnDc(dib.Mdc, globalRc.X, globalRc.Y, w, h);
        Win32.GdiFlush();

        var raw = RawBuf.Rent(rawBytes);
        uint* dibBase = (uint*) dib.Bits;
        byte* rawBase = raw.Ptr;
        int dibW = dib.W;
        int wPairs = w >> 1;
        bool oddW = (w & 1) != 0;

        if ((long) w * h >= 500_000)
        {
            Parallel.For(0, h, y =>
            {
                uint* sRow = dibBase + (long) y * dibW;
                uint* dRow = (uint*) (rawBase + (long) y * stride);
                ulong* s64 = (ulong*) sRow;
                ulong* d64 = (ulong*) dRow;
                for (int i = 0; i < wPairs; i++)
                    d64[i] = s64[i] | 0xFF000000FF000000UL;
                if (oddW)
                    dRow[w - 1] = sRow[w - 1] | 0xFF000000u;
            });
        }
        else
        {
            for (int y = 0; y < h; y++)
            {
                uint* sRow = dibBase + (long) y * dibW;
                uint* dRow = (uint*) (rawBase + (long) y * stride);
                ulong* s64 = (ulong*) sRow;
                ulong* d64 = (ulong*) dRow;
                for (int i = 0; i < wPairs; i++)
                    d64[i] = s64[i] | 0xFF000000FF000000UL;
                if (oddW)
                    dRow[w - 1] = sRow[w - 1] | 0xFF000000u;
            }
        }

        var meta = new NameFmt.CaptureMeta(w, h, winTitle, winProc);
        return new DirectGrab(raw, w, h, stride, globalRc, meta);
    }

    public static Shot Capture(
        IReadOnlySet<IntPtr>? excludeSnapHwnds = null,
        IReadOnlyList<PxRect>? prioritySnapRects = null,
        bool includeCursor = false)
    {
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

        var fb = RentBuf(vw, vh);

        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        Win32.BitBlt(fb.Mdc, 0, 0, vw, vh, sdc, vx, vy, Win32.SRCCOPY | Win32.CAPTUREBLT);
        Win32.ReleaseDC(IntPtr.Zero, sdc);

        // Draw cursor onto GDI DIB BEFORE in-place 64-bit alpha clamp so XOR cursors never punch 0x00 alpha holes
        if (includeCursor)
            DrawCursorOnDc(fb.Mdc, vx, vy, vw, vh);
        Win32.GdiFlush();

        // Stamp opaque 0xFF alpha in-place on the single shared section (zero copy!)
        int n = vw * vh;
        ulong* p64 = (ulong*) fb.Bits;
        int n64 = n >> 1;
        for (int i = 0; i < n64; i++)
            p64[i] |= 0xFF000000FF000000UL;
        if ((n & 1) != 0)
            ((uint*) fb.Bits)[n - 1] |= 0xFF000000u;

        // WPF's InteropBitmap.Invalidate() can ghost old D3D9 textures after Detach -> fresh wrapper over same Section kills it cold
        var bmp = fb.RebindBitmap();

        var mons = GrabMonitors(vx, vy, vw, vh);
        var wins = GrabWindows(vx, vy, vw, vh, mons, excludeSnapHwnds, prioritySnapRects);

        IntPtr fg = Win32.GetForegroundWindow();
        if (excludeSnapHwnds != null && excludeSnapHwnds.Contains(fg))
            fg = wins.Count > 0 ? wins[0].Hwnd : IntPtr.Zero;
        var (actTitle, actProc) = Win32.ReadWindowMeta(fg);

        return new Shot
        {
            _buf = fb,
            Vx = vx, Vy = vy, W = vw, H = vh,
            PixelStride = fb.Stride,
            PixelData = fb.Bits,
            Bmp = bmp,
            Mons = mons, SnapWins = wins,
            ActiveTitle = actTitle,
            ActiveProcess = actProc
        };
    }

    internal static void DrawCursorOnDc(IntPtr mdc, int originX, int originY, int dcW, int dcH)
    {
        if (mdc == IntPtr.Zero || dcW <= 0 || dcH <= 0) return;

        var ci = new Win32.CURSORINFO { cbSize = Marshal.SizeOf<Win32.CURSORINFO>() };
        if (!Win32.GetCursorInfo(ref ci)) return;
        if ((ci.flags & Win32.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;

        DrawSpecificCursorOnDc(mdc, ci.hCursor, ci.ptScreenPos, originX, originY, dcW, dcH);
    }

    internal static void DrawSpecificCursorOnDc(IntPtr mdc, IntPtr hCursor, Win32.POINT screenPos, int originX, int originY, int dcW, int dcH)
    {
        if (mdc == IntPtr.Zero || hCursor == IntPtr.Zero) return;

        IntPtr hIcon = Win32.CopyIcon(hCursor);
        bool ownsCopy = hIcon != IntPtr.Zero && hIcon != hCursor;
        if (hIcon == IntPtr.Zero)
            hIcon = hCursor;

        Win32.ICONINFO ii = default;
        try
        {
            if (!Win32.GetIconInfo(hIcon, out ii))
                return;

            int bmpW = 0, bmpH = 0;
            int cbBm = Marshal.SizeOf<Win32.BITMAP>();
            if (ii.hbmColor != IntPtr.Zero && Win32.GetObject(ii.hbmColor, cbBm, out var bmCol) != 0 && bmCol.bmWidth > 0 && bmCol.bmHeight != 0)
            {
                bmpW = bmCol.bmWidth;
                bmpH = Math.Abs(bmCol.bmHeight);
            }
            else if (ii.hbmMask != IntPtr.Zero && Win32.GetObject(ii.hbmMask, cbBm, out var bmMask) != 0 && bmMask.bmWidth > 0 && bmMask.bmHeight != 0)
            {
                bmpW = bmMask.bmWidth;
                int mh = Math.Abs(bmMask.bmHeight);
                bmpH = (!ii.fIcon && mh >= bmpW * 2) ? mh / 2 : mh;
            }

            if (bmpW <= 0 || bmpH <= 0)
            {
                bmpW = Math.Max(16, Win32.GetSystemMetrics(Win32.SM_CXCURSOR));
                bmpH = Math.Max(16, Win32.GetSystemMetrics(Win32.SM_CYCURSOR));
            }

            double scale = 1.0;
            IntPtr hMon = Win32.MonitorFromPoint(screenPos, Win32.MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint monDpi, out _) == 0 && monDpi > 0)
            {
                int sysCx = Win32.GetSystemMetrics(Win32.SM_CXCURSOR);
                int monCx = Win32.GetSystemMetricsForDpi(Win32.SM_CXCURSOR, monDpi);
                if (sysCx > 0 && monCx > 0 && monCx != sysCx && bmpW != monCx)
                    scale = (double) monCx / sysCx;
            }

            int drawW = Math.Max(1, (int) Math.Round(bmpW * scale));
            int drawH = Math.Max(1, (int) Math.Round(bmpH * scale));
            int hotX = ii.fIcon ? 0 : (int) Math.Round(ii.xHotspot * scale);
            int hotY = ii.fIcon ? 0 : (int) Math.Round(ii.yHotspot * scale);

            int drawX = screenPos.X - originX - hotX;
            int drawY = screenPos.Y - originY - hotY;

            if (drawX + drawW <= 0 || drawY + drawH <= 0 || drawX >= dcW || drawY >= dcH)
                return;

            Win32.DrawIconEx(mdc, drawX, drawY, hIcon, drawW, drawH, 0, IntPtr.Zero, Win32.DI_NORMAL);
        }
        finally
        {
            if (ii.hbmColor != IntPtr.Zero) Win32.DeleteObject(ii.hbmColor);
            if (ii.hbmMask != IntPtr.Zero) Win32.DeleteObject(ii.hbmMask);
            if (ownsCopy) Win32.DestroyIcon(hIcon);
        }
    }
}
