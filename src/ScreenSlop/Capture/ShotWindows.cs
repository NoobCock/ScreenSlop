using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;

namespace ScreenSlop;

public readonly record struct SnapWin(IntPtr Hwnd, PxRect Bounds);

public sealed unsafe partial class Shot
{
    public MonInfo MonAt(int x, int y)
    {
        foreach (var m in Mons)
            if (m.Bounds.Contains(x, y)) return m;

        MonInfo best = Mons[0];
        long bestD = long.MaxValue;
        foreach (var m in Mons)
        {
            long dx = x < m.Bounds.X ? m.Bounds.X - x : (x >= m.Bounds.R ? x - m.Bounds.R + 1 : 0);
            long dy = y < m.Bounds.Y ? m.Bounds.Y - y : (y >= m.Bounds.B ? y - m.Bounds.B + 1 : 0);
            long d = dx * dx + dy * dy;
            if (d < bestD) { bestD = d; best = m; }
        }
        return best;
    }

    public SnapWin HitSnapWin(int x, int y)
    {
        foreach (var w in SnapWins)
            if (w.Bounds.Contains(x, y)) return w;
        return new SnapWin(IntPtr.Zero, MonAt(x, y).Bounds);
    }

    public PxRect HitSnap(int x, int y) => HitSnapWin(x, y).Bounds;

    public IntPtr ResolveWinForBox(PxRect box, IntPtr hintHwnd)
    {
        if (box.Empty) return IntPtr.Zero;

        if (hintHwnd != IntPtr.Zero && IsLiveCapturableWin(hintHwnd))
        {
            foreach (var w in SnapWins)
            {
                if (w.Hwnd == hintHwnd && BoxIoU(box, w.Bounds) >= 0.35)
                    return hintHwnd;
            }
        }

        IntPtr bestH = IntPtr.Zero;
        double bestIou = 0.0;
        foreach (var w in SnapWins)
        {
            if (w.Hwnd == IntPtr.Zero || !IsLiveCapturableWin(w.Hwnd)) continue;
            double iou = BoxIoU(box, w.Bounds);
            if (iou > bestIou)
            {
                bestIou = iou;
                bestH = w.Hwnd;
            }
        }
        if (bestIou >= 0.35 && bestH != IntPtr.Zero)
            return bestH;

        int cx = box.X + box.W / 2;
        int cy = box.Y + box.H / 2;
        foreach (var w in SnapWins)
        {
            if (w.Hwnd != IntPtr.Zero && w.Bounds.Contains(cx, cy) && IsLiveCapturableWin(w.Hwnd))
                return w.Hwnd;
        }
        return IntPtr.Zero;
    }

    private static bool IsLiveCapturableWin(IntPtr h)
        => h != IntPtr.Zero && Win32.IsWindow(h) && Win32.IsWindowVisible(h) && !Win32.IsIconic(h);

    private static double BoxIoU(PxRect a, PxRect b)
    {
        PxRect inter = a.Intersect(b);
        if (inter.Empty) return 0.0;
        long ia = (long) inter.W * inter.H;
        long ua = (long) a.W * a.H + (long) b.W * b.H - ia;
        return ua > 0 ? ia / (double) ua : 0.0;
    }

    private static List<MonInfo> GrabMonitors(int vx, int vy, int vw, int vh)
    {
        var list = new List<MonInfo>(4);
        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Win32.RECT _, IntPtr _) =>
        {
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfo(hMon, ref mi))
            {
                double sc = 1.0;
                if (Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                    sc = dx / 96.0;
                var r = new PxRect(mi.rcMonitor.Left - vx, mi.rcMonitor.Top - vy, mi.rcMonitor.W, mi.rcMonitor.H).Clamp(vw, vh);
                if (!r.Empty) list.Add(new MonInfo(hMon, r, sc));
            }
            return true;
        }, IntPtr.Zero);

        if (list.Count == 0)
            list.Add(new MonInfo(IntPtr.Zero, new PxRect(0, 0, vw, vh), 1.0));
        return list;
    }

    private static List<SnapWin> GrabWindows(
        int vx, int vy, int vw, int vh,
        List<MonInfo> mons,
        IReadOnlySet<IntPtr>? excludeHwnds,
        IReadOnlyList<PxRect>? priorityRects)
    {
        var list = new List<SnapWin>(36);

        if (priorityRects != null)
        {
            foreach (var pr in priorityRects)
            {
                var c = pr.Clamp(vw, vh);
                if (c.W >= 8 && c.H >= 8)
                    list.Add(new SnapWin(IntPtr.Zero, c));
            }
        }

        var sb = new StringBuilder(64);

        Win32.EnumWindows((hWnd, _) =>
        {
            if ((excludeHwnds != null && excludeHwnds.Contains(hWnd)) ||
                !Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
                return true;

            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (Win32.GetWindowDisplayAffinity(hWnd, out uint aff) && aff == Win32.WDA_EXCLUDEFROMCAPTURE)
                return true;

            long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & Win32.WS_EX_TRANSPARENT) != 0 && (ex & Win32.WS_EX_LAYERED) != 0)
                return true;

            if ((ex & Win32.WS_EX_LAYERED) != 0 &&
                Win32.GetLayeredWindowAttributes(hWnd, out uint _, out byte alpha, out uint flags) &&
                (flags & Win32.LWA_ALPHA) != 0 && alpha == 0)
                return true;

            sb.Clear();
            Win32.GetClassName(hWnd, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow")
                return true;

            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT rc, Marshal.SizeOf<Win32.RECT>()) != 0)
                if (!Win32.GetWindowRect(hWnd, out rc))
                    return true;

            var pr = new PxRect(rc.Left - vx, rc.Top - vy, rc.W, rc.H).Clamp(vw, vh);
            if (pr.W < 8 || pr.H < 8) return true;

            if (Win32.IsZoomed(hWnd))
            {
                IntPtr hm = Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST);
                foreach (var m in mons)
                    if (m.Handle == hm) { pr = pr.Intersect(m.Bounds); break; }
            }

            if (!pr.Empty) list.Add(new SnapWin(hWnd, pr));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public static PxRect ActiveWindowRect(Shot s, IntPtr ignoreHwnd)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero && fg != ignoreHwnd && Win32.IsWindowVisible(fg) && !Win32.IsIconic(fg))
        {
            if (Win32.DwmGetWindowAttribute(fg, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT rc, Marshal.SizeOf<Win32.RECT>()) != 0)
                Win32.GetWindowRect(fg, out rc);
            var pr = new PxRect(rc.Left - s.Vx, rc.Top - s.Vy, rc.W, rc.H).Clamp(s.W, s.H);
            if (Win32.IsZoomed(fg))
            {
                IntPtr hm = Win32.MonitorFromWindow(fg, Win32.MONITOR_DEFAULTTONEAREST);
                foreach (var m in s.Mons)
                    if (m.Handle == hm) { pr = pr.Intersect(m.Bounds); break; }
            }
            if (!pr.Empty) return pr;
        }
        var (cx, cy) = s.CursorPx();
        return s.MonAt(cx, cy).Bounds;
    }

    private static IntPtr ResolveActiveDesktopHwnd(IntPtr ignoreHwnd)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero && fg != ignoreHwnd && Win32.IsWindowVisible(fg) && !Win32.IsIconic(fg))
            return fg;

        IntPtr found = IntPtr.Zero;
        var sb = new StringBuilder(64);
        Win32.EnumWindows((hWnd, _) =>
        {
            if (hWnd == ignoreHwnd || !IsEligibleDesktopWindow(hWnd, sb))
                return true;
            found = hWnd;
            return false;
        }, IntPtr.Zero);
        return found != IntPtr.Zero ? found : fg;
    }

    private static PxRect ResolveDirectGlobalRect(int mode, bool fullAllMonitors, IntPtr ignoreHwnd, PxRect? activeOverlayLocalBox, out IntPtr resolvedHwnd)
    {
        resolvedHwnd = IntPtr.Zero;
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
        var virt = new PxRect(vx, vy, vw, vh);

        if (mode == 1)
        {
            resolvedHwnd = ResolveActiveDesktopHwnd(ignoreHwnd);
            if (fullAllMonitors) return virt;
            return CursorMonitorGlobalRect(virt);
        }

        if (activeOverlayLocalBox is { Empty: false } ob)
        {
            var ovGlobal = new PxRect(vx + ob.X, vy + ob.Y, ob.W, ob.H).Intersect(virt);
            if (!ovGlobal.Empty) return ovGlobal;
        }

        IntPtr fg = Win32.GetForegroundWindow();
        if (TryGetCaptureableWindowGlobalRect(fg, ignoreHwnd, virt, out var fgRc))
        {
            resolvedHwnd = fg;
            return fgRc;
        }

        if (ignoreHwnd != IntPtr.Zero)
        {
            PxRect fallbackWin = default;
            IntPtr fallbackH = IntPtr.Zero;
            var sb = new StringBuilder(64);
            Win32.EnumWindows((hWnd, _) =>
            {
                if (hWnd == ignoreHwnd || !IsEligibleDesktopWindow(hWnd, sb))
                    return true;
                if (TryGetCaptureableWindowGlobalRect(hWnd, ignoreHwnd, virt, out var r))
                {
                    fallbackWin = r;
                    fallbackH = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (!fallbackWin.Empty)
            {
                resolvedHwnd = fallbackH;
                return fallbackWin;
            }
        }

        return CursorMonitorGlobalRect(virt);
    }

    private static bool TryGetCaptureableWindowGlobalRect(IntPtr hWnd, IntPtr ignoreHwnd, PxRect virt, out PxRect result)
    {
        result = default;
        if (hWnd == IntPtr.Zero || hWnd == ignoreHwnd || !Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
            return false;
        if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;
        if (Win32.GetWindowDisplayAffinity(hWnd, out uint aff) && aff == Win32.WDA_EXCLUDEFROMCAPTURE)
            return false;

        if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT rc, Marshal.SizeOf<Win32.RECT>()) != 0)
            if (!Win32.GetWindowRect(hWnd, out rc))
                return false;

        var pr = new PxRect(rc.Left, rc.Top, rc.W, rc.H);
        if (Win32.IsZoomed(hWnd))
        {
            IntPtr hm = Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfo(hm, ref mi))
                pr = pr.Intersect(new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.W, mi.rcMonitor.H));
        }

        pr = pr.Intersect(virt);
        if (pr.W < 8 || pr.H < 8)
            return false;

        result = pr;
        return true;
    }

    private static bool IsEligibleDesktopWindow(IntPtr hWnd, StringBuilder sb)
    {
        if (!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd)) return false;
        long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
        if ((ex & Win32.WS_EX_TRANSPARENT) != 0 && (ex & Win32.WS_EX_LAYERED) != 0) return false;
        if ((ex & Win32.WS_EX_LAYERED) != 0 &&
            Win32.GetLayeredWindowAttributes(hWnd, out _, out byte alpha, out uint flags) &&
            (flags & Win32.LWA_ALPHA) != 0 && alpha == 0)
            return false;

        sb.Clear();
        Win32.GetClassName(hWnd, sb, sb.Capacity);
        string cls = sb.ToString();
        return cls is not ("Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd");
    }

    private static PxRect CursorMonitorGlobalRect(PxRect fallback)
    {
        Win32.GetCursorPos(out var pt);
        IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (Win32.GetMonitorInfo(hMon, ref mi))
        {
            var r = new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.W, mi.rcMonitor.H);
            if (!r.Empty) return r;
        }
        return fallback;
    }

    // DWM offscreen redirect grab via PrintWindow(PW_RENDERFULLCONTENT): rips clean pixels from occluded background HWNDs without activating them
    public static bool TryGrabWindowUnoccluded(IntPtr hwnd, Shot? bgShot, out byte[] bgra, out int outW, out int outH, out PxRect globalExtRc)
    {
        bgra = Array.Empty<byte>();
        outW = outH = 0;
        globalExtRc = default;

        if (!IsLiveCapturableWin(hwnd))
            return false;
        if (!Win32.GetWindowRect(hwnd, out var winRc) || winRc.W < 8 || winRc.H < 8)
            return false;

        if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT extRc, Marshal.SizeOf<Win32.RECT>()) != 0)
            extRc = winRc;

        if (Win32.IsZoomed(hwnd))
        {
            IntPtr hm = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfo(hm, ref mi))
            {
                extRc.Left = Math.Max(extRc.Left, mi.rcMonitor.Left);
                extRc.Top = Math.Max(extRc.Top, mi.rcMonitor.Top);
                extRc.Right = Math.Min(extRc.Right, mi.rcMonitor.Right);
                extRc.Bottom = Math.Min(extRc.Bottom, mi.rcMonitor.Bottom);
            }
        }

        int winW = winRc.W, winH = winRc.H;
        int cropX = Math.Clamp(extRc.Left - winRc.Left, 0, winW - 1);
        int cropY = Math.Clamp(extRc.Top - winRc.Top, 0, winH - 1);
        int cw = Math.Clamp(extRc.W, 1, winW - cropX);
        int ch = Math.Clamp(extRc.H, 1, winH - cropY);
        if (cw < 8 || ch < 8)
            return false;

        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        IntPtr mdc = Win32.CreateCompatibleDC(sdc);
        IntPtr dib = IntPtr.Zero, oldObj = IntPtr.Zero;
        try
        {
            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint) sizeof(Win32.BITMAPINFOHEADER),
                    biWidth = winW,
                    biHeight = -winH,
                    biPlanes = 1,
                    biBitCount = 32
                }
            };
            dib = Win32.CreateDIBSection(sdc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
                return false;

            oldObj = Win32.SelectObject(mdc, dib);

            bool ok = Win32.PrintWindow(hwnd, mdc, Win32.PW_RENDERFULLCONTENT);
            if (!ok || !HasNonBlackPixels((uint*) bits, winW, cropX, cropY, cw, ch))
            {
                new Span<uint>((void*) bits, winW * winH).Clear();
                ok = Win32.PrintWindow(hwnd, mdc, 0);
                if (!ok || !HasNonBlackPixels((uint*) bits, winW, cropX, cropY, cw, ch))
                    return false;
            }

            globalExtRc = new PxRect(winRc.Left + cropX, winRc.Top + cropY, cw, ch);
            outW = cw;
            outH = ch;
            bgra = new byte[cw * ch * 4];

            const int cornerPad = 14;
            fixed (byte* pOut = bgra)
            {
                for (int y = 0; y < ch; y++)
                {
                    uint* sRow = (uint*) bits + (long) (cropY + y) * winW + cropX;
                    uint* dRow = (uint*) (pOut + (long) y * cw * 4);
                    bool nearVertCorner = y < cornerPad || y >= ch - cornerPad;

                    for (int x = 0; x < cw; x++)
                    {
                        uint rawPx = sRow[x];
                        if (rawPx == 0 && nearVertCorner && (x < cornerPad || x >= cw - cornerPad) && bgShot != null)
                        {
                            int bx = globalExtRc.X + x - bgShot.Vx;
                            int by = globalExtRc.Y + y - bgShot.Vy;
                            if ((uint) bx < (uint) bgShot.W && (uint) by < (uint) bgShot.H)
                            {
                                Color bc = bgShot.PixelAt(bx, by);
                                dRow[x] = 0xFF000000u | ((uint) bc.R << 16) | ((uint) bc.G << 8) | bc.B;
                                continue;
                            }
                        }
                        dRow[x] = rawPx | 0xFF000000u;
                    }
                }
            }
            return true;
        }
        finally
        {
            if (mdc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) Win32.SelectObject(mdc, oldObj);
                if (dib != IntPtr.Zero) Win32.DeleteObject(dib);
                Win32.DeleteDC(mdc);
            }
            if (sdc != IntPtr.Zero)
                Win32.ReleaseDC(IntPtr.Zero, sdc);
        }
    }

    private static bool HasNonBlackPixels(uint* bits, int stridePx, int cx, int cy, int cw, int ch)
    {
        int stepY = Math.Max(1, ch / 32);
        int stepX = Math.Max(1, cw / 32);
        for (int y = 0; y < ch; y += stepY)
        {
            uint* row = bits + (long) (cy + y) * stridePx + cx;
            for (int x = 0; x < cw; x += stepX)
            {
                if ((row[x] & 0x00FFFFFFu) != 0)
                    return true;
            }
        }
        return false;
    }
}
