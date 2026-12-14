using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ScreenSlop;

internal sealed partial class ShotToastWin
{
    private static readonly Dictionary<IntPtr, ShotToastWin> Hosts = new();

    private readonly IntPtr _hMon;
    private HwndSource? _src;
    private IntPtr _hwnd;
    private IntPtr _origWndProc;
    private Win32.WndProcDelegate? _subProcDel;

    private readonly Canvas _root;
    private readonly List<ToastItem> _items = new();
    private readonly List<StickerMesh> _settlingMeshes = new();
    private DispatcherTimer? _hitTimer;
    private int _zCounter = 100;
    private int _hoveredAnchor = -1;
    private int _winL, _winT, _winW, _winH;
    private static bool _blurShaderWarmed;

    private ShotToastWin(IntPtr hMon)
    {
        _hMon = hMon;
        _root = new Canvas
        {
            Background = null,
            ClipToBounds = true,
            SnapsToDevicePixels = false,
            UseLayoutRounding = false
        };
    }

    public static void WarmUpPool()
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null) return;
        if (!disp.CheckAccess()) { disp.BeginInvoke(WarmUpPool); return; }

        IntPtr primary = Win32.MonitorFromPoint(new Win32.POINT { X = 0, Y = 0 }, Win32.MONITOR_DEFAULTTONEAREST);
        if (primary == IntPtr.Zero || Hosts.ContainsKey(primary)) return;

        var host = new ShotToastWin(primary);
        host.EnsureHwnd();
        Hosts[primary] = host;
    }

    public static bool HasActiveItems
    {
        get
        {
            foreach (var h in Hosts.Values)
                if (h._items.Count > 0 || h._settlingMeshes.Count > 0) return true;
            return false;
        }
    }

    public static void TrimIdle()
    {
        var drop = new List<IntPtr>();
        foreach (var kv in Hosts)
        {
            if (kv.Value._items.Count == 0 && kv.Value._settlingMeshes.Count == 0)
            {
                // Actually dispose the cloaked HwndSource so WPF MIL drops its 32-48MB full-monitor D3D9 swapchain!
                kv.Value.DestroyHost();
                drop.Add(kv.Key);
            }
        }
        foreach (var k in drop)
            Hosts.Remove(k);
    }

    public static void ShutdownPool()
    {
        foreach (var h in Hosts.Values)
            h.DestroyHost();
        Hosts.Clear();
    }

    public static void DismissAllImmediate()
    {
        foreach (var h in Hosts.Values)
            h.ClearAllImmediate();
    }

    public static void SyncCaptureAffinity(bool exclude)
    {
        foreach (var h in Hosts.Values)
            if (h._hwnd != IntPtr.Zero)
                Win32.SetExcludeFromCapture(h._hwnd, exclude);
    }

    // Keep live preview cards stacked ABOVE active capture overlays without stealing focus (zero Z-fighting loops)
    public static void RaiseActiveHostsAbove(IntPtr overlayHwnd = default)
    {
        foreach (var h in Hosts.Values)
        {
            if ((h._items.Count == 0 && h._settlingMeshes.Count == 0) || h._hwnd == IntPtr.Zero) continue;
            if (overlayHwnd != IntPtr.Zero && IsAbove(h._hwnd, overlayHwnd)) continue;
            Win32.SetWindowPos(h._hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
    }

    private static bool IsAbove(IntPtr topCand, IntPtr lower)
    {
        // Walk from lower upward (GW_HWNDPREV); if we hit topCand, it's already above lower
        IntPtr cur = Win32.GetWindow(lower, Win32.GW_HWNDPREV);
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 64)
        {
            if (cur == topCand) return true;
            cur = Win32.GetWindow(cur, Win32.GW_HWNDPREV);
        }
        return false;
    }

    public static void CollectSnapInfo(HashSet<IntPtr> excludeHwnds, List<PxRect>? priorityLocalRects, int vx, int vy)
    {
        bool includeCards = !App.Inst.Config.ExcludeShotAnim;
        foreach (var h in Hosts.Values)
        {
            if (h._hwnd != IntPtr.Zero)
                excludeHwnds.Add(h._hwnd);

            if (!includeCards || priorityLocalRects == null) continue;
            for (int i = h._items.Count - 1; i >= 0; i--)
            {
                var it = h._items[i];
                if (!it.Landed || it.Closing) continue;
                var rc = new PxRect(it.PxL - vx, it.PxT - vy, Math.Max(0, it.PxR - it.PxL), Math.Max(0, it.PxB - it.PxT));
                if (!rc.Empty)
                    priorityLocalRects.Add(rc);
            }
        }
    }

    internal static unsafe ToastItem? ShowToastFromRaw(
        int mode, RawBuf raw, int srcW, int srcH, int srcStride,
        PxRect globalRc, string savedPath, bool expectSavedFile, bool keepFullBmp, NameFmt.CaptureMeta? meta = null)
    {
        if (mode is not (1 or 2) || globalRc.Empty) return null;

        var disp = Application.Current?.Dispatcher;
        if (disp == null) return null;

        if (disp.CheckAccess())
            return ShowRawCore(mode, raw, srcW, srcH, srcStride, globalRc, savedPath, expectSavedFile, keepFullBmp, meta);

        ToastItem? created = null;
        disp.Invoke(() => created = ShowRawCore(mode, raw, srcW, srcH, srcStride, globalRc, savedPath, expectSavedFile, keepFullBmp, meta));
        return created;
    }

    private static ToastItem? ShowRawCore(
        int mode, RawBuf raw, int srcW, int srcH, int srcStride,
        PxRect globalRc, string savedPath, bool expectSavedFile, bool keepFullBmp, NameFmt.CaptureMeta? meta)
    {
        var pt = new Win32.POINT
        {
            X = globalRc.X + globalRc.W / 2,
            Y = globalRc.Y + globalRc.H / 2
        };
        IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (!Win32.GetMonitorInfo(hMon, ref mi))
            return null;

        if (!Hosts.TryGetValue(hMon, out var host))
        {
            host = new ShotToastWin(hMon);
            Hosts[hMon] = host;
        }
        host.EnsureHwnd();
        var created = host.SpawnItemFromRaw(mode, raw, srcW, srcH, srcStride, globalRc, savedPath, expectSavedFile, keepFullBmp, mi);
        if (created != null) created.Meta = meta;
        return created;
    }

    private void DestroyHost()
    {
        _hitTimer?.Stop();
        foreach (var m in _settlingMeshes.ToArray())
            m.FinishOrAbortImmediate(revealSticker: true);
        _settlingMeshes.Clear();
        foreach (var it in _items)
            it.DwellTimer?.Stop();
        _items.Clear();
        _root.Children.Clear();

        if (_hwnd != IntPtr.Zero && _origWndProc != IntPtr.Zero)
            Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_WNDPROC, _origWndProc);
        try { _src?.Dispose(); } catch { }
        _src = null;
        _hwnd = IntPtr.Zero;
        _origWndProc = IntPtr.Zero;
        _subProcDel = null;
    }

    private void ClearAllImmediate()
    {
        _hitTimer?.Stop();
        _hoveredAnchor = -1;
        foreach (var m in _settlingMeshes.ToArray())
            m.FinishOrAbortImmediate(revealSticker: true);
        _settlingMeshes.Clear();
        foreach (var it in _items)
        {
            it.Closing = true;
            it.DwellTimer?.Stop();
            if (it.Card.IsMouseCaptured) it.Card.ReleaseMouseCapture();
            it.ReleaseVisualRefs();
        }
        _items.Clear();
        _root.Children.Clear();
        ParkHostIfEmpty();
    }

    private void EnsureHwnd()
    {
        if (_hwnd != IntPtr.Zero && _src is { IsDisposed: false }) return;

        // Start tiny (64x64 cloaked) so idle tray footprint pays ~0MB instead of a 32-48MB 4K D3D9 swapchain at boot
        int initX = 0, initY = 0, initW = 64, initH = 64;
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (_hMon != IntPtr.Zero && Win32.GetMonitorInfo(_hMon, ref mi))
        {
            initX = mi.rcMonitor.Left;
            initY = mi.rcMonitor.Top;
        }

        var p = new HwndSourceParameters("ScreenSlopToast")
        {
            PositionX = initX,
            PositionY = initY,
            Width = initW,
            Height = initH,
            WindowStyle = unchecked((int) Win32.WS_POPUP),
            ExtendedWindowStyle = (int) (Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT),
            UsesPerPixelOpacity = false,
            UsesPerPixelTransparency = false
        };

        _src = new HwndSource(p) { RootVisual = _root };
        _hwnd = _src.Handle;
        _winL = initX; _winT = initY; _winW = initW; _winH = initH;

        if (_src.CompositionTarget != null)
            _src.CompositionTarget.BackgroundColor = Colors.Transparent;
        _src.AddHook(ToastWndProc);

        _subProcDel = SubWndProc;
        _origWndProc = Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_subProcDel));

        long ex = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE).ToInt64();
        Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE,
            new IntPtr(ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT));
        Win32.SetLayeredWindowAttributes(_hwnd, 0, 255, Win32.LWA_ALPHA);

        int noBackdrop = Win32.DWMSBT_NONE;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref noBackdrop, sizeof(int));
        int noRound = Win32.DWMWCP_DONOTROUND;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(int));
        int noBorder = Win32.DWMWA_COLOR_NONE;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
        int ncDis = Win32.DWMNCRP_DISABLED;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_NCRENDERING_POLICY, ref ncDis, sizeof(int));

        var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        Win32.DwmExtendFrameIntoClientArea(_hwnd, ref margins);

        Win32.SetExcludeFromCapture(_hwnd, App.Inst.Config.ExcludeShotAnim);
        Win32.SetCloak(_hwnd, true);
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, initX, initY, initW, initH,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);

        double ws = HostScale(1.0);
        _root.Width = initW / ws;
        _root.Height = initH / ws;

        // Pre-compile WPF's D3D9 BlurEffect & BrightenEffect HLSL pixel shaders once while cloaked (0ms stall on first shot)
        if (!_blurShaderWarmed)
        {
            _blurShaderWarmed = true;
            var dummyHost = new Border
            {
                Width = 16, Height = 16,
                Opacity = 0.01,
                IsHitTestVisible = false,
                Effect = new BrightenEffect { Amount = 0.5 },
                Child = new Rectangle
                {
                    Width = 16, Height = 16,
                    Fill = Brushes.White,
                    Effect = new BlurEffect { Radius = 8, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance }
                }
            };
            _root.Children.Add(dummyHost);
            Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                _root.Children.Remove(dummyHost);
                if (_items.Count == 0 && _settlingMeshes.Count == 0 && _hwnd != IntPtr.Zero && _winW <= 64 && _winH <= 64)
                    Win32.SetWindowPos(_hwnd, IntPtr.Zero, _winL, _winT, 64, 64,
                        Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_HIDEWINDOW);
            }));
        }
    }

    private unsafe IntPtr SubWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr res = Win32.CallWindowProcW(_origWndProc, hwnd, msg, wParam, lParam);
        if (msg == Win32.WM_STYLECHANGING && wParam.ToInt64() == Win32.GWL_EXSTYLE && lParam != IntPtr.Zero)
        {
            var ss = (Win32.STYLESTRUCT*) lParam;
            ss->styleNew |= (uint) Win32.WS_EX_LAYERED;
        }
        return res;
    }

    private IntPtr ToastWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_NCCALCSIZE && wParam != IntPtr.Zero)
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(Win32.MA_NOACTIVATE);
        }
        if (msg == Win32.WM_DPICHANGED)
        {
            handled = true;
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    private void SetPassThrough(bool pass)
    {
        if (_hwnd == IntPtr.Zero) return;
        long ex = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE).ToInt64();
        long want = ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED;
        want = pass ? (want | Win32.WS_EX_TRANSPARENT) : (want & ~Win32.WS_EX_TRANSPARENT);
        if (want != ex)
        {
            bool addedLayered = (ex & Win32.WS_EX_LAYERED) == 0;
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, new IntPtr(want));
            if (addedLayered)
                Win32.SetLayeredWindowAttributes(_hwnd, 0, 255, Win32.LWA_ALPHA);
        }
    }

    private double HostScale(double fallback)
    {
        double sx = _src?.CompositionTarget?.TransformToDevice.M11 ?? 0;
        return sx > 0 ? sx : fallback;
    }

    private void EnsureHostActiveOnMonitor(Win32.MONITORINFO mi, double monScale, out double ws, out double u)
    {
        int wL = mi.rcMonitor.Left;
        int wT = mi.rcMonitor.Top;
        int wW = Math.Max(1, mi.rcMonitor.W);
        int wH = Math.Max(1, mi.rcMonitor.H);

        bool wasEmpty = _items.Count == 0 && _settlingMeshes.Count == 0;
        if (wasEmpty)
        {
            Win32.SetCloak(_hwnd, true);
            SetPassThrough(true);
        }

        if (_winL != wL || _winT != wT || _winW != wW || _winH != wH)
        {
            _winL = wL; _winT = wT; _winW = wW; _winH = wH;
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, wL, wT, wW, wH,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        }
        else
        {
            // Raise above newly spawned windows without resizing swapchain or stealing focus
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        }

        ws = HostScale(monScale);
        u = monScale / ws;
        _root.Width = wW / ws;
        _root.Height = wH / ws;
    }

    private void RemoveItemImmediate(ToastItem item)
    {
        item.Closing = true;
        item.DwellTimer?.Stop();
        if (item.Card.IsMouseCaptured)
            item.Card.ReleaseMouseCapture();
        _items.Remove(item);
        _root.Children.Remove(item.Card);
        item.ReleaseVisualRefs();
        PollCursorHit();
        ParkHostIfEmpty();
        App.TryInst?.NotifyActivity();
    }

    private void ParkHostIfEmpty()
    {
        if (_items.Count > 0 || _settlingMeshes.Count > 0) return;
        _hitTimer?.Stop();
        _hoveredAnchor = -1;
        _zCounter = 100;
        if (_hwnd != IntPtr.Zero)
        {
            SetPassThrough(true);
            Win32.SetCloak(_hwnd, true);
            // Keep cloaked HWND shown so D3D9 4K swapchain stays resident (zero CPU/GPU when _root is empty, zero recreate stutter on next shot)
        }
    }
}
