using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenSlop;

internal sealed class ToastItem
{
    internal readonly ShotToastWin Host;
    internal readonly int Mode;   // 1 = iOS, 2 = Photo
    internal readonly int Anchor; // 0=BL, 1=BR, 2=TL, 3=TR, 4=BC, 5=TC
    internal BitmapSource? Bmp;
    internal readonly PxRect GlobalSrc;
    internal NameFmt.CaptureMeta? Meta;

    internal string SavedPath;
    internal string TempPath = "";
    internal Task<string>? SaveTask;
    internal Task<BitmapSource>? ThumbTask;

    internal readonly FrameworkElement Card;
    internal DependencyObject? ScaleTargetA;
    internal DependencyObject? ScaleTargetB;
    internal Image? ImgVisual;
    internal BitmapSource? GpuThumb;
    internal int InnerPxW, InnerPxH, PadPx;
    internal Rectangle? WhiteVeil;
    internal SolidColorBrush? OuterBorderBrush;
    internal BlurEffect? BlurFx;
    internal double StartBlurRadius;

    internal readonly ScaleTransform AnimSc = new(1, 1);
    internal readonly ScaleTransform DeckSc = new(1, 1);
    internal readonly TranslateTransform AnimTr = new();
    internal readonly TranslateTransform DeckTr = new();

    internal double BaseX, BaseY, CardW, CardH, EffW, EffH, UnitScale;
    internal int PxL, PxT, PxR, PxB;
    internal DispatcherTimer? DwellTimer;
    internal bool Landed;
    internal bool Closing;
    internal bool DraggingSwipe;
    internal Point SwipeDown;

    internal ToastItem(ShotToastWin host, int mode, int anchor, BitmapSource? bmp, PxRect globalSrc, string savedPath, FrameworkElement card)
    {
        Host = host;
        Mode = mode;
        Anchor = anchor;
        Bmp = bmp;
        GlobalSrc = globalSrc;
        SavedPath = savedPath;
        Card = card;
    }

    public void BindSaveTask(Task<string> task)
    {
        SaveTask = task;
        _ = WatchAsync(task);
    }

    private async Task WatchAsync(Task<string> task)
    {
        try
        {
            string res = await task;
            if (!string.IsNullOrEmpty(res))
                SavedPath = res;
        }
        catch { }
    }

    internal void ReleaseVisualRefs()
    {
        Card.BeginAnimation(UIElement.OpacityProperty, null);
        AnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        AnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        AnimTr.BeginAnimation(TranslateTransform.XProperty, null);
        AnimTr.BeginAnimation(TranslateTransform.YProperty, null);
        DeckSc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DeckSc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        DeckTr.BeginAnimation(TranslateTransform.XProperty, null);
        DeckTr.BeginAnimation(TranslateTransform.YProperty, null);
        WhiteVeil?.BeginAnimation(UIElement.OpacityProperty, null);
        OuterBorderBrush?.BeginAnimation(Brush.OpacityProperty, null);
        BlurFx?.BeginAnimation(BlurEffect.RadiusProperty, null);

        Card.CacheMode = null;
        if (ImgVisual != null)
        {
            ImgVisual.Effect = null;
            ImgVisual.Source = null;
        }
        if (ScaleTargetA is ImageBrush ib)
            ib.ImageSource = null;

        Bmp = null;
        GpuThumb = null;
        ThumbTask = null;
        SaveTask = null;
    }
}

internal sealed class ShotToastWin
{
    private static readonly Dictionary<IntPtr, ShotToastWin> Hosts = new();

    private readonly IntPtr _hMon;
    private HwndSource? _src;
    private IntPtr _hwnd;
    private IntPtr _origWndProc;
    private Win32.WndProcDelegate? _subProcDel;

    private readonly Canvas _root;
    private readonly List<ToastItem> _items = new();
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
            SnapsToDevicePixels = true,
            UseLayoutRounding = true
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
                if (h._items.Count > 0) return true;
            return false;
        }
    }

    public static void TrimIdle()
    {
        var drop = new List<IntPtr>();
        foreach (var kv in Hosts)
        {
            if (kv.Value._items.Count == 0)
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
            if (h._items.Count == 0 || h._hwnd == IntPtr.Zero) continue;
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

    public static void RefreshActiveTooltips()
    {
        string tip = ResolveClickTooltip();
        foreach (var h in Hosts.Values)
        {
            foreach (var it in h._items)
                it.Card.ToolTip = tip;
        }
    }

    private static string ResolveClickTooltip()
    {
        int act = Math.Clamp(App.TryInst?.Config.PreviewClickAction ?? 1, 0, 3);
        return act switch
        {
            0 => L.S("左键使用默认查看器打开 / 右键关闭", "Left-click: Open in default viewer / Right-click: Dismiss"),
            2 => L.S("左键在文件夹中显示 / 右键关闭", "Left-click: Show in folder / Right-click: Dismiss"),
            3 => L.S("左键使用外置编辑器打开 / 右键关闭", "Left-click: Open in external editor / Right-click: Dismiss"),
            _ => L.S("左键使用内置编辑器打开 / 右键关闭", "Left-click: Edit in built-in editor / Right-click: Dismiss")
        };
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

        // Pre-compile WPF's D3D9 BlurEffect HLSL pixel shader once while cloaked (0ms stall when iOS card lands)
        if (!_blurShaderWarmed)
        {
            _blurShaderWarmed = true;
            var dummy = new Rectangle
            {
                Width = 16, Height = 16,
                Fill = Brushes.White,
                Opacity = 0.01,
                IsHitTestVisible = false,
                Effect = new BlurEffect { Radius = 8, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance }
            };
            _root.Children.Add(dummy);
            Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                _root.Children.Remove(dummy);
                if (_items.Count == 0 && _hwnd != IntPtr.Zero && _winW <= 64 && _winH <= 64)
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

        bool wasEmpty = _items.Count == 0;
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

    private unsafe ToastItem SpawnItemFromRaw(
        int mode, RawBuf raw, int srcW, int srcH, int srcStride,
        PxRect globalSrc, string savedPath, bool expectSavedFile, bool keepFullBmp, Win32.MONITORINFO mi)
    {
        double monScale = 1.0;
        if (Win32.GetDpiForMonitor(_hMon, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            monScale = dpiX / 96.0;

        bool wasEmpty = _items.Count == 0;
        EnsureHostActiveOnMonitor(mi, monScale, out double ws, out double u);

        var cfg = App.Inst.Config;
        if (cfg.ClampPreviewSizes(out int maxPreviewPx))
        {
            cfg.Save();
            App.TryInst?.MainWin?.Dispatcher.BeginInvoke(() => App.TryInst.MainWin.OnDisplayMetricsChanged());
        }
        int minPreviewPx = Math.Min(Cfg.MinPreviewPx, maxPreviewPx);
        int anchor = Math.Clamp(mode == 1 ? cfg.IosPos : cfg.PhotoPos, 0, 5);
        int longEdgePx = Math.Clamp(mode == 1 ? cfg.IosSize : cfg.PhotoSize, minPreviewPx, maxPreviewPx);

        double safeScale = Math.Max(0.5, monScale);
        double outerLongLocal = Math.Max(mode == 1 ? 61.0 : 52.0, longEdgePx / safeScale);
        double frameLocal = mode == 1 ? 9.0 : 0.0;
        double imgLongLocal = Math.Max(52.0, outerLongLocal - frameLocal);

        double realAspect = srcW / (double) Math.Max(1, srcH);
        double cardAspect = Math.Clamp(realAspect, 0.30, 3.6);
        double imgW, imgH;
        if (cardAspect >= 1.0)
        {
            imgW = imgLongLocal;
            imgH = Math.Max(28.0, Math.Round(imgLongLocal / cardAspect, 1));
        }
        else
        {
            imgH = imgLongLocal;
            imgW = Math.Max(28.0, Math.Round(imgLongLocal * cardAspect, 1));
        }

        bool hasFile = expectSavedFile || (!string.IsNullOrEmpty(savedPath) && File.Exists(savedPath));
        int innerPxW = Math.Max(16, (int) Math.Round(imgW * safeScale));
        int innerPxH = Math.Max(16, (int) Math.Round(imgH * safeScale));
        int padPx = mode == 1 ? Math.Max(16, (int) Math.Ceiling(30.0 * safeScale)) : 0;

        // Derive DIP sizes back from exact integer pixel dims so Image Stretch.Fill is 1:1 with zero rounding distortion
        imgW = innerPxW / safeScale;
        imgH = innerPxH / safeScale;
        double iosPad = padPx / safeScale;

        // Only allocate a 16-33MB full-res BitmapSource if the toast actually needs unsaved / lossless-edit pixels on click
        BitmapSource? fullBmp = null;
        if (keepFullBmp)
        {
            fullBmp = BitmapSource.Create(srcW, srcH, 96, 96, PixelFormats.Pbgra32, null, raw.Handle, srcH * srcStride, srcStride);
            fullBmp.Freeze();
        }

        BitmapSource? immediateGpuBmp = null;
        if (mode == 2)
            immediateGpuBmp = BuildMirrorPaddedThumbFromPtr(raw.Ptr, srcW, srcH, srcStride, innerPxW, innerPxH, padPx: 0);

        var cardElem = BuildCardVisual(mode, immediateGpuBmp, imgW, imgH, iosPad, hasFile,
            out var targetA, out var targetB, out var imgVis, out var veil, out var borderBr, out var blurFx, out double startBlur);

        double cardW = mode == 1 ? imgW + 9 : imgW;
        double cardH = mode == 1 ? imgH + 9 : imgH;
        cardElem.Width = cardW;
        cardElem.Height = cardH;
        cardElem.LayoutTransform = new ScaleTransform(u, u);
        cardElem.RenderTransformOrigin = new Point(0.5, 0.5);

        double cacheScale = Math.Clamp(1024.0 / Math.Max(1.0, Math.Max(cardW, cardH) * u), 1.0, 2.0);
        cardElem.CacheMode = new BitmapCache(cacheScale);

        var item = new ToastItem(this, mode, anchor, fullBmp, globalSrc, savedPath, cardElem)
        {
            ScaleTargetA = targetA,
            ScaleTargetB = targetB,
            ImgVisual = imgVis,
            GpuThumb = immediateGpuBmp,
            InnerPxW = innerPxW,
            InnerPxH = innerPxH,
            PadPx = padPx,
            WhiteVeil = veil,
            OuterBorderBrush = borderBr,
            BlurFx = blurFx,
            StartBlurRadius = startBlur,
            CardW = cardW,
            CardH = cardH,
            EffW = cardW * u,
            EffH = cardH * u,
            UnitScale = u
        };

        if (mode == 1)
        {
            // Ref-count RawBuf so background downsampler reads straight from VirtualAlloc with ZERO 16MB BitmapSource copy!
            var pinnedRaw = raw.AddRef();
            var thumbTask = Task.Run(() =>
            {
                try
                {
                    return BuildMirrorPaddedThumbFromPtr(pinnedRaw.Ptr, srcW, srcH, srcStride, innerPxW, innerPxH, padPx);
                }
                finally
                {
                    pinnedRaw.Dispose();
                }
            });
            item.ThumbTask = thumbTask;
            _ = thumbTask.ContinueWith(t =>
            {
                if (t.Status != TaskStatus.RanToCompletion) return;
                var thumb = t.Result;
                Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    if (item.Closing) return;
                    item.GpuThumb = thumb;
                    if (item.ImgVisual != null)
                        item.ImgVisual.Source = thumb;
                }));
            }, TaskScheduler.Default);
        }

        var tg = new TransformGroup();
        tg.Children.Add(item.AnimSc);
        tg.Children.Add(item.DeckSc);
        tg.Children.Add(item.AnimTr);
        tg.Children.Add(item.DeckTr);
        cardElem.RenderTransform = tg;

        cardElem.MouseLeftButtonDown += (_, e) => OnItemLeftDown(item, e);
        cardElem.MouseMove += (_, e) => OnItemMouseMove(item, e);
        cardElem.MouseLeftButtonUp += (_, e) => OnItemLeftUp(item, e);
        cardElem.MouseRightButtonUp += (_, e) => { e.Handled = true; BeginDismissItem(item, fast: true); };

        ComputeAnchorPos(anchor, mi, ws, u, item.EffW, item.EffH, out double baseX, out double baseY);
        item.BaseX = baseX;
        item.BaseY = baseY;
        Canvas.SetLeft(cardElem, baseX);
        Canvas.SetTop(cardElem, baseY);
        Panel.SetZIndex(cardElem, ++_zCounter);

        _items.Add(item);
        _root.Children.Add(cardElem);

        // Nudge older cards at the same anchor into a subtle layered deck peek
        RestackAnchor(anchor);

        if (mode == 1)
            StartIosAnim(item, mi, ws, wasEmpty);
        else
            StartPhotoAnim(item, u, wasEmpty);

        return item;
    }

    private static void ComputeAnchorPos(int anchor, Win32.MONITORINFO mi, double ws, double u, double effW, double effH, out double x, out double y)
    {
        double wL = (mi.rcWork.Left - mi.rcMonitor.Left) / ws;
        double wT = (mi.rcWork.Top - mi.rcMonitor.Top) / ws;
        double wR = (mi.rcWork.Right - mi.rcMonitor.Left) / ws;
        double wB = (mi.rcWork.Bottom - mi.rcMonitor.Top) / ws;
        double pad = 20.0 * u;

        x = anchor switch
        {
            1 or 3 => wR - effW - pad,
            4 or 5 => wL + (wR - wL - effW) * 0.5,
            _ => wL + pad
        };

        y = anchor switch
        {
            2 or 3 or 5 => wT + pad,
            _ => wB - effH - pad
        };
    }

    private static FrameworkElement BuildCardVisual(
        int mode, BitmapSource? gpuBmp, double imgW, double imgH, double iosPad, bool hasFile,
        out DependencyObject? targetA, out DependencyObject? targetB,
        out Image? imgVis, out Rectangle? veil, out SolidColorBrush? borderBr,
        out BlurEffect? blurFx, out double startBlur)
    {
        _ = hasFile;
        string tip = ResolveClickTooltip();

        imgVis = null;
        veil = null;
        borderBr = null;
        blurFx = null;
        startBlur = 0;

        if (mode == 1)
        {
            startBlur = Math.Clamp(Math.Min(imgW, imgH) * 0.19, 13.0, 28.0);

            // Plain hardware Image backed by pre-mirror-padded single-tile thumbnail (NO ImageBrush TileMode.FlipXY CPU fallback!)
            var img = new Image
            {
                Width = imgW + iosPad * 2.0,
                Height = imgH + iosPad * 2.0,
                Stretch = Stretch.Fill,
                Visibility = Visibility.Collapsed, // completely covered by WhiteVeil during 4K shrink -> zero early texture work
                SnapsToDevicePixels = true
            };
            Canvas.SetLeft(img, -iosPad);
            Canvas.SetTop(img, -iosPad);
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);

            var whiteVeil = new Rectangle
            {
                Width = imgW + 2.0,
                Height = imgH + 2.0,
                Fill = Brushes.White,
                Opacity = 1.0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(whiteVeil, -1.0);
            Canvas.SetTop(whiteVeil, -1.0);

            var innerHost = new Canvas
            {
                Width = imgW,
                Height = imgH,
                Clip = new RectangleGeometry(new Rect(0, 0, imgW, imgH), 6, 6),
                SnapsToDevicePixels = true
            };
            innerHost.Children.Add(img);
            innerHost.Children.Add(whiteVeil);

            var bdrBrush = new SolidColorBrush(Color.FromArgb(98, 0, 0, 0)) { Opacity = 0.0 };
            blurFx = new BlurEffect
            {
                Radius = startBlur,
                KernelType = KernelType.Gaussian,
                RenderingBias = RenderingBias.Performance
            };

            targetA = img;
            targetB = null;
            imgVis = img;
            veil = whiteVeil;
            borderBr = bdrBrush;

            return new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(252, 252, 254)),
                BorderBrush = bdrBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(3.5),
                Cursor = Cursors.Hand,
                ToolTip = tip,
                Child = innerHost
            };
        }
        else
        {
            var ib = new ImageBrush(gpuBmp) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(ib, BitmapScalingMode.Linear);

            // Minimal straight Photo card: pure rounded image + 1px translucent hairline overlay so dark shots don't vanish on dark desktops
            var imgRect = new Rectangle
            {
                RadiusX = 5,
                RadiusY = 5,
                Fill = ib,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(imgRect, BitmapScalingMode.Linear);
            targetA = ib;
            targetB = imgRect;

            var hairline = new Border
            {
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(76, 140, 148, 160)),
                IsHitTestVisible = false
            };

            var host = new Grid
            {
                Cursor = Cursors.Hand,
                ToolTip = tip,
                SnapsToDevicePixels = true
            };
            host.Children.Add(imgRect);
            host.Children.Add(hairline);
            return host;
        }
    }

    // Area-averaged downsampler + mirror gutter baker straight from unmanaged RawBuf (zero ArrayPool / zero 16MB copy!)
    private static unsafe BitmapSource BuildMirrorPaddedThumbFromPtr(byte* sp, int srcW, int srcH, int srcStride, int innerW, int innerH, int padPx)
    {
        srcW = Math.Max(1, srcW);
        srcH = Math.Max(1, srcH);

        int outW = innerW + padPx * 2;
        int outH = innerH + padPx * 2;
        int outStride = outW * 4;
        byte[] dst = new byte[outH * outStride];

        fixed (byte* pDst = dst)
        {
            byte* dp = pDst;
            // Strictly isotropic UniformToFill (stepX == stepY): mathematically impossible to stretch ultra-wide/tall shots!
            double step = Math.Min(srcW / (double) innerW, srcH / (double) innerH);
            double visSrcW = innerW * step;
            double visSrcH = innerH * step;
            double srcOffX = Math.Max(0.0, (srcW - visSrcW) * 0.5);
            double srcOffY = srcH > srcW * 2.5 ? 0.0 : Math.Max(0.0, (srcH - visSrcH) * 0.5);
            int taps = Math.Clamp((int) Math.Ceiling(step * 0.5), 1, 4);
            int tapCount = taps * taps;
            double subStep = step / taps;

            Parallel.For(0, innerH, y =>
            {
                uint* dRow = (uint*) (dp + (long) (y + padPx) * outStride) + padPx;
                double y0 = srcOffY + y * step;

                for (int x = 0; x < innerW; x++)
                {
                    double x0 = srcOffX + x * step;
                    int sb = 0, sg = 0, sr = 0;

                    for (int ty = 0; ty < taps; ty++)
                    {
                        int sy = Math.Clamp((int) (y0 + (ty + 0.5) * subStep), 0, srcH - 1);
                        byte* sRow = sp + (long) sy * srcStride;
                        for (int tx = 0; tx < taps; tx++)
                        {
                            int sx = Math.Clamp((int) (x0 + (tx + 0.5) * subStep), 0, srcW - 1);
                            int o = sx << 2;
                            sb += sRow[o];
                            sg += sRow[o + 1];
                            sr += sRow[o + 2];
                        }
                    }

                    dRow[x] = 0xFF000000u |
                              ((uint) ((sr + (tapCount >> 1)) / tapCount) << 16) |
                              ((uint) ((sg + (tapCount >> 1)) / tapCount) << 8) |
                              (uint) ((sb + (tapCount >> 1)) / tapCount);
                }
            });

            if (padPx > 0)
            {
                for (int y = padPx; y < padPx + innerH; y++)
                {
                    uint* row = (uint*) (dp + (long) y * outStride);
                    for (int p = 0; p < padPx; p++)
                    {
                        int ml = Math.Min(innerW - 1, padPx - 1 - p);
                        int mr = Math.Max(0, innerW - 1 - p);
                        row[p] = row[padPx + ml];
                        row[padPx + innerW + p] = row[padPx + mr];
                    }
                }

                for (int p = 0; p < padPx; p++)
                {
                    int mt = padPx + Math.Min(innerH - 1, padPx - 1 - p);
                    int mb = padPx + Math.Max(0, innerH - 1 - p);
                    Buffer.MemoryCopy(dp + (long) mt * outStride, dp + (long) p * outStride, outStride, outStride);
                    Buffer.MemoryCopy(dp + (long) mb * outStride, dp + (long) (padPx + innerH + p) * outStride, outStride, outStride);
                }
            }
        }

        var wb = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Pbgra32, null, dst, outStride);
        wb.Freeze();
        return wb;
    }

    private void StartIosAnim(ToastItem item, Win32.MONITORINFO mi, double ws, bool wasEmpty)
    {
        double monW = Math.Max(16, mi.rcMonitor.W / ws);
        double monH = Math.Max(16, mi.rcMonitor.H / ws);
        double srcX = (item.GlobalSrc.X - mi.rcMonitor.Left) / ws;
        double srcY = (item.GlobalSrc.Y - mi.rcMonitor.Top) / ws;
        double srcW = Math.Clamp(item.GlobalSrc.W / ws, 16, monW);
        double srcH = Math.Clamp(item.GlobalSrc.H / ws, 16, monH);

        double startCx = Math.Clamp(srcX + srcW * 0.5, 0, monW);
        double startCy = Math.Clamp(srcY + srcH * 0.5, 0, monH);
        double endCx = item.BaseX + item.EffW * 0.5;
        double endCy = item.BaseY + item.EffH * 0.5;

        double startSx = srcW / Math.Max(1, item.EffW);
        double startSy = srcH / Math.Max(1, item.EffH);

        item.AnimSc.ScaleX = startSx;
        item.AnimSc.ScaleY = startSy;
        item.AnimTr.X = startCx - endCx;
        item.AnimTr.Y = startCy - endCy;

        if (wasEmpty)
        {
            _root.UpdateLayout();
            Win32.SetCloak(_hwnd, false);
        }

        var flyDelay = TimeSpan.FromMilliseconds(16);
        var flyDur = TimeSpan.FromMilliseconds(600);
        var shrinkTotal = TimeSpan.FromMilliseconds(616);
        var emphDecel = Md3DecelEase.Shared;

        item.AnimSc.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startSx, 1.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel });
        item.AnimSc.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(startSy, 1.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel });
        item.AnimTr.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(startCx - endCx, 0.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel });
        var flyY = new DoubleAnimation(startCy - endCy, 0.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel };
        flyY.Completed += (_, _) => OnItemLanded(item, 2900, promoteHighQualityNow: false);
        item.AnimTr.BeginAnimation(TranslateTransform.YProperty, flyY);

        item.OuterBorderBrush?.BeginAnimation(Brush.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(420))
            {
                BeginTime = TimeSpan.FromMilliseconds(140),
                EasingFunction = emphDecel
            });

        // Keep flash bright white all the way until shrunk to 1.0x target size (pure single-quad GPU BitmapCache during 4K shrink),
        // then drop cache, reveal the tiny pre-mirror-padded GPU thumbnail, and recover brightness + Gaussian de-blur.
        if (item.WhiteVeil != null)
        {
            var holdWhite = new DoubleAnimation(1.0, 0.96, shrinkTotal);
            holdWhite.Completed += (_, _) =>
            {
                if (item.Closing) return;

                item.Card.CacheMode = null;

                if (item.ImgVisual != null)
                {
                    if (item.ImgVisual.Source == null && item.ThumbTask != null)
                    {
                        try
                        {
                            item.GpuThumb ??= item.ThumbTask.GetAwaiter().GetResult();
                            item.ImgVisual.Source = item.GpuThumb;
                        }
                        catch { }
                    }
                    item.ImgVisual.Visibility = Visibility.Visible;
                }

                if (item.ImgVisual != null && item.BlurFx != null)
                {
                    item.ImgVisual.Effect = item.BlurFx;
                    var deblur = new DoubleAnimation(item.StartBlurRadius, 0.0, TimeSpan.FromMilliseconds(680))
                    {
                        EasingFunction = emphDecel
                    };
                    deblur.Completed += (_, _) =>
                    {
                        if (item.ImgVisual != null)
                            item.ImgVisual.Effect = null;
                        if (!item.Closing)
                            PromoteHighQualityScaling(item);
                    };
                    item.BlurFx.BeginAnimation(BlurEffect.RadiusProperty, deblur);
                }

                var fadeWhite = new DoubleAnimation(0.96, 0.0, TimeSpan.FromMilliseconds(630))
                {
                    EasingFunction = emphDecel
                };
                fadeWhite.Completed += (_, _) =>
                {
                    if (item.WhiteVeil != null)
                        item.WhiteVeil.Visibility = Visibility.Collapsed;
                };
                item.WhiteVeil.BeginAnimation(UIElement.OpacityProperty, fadeWhite);
            };
            item.WhiteVeil.BeginAnimation(UIElement.OpacityProperty, holdWhite);
        }
    }

    private void StartPhotoAnim(ToastItem item, double u, bool wasEmpty)
    {
        bool fromTop = item.Anchor is 2 or 3 or 5;
        double startY = (fromTop ? -22.0 : 22.0) * u;

        item.Card.Opacity = 0.0;
        item.AnimSc.ScaleX = 0.93;
        item.AnimSc.ScaleY = 0.93;
        item.AnimTr.Y = startY;

        if (wasEmpty)
        {
            _root.UpdateLayout();
            Win32.SetCloak(_hwnd, false);
        }

        var dur = TimeSpan.FromMilliseconds(320);
        var ease = Md3DecelEase.Shared;

        item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        item.AnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
        item.AnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
        var popY = new DoubleAnimation(startY, 0.0, dur) { EasingFunction = ease };
        popY.Completed += (_, _) => OnItemLanded(item, 2500);
        item.AnimTr.BeginAnimation(TranslateTransform.YProperty, popY);
    }

    private void RestackAnchor(int anchor)
    {
        // Order alive cards at this anchor from newest (depth 0) to oldest (depth 1, 2, ...)
        int depth = 0;
        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(210);

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            if (it.Closing || it.Anchor != anchor) continue;

            int vis = Math.Min(depth, 3);
            double u = it.UnitScale;

            double dx = anchor switch
            {
                0 or 2 => 6.0 * vis * u,
                1 or 3 => -6.0 * vis * u,
                _ => 0.0
            };
            double dy = anchor switch
            {
                2 or 3 or 5 => 6.0 * vis * u,
                _ => -6.0 * vis * u
            };
            double sc = 1.0 - 0.025 * vis;

            if (vis == 0 && !it.Landed)
            {
                it.DeckTr.X = 0;
                it.DeckTr.Y = 0;
                it.DeckSc.ScaleX = 1.0;
                it.DeckSc.ScaleY = 1.0;
            }
            else
            {
                it.DeckSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(sc, dur) { EasingFunction = ease });
                it.DeckSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(sc, dur) { EasingFunction = ease });
                it.DeckTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, dur) { EasingFunction = ease });
                var animDy = new DoubleAnimation(dy, dur) { EasingFunction = ease };
                var captured = it;
                animDy.Completed += (_, _) => { if (captured.Landed && !captured.Closing) UpdateItemScreenBounds(captured); };
                it.DeckTr.BeginAnimation(TranslateTransform.YProperty, animDy);
            }

            depth++;
        }
    }

    private static void PromoteHighQualityScaling(ToastItem item)
    {
        if (item.ScaleTargetA != null)
            RenderOptions.SetBitmapScalingMode(item.ScaleTargetA, BitmapScalingMode.HighQuality);
        if (item.ScaleTargetB != null)
            RenderOptions.SetBitmapScalingMode(item.ScaleTargetB, BitmapScalingMode.HighQuality);
    }

    private void OnItemLanded(ToastItem item, int dwellMs, bool promoteHighQualityNow = true)
    {
        if (item.Closing) return;
        item.Landed = true;

        if (item.Mode != 1)
            item.Card.CacheMode = null;

        if (promoteHighQualityNow)
            PromoteHighQualityScaling(item);

        UpdateItemScreenBounds(item);
        EnsureHitTimerRunning();
        PollCursorHit();
        ArmItemDwell(item, dwellMs);
    }

    private void EnsureHitTimerRunning()
    {
        if (_hitTimer == null)
        {
            _hitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _hitTimer.Tick += (_, _) => PollCursorHit();
        }
        if (!_hitTimer.IsEnabled)
            _hitTimer.Start();
    }

    private void UpdateItemScreenBounds(ToastItem item)
    {
        if (PresentationSource.FromVisual(item.Card) == null) return;
        double w = item.Card.ActualWidth > 0 ? item.Card.ActualWidth : item.CardW;
        double h = item.Card.ActualHeight > 0 ? item.Card.ActualHeight : item.CardH;

        Point p0 = item.Card.PointToScreen(new Point(0, 0));
        Point p1 = item.Card.PointToScreen(new Point(w, 0));
        Point p2 = item.Card.PointToScreen(new Point(w, h));
        Point p3 = item.Card.PointToScreen(new Point(0, h));

        item.PxL = (int) Math.Floor(Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X)));
        item.PxT = (int) Math.Floor(Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y)));
        item.PxR = (int) Math.Ceiling(Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X)));
        item.PxB = (int) Math.Ceiling(Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y)));
    }

    private void PollCursorHit()
    {
        if (_hwnd == IntPtr.Zero || _items.Count == 0 || App.TryInst?.TopOverlay != null)
        {
            SetPassThrough(true);
            return;
        }

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].DraggingSwipe && !_items[i].Closing)
            {
                SetPassThrough(false);
                return;
            }
        }

        if (!Win32.GetCursorPos(out var pt)) return;

        ToastItem? hitItem = null;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            if (!it.Landed || it.Closing) continue;
            if (pt.X >= it.PxL && pt.X <= it.PxR && pt.Y >= it.PxT && pt.Y <= it.PxB)
            {
                hitItem = it;
                break;
            }
        }

        SetPassThrough(hitItem == null);

        int newHovAnchor = hitItem?.Anchor ?? -1;
        if (newHovAnchor != _hoveredAnchor)
        {
            int prevAnchor = _hoveredAnchor;
            _hoveredAnchor = newHovAnchor;

            if (newHovAnchor >= 0)
            {
                foreach (var it in _items)
                {
                    if (!it.Closing && it.Anchor == newHovAnchor)
                        it.DwellTimer?.Stop();
                }
            }

            if (prevAnchor >= 0)
            {
                int stagger = 0;
                for (int i = _items.Count - 1; i >= 0; i--)
                {
                    var it = _items[i];
                    if (it.Landed && !it.Closing && it.Anchor == prevAnchor)
                    {
                        ArmItemDwell(it, 1400 + stagger * 320);
                        stagger++;
                    }
                }
            }
        }
    }

    private void ArmItemDwell(ToastItem item, int ms)
    {
        item.DwellTimer?.Stop();
        item.DwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        item.DwellTimer.Tick += (_, _) =>
        {
            item.DwellTimer?.Stop();
            if (_hoveredAnchor != item.Anchor && !item.DraggingSwipe && !item.Closing)
                BeginDismissItem(item, fast: false);
        };
        if (_hoveredAnchor != item.Anchor)
            item.DwellTimer.Start();
    }

    private void OnItemLeftDown(ToastItem item, MouseButtonEventArgs e)
    {
        if (item.Closing) return;
        item.SwipeDown = e.GetPosition(_root);
        item.DraggingSwipe = true;
        item.Card.CaptureMouse();
        e.Handled = true;
    }

    private void OnItemMouseMove(ToastItem item, MouseEventArgs e)
    {
        if (!item.DraggingSwipe || item.Closing || item.Mode != 1) return;
        Point cur = e.GetPosition(_root);
        double dx = cur.X - item.SwipeDown.X;

        bool rightSide = item.Anchor is 1 or 3;
        bool centerSide = item.Anchor is 4 or 5;
        if ((rightSide && dx > 0) || (!rightSide && dx < 0) || centerSide)
        {
            item.AnimTr.BeginAnimation(TranslateTransform.XProperty, null);
            item.AnimTr.X = dx;
        }
    }

    private async void OnItemLeftUp(ToastItem item, MouseButtonEventArgs e)
    {
        if (!item.DraggingSwipe) return;
        item.DraggingSwipe = false;
        if (item.Card.IsMouseCaptured)
            item.Card.ReleaseMouseCapture();

        Point cur = e.GetPosition(_root);
        double dx = cur.X - item.SwipeDown.X;
        double dy = cur.Y - item.SwipeDown.Y;

        if (item.Mode == 1)
        {
            bool rightSide = item.Anchor is 1 or 3;
            bool centerSide = item.Anchor is 4 or 5;
            bool swiped = (rightSide && dx > 32) || (!rightSide && !centerSide && dx < -32) || (centerSide && Math.Abs(dx) > 36);
            if (swiped)
            {
                BeginDismissItem(item, fast: true, swipeDirX: Math.Sign(dx));
                e.Handled = true;
                return;
            }
        }

        if (Math.Abs(dx) < 10 && Math.Abs(dy) < 10)
        {
            e.Handled = true;
            await HandlePrimaryClickAsync(item);
            return;
        }

        if (item.Mode == 1)
        {
            item.AnimTr.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = Md3DecelEase.Shared });
        }
        e.Handled = true;
    }

    private async Task HandlePrimaryClickAsync(ToastItem item)
    {
        var cfg = App.Inst.Config;
        int act = Math.Clamp(cfg.PreviewClickAction, 0, 3);

        // 1 = Built-in standalone scrollable & zoomable editor
        if (act == 1)
        {
            var bmp = item.Bmp;
            var globalRc = item.GlobalSrc;
            if (bmp == null)
            {
                string savedFile = item.SavedPath;
                if (string.IsNullOrEmpty(savedFile) && item.SaveTask != null)
                {
                    try { savedFile = await item.SaveTask; } catch { }
                    if (!string.IsNullOrEmpty(savedFile)) item.SavedPath = savedFile;
                }
                if (!string.IsNullOrEmpty(savedFile) && File.Exists(savedFile))
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.UriSource = new Uri(savedFile, UriKind.Absolute);
                        bi.EndInit();
                        bi.Freeze();
                        bmp = bi;
                    }
                    catch { }
                }
            }

            BeginDismissItem(item, fast: true);
            if (bmp != null)
                ScrollEditWin.OpenFromBitmap(bmp, globalRc);
            return;
        }

        string path = item.SavedPath;
        if (string.IsNullOrEmpty(path) && item.SaveTask != null)
        {
            try { path = await item.SaveTask; } catch { }
            if (!string.IsNullOrEmpty(path)) item.SavedPath = path;
        }

        // 2 = Show in folder: if AutoSave was off, persist to configured default save directory & select in Explorer
        if (act == 2)
        {
            if ((string.IsNullOrEmpty(path) || !File.Exists(path)) && item.Bmp != null)
            {
                path = await Exporter.SaveBitmapToDefaultAsync(item.Bmp, cfg, item.Meta);
                if (!string.IsNullOrEmpty(path))
                    item.SavedPath = path;
            }

            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                }
                catch { }
            }
            BeginDismissItem(item, fast: true);
            return;
        }

        // 3 = External image editor: verify configured executable first, prompting once if unconfigured
        string extExe = "";
        if (act == 3)
        {
            extExe = (cfg.ExternalEditorPath ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(extExe) || !File.Exists(extExe))
            {
                var dlg = new OpenFileDialog
                {
                    Title = L.S("选择外置图片编辑器", "Select External Image Editor"),
                    Filter = L.S(
                        "可执行程序 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
                        "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All Files (*.*)|*.*")
                };
                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    ArmItemDwell(item, 2200);
                    return;
                }
                extExe = dlg.FileName;
                cfg.ExternalEditorPath = extExe;
                cfg.Save();
                App.TryInst?.MainWin?.SyncExternalEditorText(extExe);
            }
        }

        // 0 = Default viewer, 3 = External editor -> use existing SavedPath if saved, else write clean temp file without polluting SaveDir
        string targetFile = (!string.IsNullOrEmpty(path) && File.Exists(path)) ? path : item.TempPath;
        if ((string.IsNullOrEmpty(targetFile) || !File.Exists(targetFile)) && item.Bmp != null)
        {
            targetFile = await Exporter.SaveBitmapToTempAsync(item.Bmp, cfg);
            if (!string.IsNullOrEmpty(targetFile))
                item.TempPath = targetFile;
        }

        if (!string.IsNullOrEmpty(targetFile) && File.Exists(targetFile))
        {
            try
            {
                if (act == 3)
                    Process.Start(new ProcessStartInfo { FileName = extExe, Arguments = $"\"{targetFile}\"", UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo(targetFile) { UseShellExecute = true });
            }
            catch { }
        }

        BeginDismissItem(item, fast: true);
    }

    private void BeginDismissItem(ToastItem item, bool fast, int swipeDirX = 0)
    {
        if (item.Closing) return;
        item.Closing = true;
        item.DwellTimer?.Stop();
        item.Card.IsHitTestVisible = false;

        RestackAnchor(item.Anchor);
        PollCursorHit();

        var dur = TimeSpan.FromMilliseconds(fast ? 170 : 260);
        double u = item.UnitScale;

        if (item.Mode == 1)
        {
            // Official MD3 Emphasized Accelerate for iOS card exit
            var ease = Md3AccelEase.Shared;
            if (item.Anchor is 4 or 5 && swipeDirX == 0)
            {
                double outY = item.Anchor == 5 ? -(item.BaseY + item.EffH + 36 * u) : (_root.Height - item.BaseY + 36 * u);
                var slideY = new DoubleAnimation(outY, dur) { EasingFunction = ease };
                slideY.Completed += (_, _) => RemoveItemImmediate(item);
                item.AnimTr.BeginAnimation(TranslateTransform.YProperty, slideY);
            }
            else
            {
                bool goRight = swipeDirX > 0 || (swipeDirX == 0 && item.Anchor is 1 or 3);
                double outX = goRight
                    ? (_root.Width - item.BaseX + 40 * u)
                    : -(item.BaseX + item.EffW + 40 * u);
                var slideX = new DoubleAnimation(outX, dur) { EasingFunction = ease };
                slideX.Completed += (_, _) => RemoveItemImmediate(item);
                item.AnimTr.BeginAnimation(TranslateTransform.XProperty, slideX);
            }
            item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
        }
        else
        {
            var ease = Md3EmphasizedEase.Shared;
            bool toTop = item.Anchor is 2 or 3 or 5;
            var sink = new DoubleAnimation((toTop ? -20.0 : 20.0) * u, dur) { EasingFunction = ease };
            sink.Completed += (_, _) => RemoveItemImmediate(item);
            item.AnimTr.BeginAnimation(TranslateTransform.YProperty, sink);
            item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
        }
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
        if (_items.Count > 0) return;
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
