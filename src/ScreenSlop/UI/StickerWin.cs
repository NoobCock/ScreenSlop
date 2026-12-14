using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ScreenSlop;

// Desktop sticker hosted on a shared stationary Direct-D3D9 StickerStageHost:
// - 1 shared swapchain across ALL stickers in the same Topmost band (0 MB extra D3D9 swapchain cost for stickers #2..#N; 0 MB when closed!)
// - Zero SetWindowPos moves/resizes during drag, crop, inner wheel zoom, Ctrl+Wheel outer zoom, or 100% double-click reset (0-twitch 260Hz)
internal sealed partial class StickerWin
{
    private sealed class StickerStageHost : Window
    {
        public IntPtr Hwnd { get; private set; }
        public readonly Canvas Root = new() { Background = null, ClipToBounds = false };
        public readonly List<StickerWin> Items = new();
        public StickerWin? ActiveItem;

        public int WinPxX, WinPxY, WinPxW, WinPxH;
        public bool StageInitialized;
        public bool CoversVirtualDesktop;
        public bool HostUncloaked;

        private readonly bool _isTopBand;
        private IntPtr _origWndProc;
        private Win32.WndProcDelegate? _subProcDel;
        private DispatcherTimer? _hitTimer;
        private bool _isPassThrough;
        private int _zCounter = 10;

        public StickerStageHost(bool isTopBand, int refPxX, int refPxY)
        {
            _isTopBand = isTopBand;
            Title = "ScreenSlop Sticker Stage";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = false;
            OverridesDefaultStyle = true;
            Template = CreateBareWindowTemplate();
            Background = null;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = isTopBand;
            WindowStartupLocation = WindowStartupLocation.Manual;
            SnapsToDevicePixels = false;
            UseLayoutRounding = false;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
            Content = Root;

            Left = 0;
            Top = 0;
            Width = 64;
            Height = 64;

            Hwnd = new WindowInteropHelper(this).EnsureHandle();
            Win32.SetCloak(Hwnd, true);
            SetPassThrough(true);
            Show();
            InitOnMonitor(refPxX, refPxY);

            Deactivated += (_, _) =>
            {
                foreach (var it in Items.ToArray())
                {
                    if (Stopwatch.GetTimestamp() >= it._suppressMenuDeactivateUntil)
                        it.CloseContextMenu();
                    it.ScheduleHoverCheck();
                }
            };

            PreviewKeyDown += OnStagePreviewKeyDown;
        }

        private static ControlTemplate CreateBareWindowTemplate()
        {
            var tpl = new ControlTemplate(typeof(Window))
            {
                VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
            };
            tpl.Seal();
            return tpl;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            Hwnd = new WindowInteropHelper(this).Handle;
            var src = HwndSource.FromHwnd(Hwnd);
            if (src != null)
            {
                if (src.CompositionTarget != null)
                    src.CompositionTarget.BackgroundColor = Colors.Transparent;
                src.AddHook(StageWndProc);
            }

            const long stripFrameMask = 0x00C00000L | 0x00040000L | 0x00800000L | 0x00400000L | 0x00080000L;
            long st = Win32.GetWindowLongPtr(Hwnd, Win32.GWL_STYLE).ToInt64();
            Win32.SetWindowLongPtr(Hwnd, Win32.GWL_STYLE, new IntPtr((st & ~stripFrameMask) | Win32.WS_POPUP));

            _subProcDel = SubWndProc;
            _origWndProc = Win32.SetWindowLongPtr(Hwnd, Win32.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_subProcDel));

            long ex = Win32.GetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE).ToInt64();
            Win32.SetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_LAYERED));
            Win32.SetLayeredWindowAttributes(Hwnd, 0, 255, Win32.LWA_ALPHA);

            int noBackdrop = Win32.DWMSBT_NONE;
            Win32.DwmSetWindowAttribute(Hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref noBackdrop, sizeof(int));
            int noRound = Win32.DWMWCP_DONOTROUND;
            Win32.DwmSetWindowAttribute(Hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(int));
            int noBorder = Win32.DWMWA_COLOR_NONE;
            Win32.DwmSetWindowAttribute(Hwnd, Win32.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
            int ncDis = Win32.DWMNCRP_DISABLED;
            Win32.DwmSetWindowAttribute(Hwnd, Win32.DWMWA_NCRENDERING_POLICY, ref ncDis, sizeof(int));

            var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Win32.DwmExtendFrameIntoClientArea(Hwnd, ref margins);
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

        private IntPtr StageWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Win32.WM_NCCALCSIZE && wParam != IntPtr.Zero)
            {
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == Win32.WM_DPICHANGED && lParam != IntPtr.Zero)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var it in Items.ToArray())
                    {
                        if (!it._closing && !it._morphing)
                        {
                            it.StopResetAnim();
                            it.StopOuterZoomAnim(syncResting: false);
                            it.SyncRestingLayoutAndWindow();
                        }
                    }
                }));
                handled = true;
                return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }

        public double Scale()
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        }

        private void InitOnMonitor(int refPxX, int refPxY)
        {
            if (Hwnd == IntPtr.Zero) return;

            int monL = 0, monT = 0;
            int monW = Math.Max(320, Win32.GetSystemMetrics(Win32.SM_CXSCREEN));
            int monH = Math.Max(240, Win32.GetSystemMetrics(Win32.SM_CYSCREEN));

            var pt = new Win32.POINT { X = refPxX, Y = refPxY };
            IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (hMon != IntPtr.Zero && Win32.GetMonitorInfo(hMon, ref mi))
            {
                monL = mi.rcMonitor.Left;
                monT = mi.rcMonitor.Top;
                monW = Math.Max(64, mi.rcMonitor.W);
                monH = Math.Max(64, mi.rcMonitor.H);
            }

            int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
            int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
            int vw = Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

            WinPxX = monL;
            WinPxY = monT;
            WinPxW = monW;
            WinPxH = monH;
            StageInitialized = true;
            CoversVirtualDesktop = (vx == monL && vy == monT && vw == monW && vh == monH);

            IntPtr zOrder = _isTopBand ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST;
            Win32.SetWindowPos(Hwnd, zOrder, WinPxX, WinPxY, WinPxW, WinPxH,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        }

        public void EnsureCoversBounds(double cardXpx, double cardYpx, double cardWpx, double cardHpx, double ws)
        {
            if (CoversVirtualDesktop || Hwnd == IntPtr.Zero) return;

            int padXpx = (int) Math.Ceiling(SideGutterDip * ws);
            int padYpx = (int) Math.Ceiling(VertGutterDip * ws);
            if (cardXpx - padXpx >= WinPxX &&
                cardYpx - padYpx >= WinPxY &&
                cardXpx + cardWpx + padXpx <= WinPxX + WinPxW &&
                cardYpx + cardHpx + padYpx <= WinPxY + WinPxH)
                return;

            int oldX = WinPxX;
            int oldY = WinPxY;
            int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
            int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
            int vw = Math.Clamp(Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN), 64, 8192);
            int vh = Math.Clamp(Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN), 64, 8192);

            WinPxX = vx;
            WinPxY = vy;
            WinPxW = vw;
            WinPxH = vh;
            CoversVirtualDesktop = true;

            double shiftDipX = (oldX - WinPxX) / ws;
            double shiftDipY = (oldY - WinPxY) / ws;
            if (Math.Abs(shiftDipX) > 1e-6 || Math.Abs(shiftDipY) > 1e-6)
            {
                foreach (var sibling in Items)
                {
                    if (sibling._closing) continue;
                    double nl = Canvas.GetLeft(sibling._cardUnit) + shiftDipX;
                    double nt = Canvas.GetTop(sibling._cardUnit) + shiftDipY;
                    Canvas.SetLeft(sibling._cardUnit, nl);
                    Canvas.SetTop(sibling._cardUnit, nt);
                    sibling.PositionSideIslands(ws, nl, nt, Math.Max(16, (int) Math.Round(sibling._cardUnit.Width * ws)));
                }
            }

            IntPtr zOrder = _isTopBand ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST;
            Win32.SetWindowPos(Hwnd, zOrder, WinPxX, WinPxY, WinPxW, WinPxH,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        }

        public void EnsureUncloaked()
        {
            if (Hwnd == IntPtr.Zero) return;
            if (!HostUncloaked)
            {
                HostUncloaked = true;
                Win32.SetCloak(Hwnd, false);
            }
            EnsureHitTimer();
        }

        public void AttachItem(StickerWin item)
        {
            if (VisualTreeHelper.GetParent(item._stage) is Panel prevPanel && !ReferenceEquals(prevPanel, Root))
                prevPanel.Children.Remove(item._stage);

            if (!Items.Contains(item))
                Items.Add(item);
            if (!Root.Children.Contains(item._stage))
                Root.Children.Add(item._stage);
            Panel.SetZIndex(item._stage, ++_zCounter);
            ActiveItem = item;
        }

        public void BringToFront(StickerWin item)
        {
            int idx = Items.IndexOf(item);
            if (idx >= 0 && idx < Items.Count - 1)
            {
                Items.RemoveAt(idx);
                Items.Add(item);
            }
            Panel.SetZIndex(item._stage, ++_zCounter);
            ActiveItem = item;
            if (Hwnd != IntPtr.Zero)
            {
                IntPtr zOrder = _isTopBand ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST;
                Win32.SetWindowPos(Hwnd, zOrder, 0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            }
        }

        public void UnlinkItemWithoutDestroy(StickerWin item)
        {
            Root.Children.Remove(item._stage);
            Items.Remove(item);
            if (ReferenceEquals(ActiveItem, item))
                ActiveItem = Items.Count > 0 ? Items[^1] : null;
        }

        public void ScheduleDestroyIfEmpty()
        {
            if (Items.Count > 0)
            {
                PollPassThrough();
                return;
            }
            SetPassThrough(true);
            Win32.SetCloak(Hwnd, true);
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (Items.Count == 0 && Hwnd != IntPtr.Zero)
                    DestroyStage();
            }));
        }

        public void DetachItem(StickerWin item)
        {
            UnlinkItemWithoutDestroy(item);
            if (Items.Count == 0)
                DestroyStage();
            else
                PollPassThrough();
        }

        private void EnsureHitTimer()
        {
            if (_hitTimer == null)
            {
                _hitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _hitTimer.Tick += (_, _) => PollPassThrough();
            }
            if (!_hitTimer.IsEnabled)
                _hitTimer.Start();
            PollPassThrough();
        }

        public StickerWin? HitVisibleItem(Win32.POINT pt)
        {
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                var it = Items[i];
                if (it._closing || it._cloakedWaiting) continue;
                if (it.IsScreenPointInInteractiveBounds(pt))
                    return it;
            }
            return null;
        }

        public void PollPassThrough()
        {
            if (Hwnd == IntPtr.Zero || !HostUncloaked) return;

            for (int i = Items.Count - 1; i >= 0; i--)
            {
                var it = Items[i];
                if (!it._closing && !it._cloakedWaiting && (it._dragMode != 0 || it._rightArmed || it._morphing))
                {
                    SetPassThrough(false);
                    return;
                }
            }

            StickerWin? hit = null;
            if (Win32.GetCursorPos(out var pt))
            {
                // If this is the non-topmost host and a topmost sticker covers pt, yield to topmost host
                bool occludedByTopBand = !_isTopBand && TopHost is { HostUncloaked: true } th && th.HitVisibleItem(pt) != null;
                if (!occludedByTopBand)
                    hit = HitVisibleItem(pt);
            }

            SetPassThrough(hit == null);

            if (hit != null && !hit._islandsOpen && !hit._morphing && hit._dragMode == 0)
                hit.NotifyHoverActivity();

            for (int i = Items.Count - 1; i >= 0; i--)
            {
                var it = Items[i];
                if (!ReferenceEquals(it, hit) && it._islandsOpen && !it.IsContextMenuOpen && it._dragMode == 0)
                    it.ScheduleHoverCheck();
            }
        }

        public void SetPassThrough(bool pass)
        {
            if (Hwnd == IntPtr.Zero || _isPassThrough == pass) return;
            _isPassThrough = pass;
            long ex = Win32.GetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE).ToInt64();
            long want = ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_LAYERED;
            want = pass ? (want | Win32.WS_EX_TRANSPARENT) : (want & ~Win32.WS_EX_TRANSPARENT);
            if (want != ex)
            {
                bool addedLayered = (ex & Win32.WS_EX_LAYERED) == 0;
                Win32.SetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE, new IntPtr(want));
                if (addedLayered)
                    Win32.SetLayeredWindowAttributes(Hwnd, 0, 255, Win32.LWA_ALPHA);
            }
        }

        private void OnStagePreviewKeyDown(object sender, KeyEventArgs e)
        {
            StickerWin? target = null;
            if (Win32.GetCursorPos(out var pt))
                target = HitVisibleItem(pt);
            target ??= ActiveItem ?? (Items.Count > 0 ? Items[^1] : null);
            if (target == null || target._closing) return;

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (target.IsContextMenuOpen)
                    target.CloseContextMenu();
                else
                    target.AnimateClose();
            }
            else if (e.Key == Key.W && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                e.Handled = true;
                target.AnimateClose();
            }
            else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                e.Handled = true;
                target.CopyCroppedSticker();
            }
        }

        private void DestroyStage()
        {
            _hitTimer?.Stop();
            if (ReferenceEquals(TopHost, this)) TopHost = null;
            if (ReferenceEquals(NormalHost, this)) NormalHost = null;

            if (Hwnd != IntPtr.Zero && _origWndProc != IntPtr.Zero)
            {
                Win32.SetWindowLongPtr(Hwnd, Win32.GWLP_WNDPROC, _origWndProc);
                _origWndProc = IntPtr.Zero;
            }
            _subProcDel = null;
            Root.Children.Clear();
            try { Close(); } catch { }
            Hwnd = IntPtr.Zero;
            App.TryInst?.NotifyActivity();
        }
    }

    private static StickerStageHost? TopHost;
    private static StickerStageHost? NormalHost;
    private static readonly List<StickerWin> Active = new();

    private static StickerStageHost GetOrCreateStage(bool pinTop, int refPxX, int refPxY)
    {
        if (pinTop)
        {
            if (TopHost == null || TopHost.Hwnd == IntPtr.Zero)
                TopHost = new StickerStageHost(isTopBand: true, refPxX, refPxY);
            return TopHost;
        }
        else
        {
            if (NormalHost == null || NormalHost.Hwnd == IntPtr.Zero)
                NormalHost = new StickerStageHost(isTopBand: false, refPxX, refPxY);
            return NormalHost;
        }
    }

    private const double SideGutterDip = 52.0;
    private const double VertGutterDip = 22.0;
    private const double MinZoom = 0.10;
    private const double MaxZoom = 8.00;

    private static readonly SolidColorBrush CardPadBgBrush = MakeFrozenBrush(255, 252, 252, 254);
    private static readonly SolidColorBrush CardPadBorderBrush = MakeFrozenBrush(72, 0, 0, 0);
    private static readonly SolidColorBrush CardFramelessBorderBrush = MakeFrozenBrush(92, 132, 142, 158);
    private static readonly SolidColorBrush ViewportBgBrush = MakeFrozenBrush(255, 22, 24, 29);
    private static readonly BitmapSource NineSliceShadowTex = BakeGaussianShadowNineSlice();

    private static SolidColorBrush MakeFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private static BitmapSource BakeGaussianShadowNineSlice()
    {
        const int sz = 72;
        const double cx = 36.0;
        const double cy = 38.5;
        const double halfInner = 11.0;
        const double rad = 7.0;
        const double sigma = 5.0;
        const double maxOpacity = 0.30;

        byte[] px = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            double py = y + 0.5;
            for (int x = 0; x < sz; x++)
            {
                double qx = Math.Abs((x + 0.5) - cx) - halfInner;
                double qy = Math.Abs(py - cy) - halfInner;
                double outX = Math.Max(qx, 0.0);
                double outY = Math.Max(qy, 0.0);
                double sdf = Math.Sqrt(outX * outX + outY * outY) + Math.Min(Math.Max(qx, qy), 0.0) - rad;

                double z = sdf / sigma;
                double cdf = 1.0 / (1.0 + Math.Exp(1.702 * z));
                byte a = (byte) Math.Clamp((int) Math.Round(255.0 * maxOpacity * cdf), 0, 255);
                px[(y * sz + x) * 4 + 3] = a;
            }
        }

        var bmp = BitmapSource.Create(sz, sz, 96, 96, PixelFormats.Pbgra32, null, px, sz * 4);
        bmp.Freeze();
        return bmp;
    }

    internal static Grid BuildNineSliceShadowGrid(double outsetDip, double cornerSliceDip, double opacity = 1.0)
    {
        var g = new Grid
        {
            Margin = new Thickness(-outsetDip),
            Opacity = opacity,
            IsHitTestVisible = false,
            SnapsToDevicePixels = false
        };
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cornerSliceDip) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cornerSliceDip) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cornerSliceDip) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cornerSliceDip) });

        const double third = 1.0 / 3.0;
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                var br = new ImageBrush(NineSliceShadowTex)
                {
                    ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                    Viewbox = new Rect(c * third, r * third, third, third),
                    Stretch = Stretch.Fill
                };
                RenderOptions.SetBitmapScalingMode(br, BitmapScalingMode.Linear);
                br.Freeze();

                var tile = new Rectangle { Fill = br, SnapsToDevicePixels = false };
                Grid.SetRow(tile, r);
                Grid.SetColumn(tile, c);
                g.Children.Add(tile);
            }
        }
        return g;
    }

    private StickerStageHost _host = null!;
    public IntPtr Hwnd => _host?.Hwnd ?? IntPtr.Zero;
    private int _winPxX => _host.WinPxX;
    private int _winPxY => _host.WinPxY;

    private int _cachedWorkL, _cachedWorkT, _cachedWorkR = 999999, _cachedWorkB = 999999;
    private bool _hasCachedWork;

    private readonly BitmapSource _bmp;
    private readonly int _imgPxW, _imgPxH;
    private readonly NameFmt.CaptureMeta? _meta;

    private readonly Canvas _stage;
    private readonly Grid _cardUnit;
    private readonly Grid _shadowGrid;
    private readonly Border _cardBd;
    private readonly Canvas _viewport;
    private readonly RectangleGeometry _viewClip;
    private readonly Image _imgElem;

    private readonly ScaleTransform _wobbleSc = new(1, 1);
    private readonly RotateTransform _wobbleRot = new(0);
    private readonly TranslateTransform _wobbleTr = new(0, 0);

    private Rect _crop;
    private double _scale = 1.0;
    private int _borderDip;
    private bool _pinTop = true;
    private bool _locked;
    private bool _closing;
    private bool _cloakedWaiting;
    private long _suppressMenuDeactivateUntil;

    private int _cardPxX, _cardPxY;

    private bool _morphing;
    private long _morphStartTicks;
    private Rect _morphStartDip;
    private Rect _morphEndDip;
    private bool _morphVertical;
    private double _morphTiltSign;

    private bool _innerZoomTicking;
    private long _innerZoomLastTicks;
    private double _targetInnerScale;
    private double _zoomFocusSrcX, _zoomFocusSrcY;
    private double _zoomAnchorUx, _zoomAnchorUy;
    private double _zoomFixedViewPxW, _zoomFixedViewPxH;

    private bool _outerZoomTicking;
    private long _outerZoomLastTicks;
    private double _targetOuterScale;
    private double _curOuterCardX, _curOuterCardY;
    private double _targetOuterCardX, _targetOuterCardY;

    private bool _resetTicking;
    private long _resetStartTicks;
    private double _resetScale0;
    private double _resetCardX0, _resetCardY0, _resetCardX1, _resetCardY1;
    private double _resetViewW0, _resetViewH0, _resetOffX0, _resetOffY0;

    private int _dragMode;
    private int _cropDir;
    private Point _downStageDip;
    private double _origCardDipX, _origCardDipY;
    private int _origCardPxX, _origCardPxY;
    private Rect _origCrop;
    private bool _rightArmed;
    private Win32.POINT _rightDownScreenPt;

    private StickerWin(BitmapSource bmp, NameFmt.CaptureMeta? meta)
    {
        _bmp = bmp;
        _imgPxW = Math.Max(1, bmp.PixelWidth);
        _imgPxH = Math.Max(1, bmp.PixelHeight);
        _meta = meta;
        _crop = new Rect(0, 0, _imgPxW, _imgPxH);
        _borderDip = Math.Clamp(App.TryInst?.Config.StickerBorderSize ?? 4, 0, 16);

        _shadowGrid = BuildNineSliceShadowGrid(outsetDip: 17.0, cornerSliceDip: 23.0, opacity: 1.0);

        _imgElem = new Image
        {
            Source = _bmp,
            Stretch = Stretch.Fill,
            SnapsToDevicePixels = false
        };
        RenderOptions.SetBitmapScalingMode(_imgElem, BitmapScalingMode.HighQuality);

        _viewClip = new RectangleGeometry();
        _viewport = new Canvas
        {
            Clip = _viewClip,
            Background = ViewportBgBrush,
            SnapsToDevicePixels = false
        };
        _viewport.Children.Add(_imgElem);

        _cardBd = new Border
        {
            BorderThickness = new Thickness(1),
            Child = _viewport,
            SnapsToDevicePixels = false
        };

        _cardUnit = new Grid
        {
            Background = Brushes.Transparent,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        var tg = new TransformGroup();
        tg.Children.Add(_wobbleSc);
        tg.Children.Add(_wobbleRot);
        tg.Children.Add(_wobbleTr);
        _cardUnit.RenderTransform = tg;

        _cardUnit.Children.Add(_shadowGrid);
        _cardUnit.Children.Add(_cardBd);

        _stage = new Canvas
        {
            Background = null,
            ClipToBounds = false
        };
        _stage.Children.Add(_cardUnit);
        BuildSideIslandsAndMenu();
        WireMouse();
    }

    public static void ComputeToastStickerPlacement(
        int imgPxW, int imgPxH, int borderDip,
        Win32.POINT releaseGlobalPx, Win32.MONITORINFO mi, double monScale,
        out double fitScale, out PxRect targetCardGlobalPx,
        double grabU = 0.5, double grabV = 0.5)
    {
        int workL = mi.rcWork.Left;
        int workT = mi.rcWork.Top;
        int workW = Math.Max(320, mi.rcWork.W);
        int workH = Math.Max(240, mi.rcWork.H);

        double maxW = workW * 0.45;
        double maxH = workH * 0.45;
        fitScale = Math.Clamp(Math.Min(1.0, Math.Min(maxW / Math.Max(1, imgPxW), maxH / Math.Max(1, imgPxH))), MinZoom, 1.0);

        double frameExtraDip = borderDip > 0 ? (borderDip + 1.0) * 2.0 : 2.0;
        int frameExtraPx = (int) Math.Round(frameExtraDip * monScale);
        int cardWpx = Math.Max(16, (int) Math.Round(imgPxW * fitScale) + frameExtraPx);
        int cardHpx = Math.Max(16, (int) Math.Round(imgPxH * fitScale) + frameExtraPx);

        int marginPx = (int) Math.Round(12.0 * monScale);
        int rawX = (int) Math.Round(releaseGlobalPx.X - cardWpx * Math.Clamp(grabU, 0.0, 1.0));
        int rawY = (int) Math.Round(releaseGlobalPx.Y - cardHpx * Math.Clamp(grabV, 0.0, 1.0));
        int cx = Math.Clamp(rawX, workL + marginPx, Math.Max(workL + marginPx, workL + workW - cardWpx - marginPx));
        int cy = Math.Clamp(rawY, workT + marginPx, Math.Max(workT + marginPx, workT + workH - cardHpx - marginPx));

        targetCardGlobalPx = new PxRect(cx, cy, cardWpx, cardHpx);
    }

    // Pre-stages a hidden sticker item on the shared stationary stage (0 extra HWND swapchains for stickers #2..#N!)
    public static StickerWin SpawnCloakedAtTarget(
        BitmapSource bmp,
        double targetScale,
        PxRect targetCardGlobalPx,
        double monScale,
        NameFmt.CaptureMeta? meta = null)
    {
        _ = monScale;
        if (!bmp.IsFrozen && bmp.CanFreeze) bmp.Freeze();

        var win = new StickerWin(bmp, meta)
        {
            _scale = Math.Clamp(targetScale, MinZoom, MaxZoom),
            _cardPxX = targetCardGlobalPx.X,
            _cardPxY = targetCardGlobalPx.Y,
            _cloakedWaiting = true
        };
        win._stage.Visibility = Visibility.Hidden;

        var host = GetOrCreateStage(pinTop: true, targetCardGlobalPx.X + targetCardGlobalPx.W / 2, targetCardGlobalPx.Y + targetCardGlobalPx.H / 2);
        win._host = host;
        host.AttachItem(win);
        Active.Add(win);

        win.SyncRestingLayoutAndWindow();
        host.UpdateLayout();
        host.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        return win;
    }

    public void RevealFromCloak()
    {
        if (_closing || _host == null || _host.Hwnd == IntPtr.Zero) return;
        _cloakedWaiting = false;
        _stage.Visibility = Visibility.Visible;
        SyncRestingLayoutAndWindow();
        _host.UpdateLayout();
        _host.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        _host.EnsureUncloaked();
        Win32.DwmFlush();
    }

    public static void Spawn(
        BitmapSource bmp,
        PxRect startGlobalPx,
        Vector pullVec = default,
        bool fromToast = false,
        NameFmt.CaptureMeta? meta = null)
    {
        if (bmp == null || bmp.PixelWidth < 1 || bmp.PixelHeight < 1) return;
        if (!bmp.IsFrozen && bmp.CanFreeze) bmp.Freeze();

        var win = new StickerWin(bmp, meta);
        Active.Add(win);
        win.PresentDirectWithWobble(startGlobalPx, pullVec, fromToast);
    }

    public static void CloseAll()
    {
        foreach (var s in Active.ToArray())
            s.CloseImmediate();
        Active.Clear();
    }

    public static void ApplyAllLang()
    {
        foreach (var s in Active)
            s.ApplyStickerLang();
    }

    public static void ApplyAllThemes(bool dark)
    {
        foreach (var s in Active)
            s.ApplyStickerTheme(dark);
    }

    public static void CollectSnapInfo(HashSet<IntPtr> excludeHwnds, List<PxRect>? priorityLocalRects, int vx, int vy)
    {
        if (TopHost is { Hwnd: var th } && th != IntPtr.Zero) excludeHwnds.Add(th);
        if (NormalHost is { Hwnd: var nh } && nh != IntPtr.Zero) excludeHwnds.Add(nh);

        if (priorityLocalRects == null) return;
        for (int i = Active.Count - 1; i >= 0; i--)
        {
            var s = Active[i];
            if (s._closing || s._cloakedWaiting) continue;
            var rc = s.GetVisibleCardGlobalPx();
            if (!rc.Empty)
                priorityLocalRects.Add(new PxRect(rc.X - vx, rc.Y - vy, rc.W, rc.H));
        }
    }

    private void RebindStageHostForTopmost()
    {
        if (_closing) return;

        bool wasMenuOpen = IsContextMenuOpen;
        if (wasMenuOpen)
            _suppressMenuDeactivateUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;

        var oldHost = _host;
        var newHost = GetOrCreateStage(_pinTop, _cardPxX + 32, _cardPxY + 32);
        if (ReferenceEquals(oldHost, newHost)) return;

        if (_ctxPopup != null)
        {
            _ctxPopup.IsOpen = false;
            _ctxPopup = null; // drop old HwndSource owner binding so closing empty oldHost never ForceCloses PopupRoot!
        }

        // Detach visual from oldHost BEFORE adding to newHost so WPF VisualCollection never throws "already a child of another Visual"
        oldHost?.UnlinkItemWithoutDestroy(this);

        _host = newHost;
        newHost.AttachItem(this);
        SyncRestingLayoutAndWindow();
        newHost.UpdateLayout();
        newHost.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        newHost.EnsureUncloaked();

        if (wasMenuOpen)
        {
            EnsureContextMenuBuilt();
            ApplyStickerTheme(App.TryInst?.IsDarkTheme ?? true);
            ApplyStickerLang();
            SyncMenuState();
            newHost.Activate();
            newHost.Focus();
            newHost.ActiveItem = this;
            if (_ctxPopup != null)
                _ctxPopup.IsOpen = true;
        }

        // Defer closing empty oldHost until after current Button.Click / input stack finishes unwinding
        oldHost?.ScheduleDestroyIfEmpty();
    }

    private PxRect GetVisibleCardGlobalPx()
    {
        double ws = WinScale();
        GetCardSizeDip(ws, out double cw, out double ch);
        int wPx = Math.Max(1, (int) Math.Round(cw * ws));
        int hPx = Math.Max(1, (int) Math.Round(ch * ws));
        return new PxRect(_cardPxX, _cardPxY, wPx, hPx);
    }

    internal double WinScale() => _host?.Scale() ?? 1.0;

    internal bool IsScreenPointInInteractiveBounds(Win32.POINT pt)
    {
        double ws = WinScale();
        double cardL = _winPxX + Canvas.GetLeft(_cardUnit) * ws;
        double cardT = _winPxY + Canvas.GetTop(_cardUnit) * ws;
        double cardR = cardL + _cardUnit.Width * ws;
        double cardB = cardT + _cardUnit.Height * ws;

        if (pt.X >= cardL - 1.0 && pt.X <= cardR + 1.0 &&
            pt.Y >= cardT - 1.0 && pt.Y <= cardB + 1.0)
            return true;

        if (_islandsOpen)
        {
            double dockL = _winPxX + Math.Min(Canvas.GetLeft(_islandDock), Canvas.GetLeft(_hoverBridge)) * ws - 3.0;
            double dockR = _winPxX + Math.Max(Canvas.GetLeft(_islandDock) + 32.0, Canvas.GetLeft(_hoverBridge) + _hoverBridge.Width) * ws + 3.0;
            double dockT = _winPxY + Canvas.GetTop(_hoverBridge) * ws - 3.0;
            double dockB = dockT + Math.Max(110.0 * ws, _hoverBridge.Height * ws) + 6.0;
            if (pt.X >= dockL && pt.X <= dockR && pt.Y >= dockT && pt.Y <= dockB)
                return true;
        }

        return false;
    }

    internal bool IsCursorInInteractiveBounds()
        => Win32.GetCursorPos(out var pt) && ReferenceEquals(_host?.HitVisibleItem(pt), this);

    private void RaiseToFrontOfStickerBand()
    {
        int idx = Active.IndexOf(this);
        if (idx >= 0 && idx < Active.Count - 1)
        {
            Active.RemoveAt(idx);
            Active.Add(this);
        }
        _host?.BringToFront(this);
    }

    private double FrameExtraDip() => _borderDip > 0 ? (_borderDip + 1.0) * 2.0 : 2.0;

    private void GetCardSizeDip(double ws, out double cardW, out double cardH)
    {
        double vw = Math.Max(8.0, (_crop.Width * _scale) / ws);
        double vh = Math.Max(8.0, (_crop.Height * _scale) / ws);
        double ex = FrameExtraDip();
        cardW = vw + ex;
        cardH = vh + ex;
    }

    private void ApplyCardVisualMetrics(double ws)
    {
        double vw = Math.Max(8.0, (_crop.Width * _scale) / ws);
        double vh = Math.Max(8.0, (_crop.Height * _scale) / ws);
        double pad = _borderDip;
        double outerRad = pad > 0 ? Math.Clamp(Math.Min(vw, vh) * 0.12 + pad * 0.75, 4.0, 11.0) : 2.0;
        double innerRad = pad > 0 ? Math.Max(1.5, outerRad - pad - 0.5) : 1.5;

        _cardBd.Padding = new Thickness(pad);
        if (pad > 0)
        {
            _cardBd.Background = CardPadBgBrush;
            _cardBd.BorderBrush = CardPadBorderBrush;
        }
        else
        {
            _cardBd.Background = Brushes.Transparent;
            _cardBd.BorderBrush = CardFramelessBorderBrush;
        }
        _cardBd.CornerRadius = new CornerRadius(outerRad);

        _viewport.Width = vw;
        _viewport.Height = vh;
        _viewClip.Rect = new Rect(0, 0, vw, vh);
        _viewClip.RadiusX = innerRad;
        _viewClip.RadiusY = innerRad;

        _imgElem.Width = (_imgPxW * _scale) / ws;
        _imgElem.Height = (_imgPxH * _scale) / ws;
        Canvas.SetLeft(_imgElem, -(_crop.X * _scale) / ws);
        Canvas.SetTop(_imgElem, -(_crop.Y * _scale) / ws);

        var targetMode = _scale >= 2.25 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;
        if (RenderOptions.GetBitmapScalingMode(_imgElem) != targetMode)
            RenderOptions.SetBitmapScalingMode(_imgElem, targetMode);

        double ex = FrameExtraDip();
        _cardUnit.Width = vw + ex;
        _cardUnit.Height = vh + ex;
    }

    private void RefreshMonitorWorkBoundsCache(int refCenterPxX, int refTopPxY)
    {
        var pt = new Win32.POINT { X = refCenterPxX, Y = refTopPxY };
        IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (hMon != IntPtr.Zero && Win32.GetMonitorInfo(hMon, ref mi))
        {
            _cachedWorkL = mi.rcWork.Left;
            _cachedWorkT = mi.rcWork.Top;
            _cachedWorkR = mi.rcWork.Right;
            _cachedWorkB = mi.rcWork.Bottom;
            _hasCachedWork = true;
        }
    }

    private void EnsureStageCoversBoundsIfMultiMonitor(double cardXpx, double cardYpx, double cardWpx, double cardHpx, double ws)
        => _host?.EnsureCoversBounds(cardXpx, cardYpx, cardWpx, cardHpx, ws);

    private void SyncRestingLayoutAndWindow()
    {
        if (_host == null || _host.Hwnd == IntPtr.Zero) return;

        double ws = WinScale();
        ApplyCardVisualMetrics(ws);

        int cardWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
        int cardHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));

        EnsureStageCoversBoundsIfMultiMonitor(_cardPxX, _cardPxY, cardWpx, cardHpx, ws);
        RefreshMonitorWorkBoundsCache(_cardPxX + cardWpx / 2, _cardPxY + 16);

        _curOuterCardX = _cardPxX;
        _curOuterCardY = _cardPxY;

        double cardLeftDip = (_cardPxX - _winPxX) / ws;
        double cardTopDip = (_cardPxY - _winPxY) / ws;
        Canvas.SetLeft(_cardUnit, cardLeftDip);
        Canvas.SetTop(_cardUnit, cardTopDip);
        PositionSideIslands(ws, cardLeftDip, cardTopDip, cardWpx);
    }

    private void PresentDirectWithWobble(PxRect startGlobalPx, Vector pullVec, bool fromToast)
    {
        var centerPt = new Win32.POINT
        {
            X = startGlobalPx.Empty ? 200 : startGlobalPx.X + startGlobalPx.W / 2,
            Y = startGlobalPx.Empty ? 200 : startGlobalPx.Y + startGlobalPx.H / 2
        };
        IntPtr hMon = Win32.MonitorFromPoint(centerPt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        bool hasMon = hMon != IntPtr.Zero && Win32.GetMonitorInfo(hMon, ref mi);

        double monScale = 1.0;
        if (hMon != IntPtr.Zero && Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            monScale = dpiX / 96.0;

        int workL = hasMon ? mi.rcWork.Left : 0;
        int workT = hasMon ? mi.rcWork.Top : 0;
        int workW = hasMon ? Math.Max(320, mi.rcWork.W) : Math.Max(320, Win32.GetSystemMetrics(Win32.SM_CXSCREEN));
        int workH = hasMon ? Math.Max(240, mi.rcWork.H) : Math.Max(240, Win32.GetSystemMetrics(Win32.SM_CYSCREEN));

        if (fromToast && hasMon)
        {
            ComputeToastStickerPlacement(_imgPxW, _imgPxH, _borderDip, centerPt, mi, monScale, out _scale, out var targetRc);
            _cardPxX = targetRc.X;
            _cardPxY = targetRc.Y;
        }
        else
        {
            int frameExtraPx = (int) Math.Round(FrameExtraDip() * monScale);
            double maxFit = Math.Min(1.0, Math.Min((workW * 0.90) / _imgPxW, (workH * 0.90) / _imgPxH));
            _scale = Math.Clamp(maxFit, MinZoom, 1.0);
            int halfFrame = frameExtraPx / 2;
            _cardPxX = startGlobalPx.Empty ? workL + 60 : startGlobalPx.X - halfFrame;
            _cardPxY = startGlobalPx.Empty ? workT + 60 : startGlobalPx.Y - halfFrame;
        }

        _host = GetOrCreateStage(_pinTop, _cardPxX + 32, _cardPxY + 32);
        _host.AttachItem(this);

        double ws = WinScale();
        ApplyCardVisualMetrics(ws);

        bool doAnim = (App.TryInst?.Config.AnimUi ?? true) && !startGlobalPx.Empty;
        if (!doAnim)
        {
            SyncRestingLayoutAndWindow();
            _host.UpdateLayout();
            _host.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            _host.EnsureUncloaked();
            return;
        }

        int endWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
        int endHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));
        EnsureStageCoversBoundsIfMultiMonitor(
            Math.Min(startGlobalPx.X, _cardPxX),
            Math.Min(startGlobalPx.Y, _cardPxY),
            Math.Max(startGlobalPx.R, _cardPxX + endWpx) - Math.Min(startGlobalPx.X, _cardPxX),
            Math.Max(startGlobalPx.B, _cardPxY + endHpx) - Math.Min(startGlobalPx.Y, _cardPxY),
            ws);

        _morphStartDip = new Rect(
            (startGlobalPx.X - _winPxX) / ws,
            (startGlobalPx.Y - _winPxY) / ws,
            Math.Max(12.0, startGlobalPx.W / ws),
            Math.Max(12.0, startGlobalPx.H / ws));

        _morphEndDip = new Rect(
            (_cardPxX - _winPxX) / ws,
            (_cardPxY - _winPxY) / ws,
            _cardUnit.Width,
            _cardUnit.Height);

        Canvas.SetLeft(_cardUnit, _morphEndDip.X);
        Canvas.SetTop(_cardUnit, _morphEndDip.Y);

        _morphVertical = Math.Abs(pullVec.Y) >= Math.Abs(pullVec.X);
        _morphTiltSign = Math.Abs(pullVec.X) > 0.15 ? Math.Sign(pullVec.X) : (pullVec.Y < 0 ? 1.0 : -1.0);

        Subpx.Begin(_cardUnit);
        _morphStartTicks = Stopwatch.GetTimestamp();
        _morphing = true;
        ApplyMorphFrame(0.0);
        _host.UpdateLayout();
        _host.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        _host.EnsureUncloaked();
        CompositionTarget.Rendering += OnMorphFrame;
    }

    private void OnMorphFrame(object? sender, EventArgs e)
    {
        if (!_morphing || _closing)
        {
            StopMorph();
            return;
        }

        double t = Math.Clamp((Stopwatch.GetTimestamp() - _morphStartTicks) / (Stopwatch.Frequency * 0.50), 0.0, 1.0);
        if (t >= 1.0)
        {
            StopMorph();
            SyncRestingLayoutAndWindow();
            return;
        }

        ApplyMorphFrame(t);
    }

    private void ApplyMorphFrame(double t)
    {
        double k = Md3EmphasizedEase.EvalDecel(t);

        double startCx = _morphStartDip.X + _morphStartDip.Width * 0.5;
        double startCy = _morphStartDip.Y + _morphStartDip.Height * 0.5;
        double endCx = _morphEndDip.X + _morphEndDip.Width * 0.5;
        double endCy = _morphEndDip.Y + _morphEndDip.Height * 0.5;

        double baseSx = (_morphStartDip.Width + (_morphEndDip.Width - _morphStartDip.Width) * k) / Math.Max(1.0, _morphEndDip.Width);
        double baseSy = (_morphStartDip.Height + (_morphEndDip.Height - _morphStartDip.Height) * k) / Math.Max(1.0, _morphEndDip.Height);

        double env = Math.Exp(-5.6 * t) * (1.0 - t);
        double wave = Math.Sin(t * Math.PI * 3.5);
        double stretch = 1.0 + 0.095 * env * wave;
        double squash = 1.0 - 0.072 * env * wave;

        _wobbleSc.ScaleX = baseSx * (_morphVertical ? squash : stretch);
        _wobbleSc.ScaleY = baseSy * (_morphVertical ? stretch : squash);
        _wobbleRot.Angle = _morphTiltSign * 2.6 * env * Math.Sin(t * Math.PI * 2.7);
        _wobbleTr.X = (startCx - endCx) * (1.0 - k);
        _wobbleTr.Y = (startCy - endCy) * (1.0 - k);
    }

    private void StopMorph()
    {
        if (!_morphing) return;
        _morphing = false;
        CompositionTarget.Rendering -= OnMorphFrame;
        _wobbleSc.ScaleX = 1.0;
        _wobbleSc.ScaleY = 1.0;
        _wobbleRot.Angle = 0.0;
        _wobbleTr.X = 0.0;
        _wobbleTr.Y = 0.0;
        Subpx.End(_cardUnit);
    }

    private void WireMouse()
    {
        _cardUnit.MouseMove += OnCardMouseMove;
        _cardUnit.MouseDown += OnCardMouseDown;
        _cardUnit.MouseUp += OnCardMouseUp;
        _cardUnit.LostMouseCapture += (_, _) => EndDrag();
        _cardUnit.MouseWheel += OnCardMouseWheel;
        _cardUnit.MouseEnter += (_, _) => NotifyHoverActivity();
        _cardUnit.MouseLeave += (_, _) => ScheduleHoverCheck();
    }

    private int HitCropZone(Point ptCard)
    {
        if (_locked) return -1;
        double w = _cardUnit.Width;
        double h = _cardUnit.Height;
        const double cornerTol = 11.0;
        const double edgeTol = 6.5;

        bool nearL = ptCard.X <= cornerTol;
        bool nearR = ptCard.X >= w - cornerTol;
        bool nearT = ptCard.Y <= cornerTol;
        bool nearB = ptCard.Y >= h - cornerTol;

        if (nearL && nearT) return 0;
        if (nearR && nearT) return 2;
        if (nearR && nearB) return 4;
        if (nearL && nearB) return 6;

        if (ptCard.Y <= edgeTol) return 1;
        if (ptCard.X >= w - edgeTol) return 3;
        if (ptCard.Y >= h - edgeTol) return 5;
        if (ptCard.X <= edgeTol) return 7;
        return -1;
    }

    private static Cursor CursorForZone(int z) => z switch
    {
        0 or 4 => Cursors.SizeNWSE,
        2 or 6 => Cursors.SizeNESW,
        1 or 5 => Cursors.SizeNS,
        3 or 7 => Cursors.SizeWE,
        _ => Cursors.SizeAll
    };

    private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing) return;

        bool menuWasOpen = IsContextMenuOpen;
        CloseContextMenu();
        RaiseToFrontOfStickerBand();
        _host.Focus();

        if (e.ChangedButton == MouseButton.Right)
        {
            Win32.GetCursorPos(out _rightDownScreenPt);
            _rightArmed = true;
            _cardUnit.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (menuWasOpen && e.ChangedButton == MouseButton.Left)
        {
            e.Handled = true;
            return;
        }

        if (_locked)
            return;

        if (_morphing)
        {
            StopMorph();
            SyncRestingLayoutAndWindow();
        }
        StopInnerZoomAnim();
        if (_outerZoomTicking)
            StopOuterZoomAnim(syncResting: false);

        _downStageDip = e.GetPosition(_host.Root);

        if (e.ChangedButton == MouseButton.Middle)
        {
            StopResetAnim();
            _dragMode = 3;
            _origCrop = _crop;
            _cardUnit.Cursor = Cursors.ScrollAll;
            _cardUnit.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            if (e.ClickCount == 2)
            {
                ResetCropAndZoom();
                e.Handled = true;
                return;
            }

            StopResetAnim();
            Point pt = e.GetPosition(_cardUnit);
            int zone = HitCropZone(pt);
            _origCardDipX = Canvas.GetLeft(_cardUnit);
            _origCardDipY = Canvas.GetTop(_cardUnit);
            _origCardPxX = _cardPxX;
            _origCardPxY = _cardPxY;
            _origCrop = _crop;

            if (zone >= 0)
            {
                _dragMode = 2;
                _cropDir = zone;
                _cardUnit.Cursor = CursorForZone(zone);
            }
            else
            {
                _dragMode = 1;
                _cardUnit.Cursor = Cursors.SizeAll;
            }

            _cardUnit.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_closing) return;

        if (_dragMode == 0)
        {
            if (_locked)
            {
                _cardUnit.Cursor = Cursors.Arrow;
                return;
            }
            int z = HitCropZone(e.GetPosition(_cardUnit));
            _cardUnit.Cursor = z >= 0 ? CursorForZone(z) : Cursors.SizeAll;
            return;
        }

        Point curStageDip = e.GetPosition(_host.Root);
        double dxDip = curStageDip.X - _downStageDip.X;
        double dyDip = curStageDip.Y - _downStageDip.Y;
        double ws = WinScale();
        double dxPx = dxDip * ws;
        double dyPx = dyDip * ws;

        if (_dragMode == 1)
        {
            double cardLeftDip = Math.Round((_origCardDipX + dxDip) * ws) / ws;
            double cardTopDip = Math.Round((_origCardDipY + dyDip) * ws) / ws;
            _curOuterCardX = _winPxX + cardLeftDip * ws;
            _curOuterCardY = _winPxY + cardTopDip * ws;
            _cardPxX = (int) Math.Round(_curOuterCardX);
            _cardPxY = (int) Math.Round(_curOuterCardY);

            int cardWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
            int cardHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));
            if (!_host.CoversVirtualDesktop)
            {
                EnsureStageCoversBoundsIfMultiMonitor(_curOuterCardX, _curOuterCardY, cardWpx, cardHpx, ws);
                cardLeftDip = (_curOuterCardX - _winPxX) / ws;
                cardTopDip = (_curOuterCardY - _winPxY) / ws;
            }
            RefreshMonitorWorkBoundsCache(_cardPxX + cardWpx / 2, _cardPxY + 16);

            Canvas.SetLeft(_cardUnit, cardLeftDip);
            Canvas.SetTop(_cardUnit, cardTopDip);
            PositionSideIslands(ws, cardLeftDip, cardTopDip, cardWpx);
            return;
        }

        if (_dragMode == 3)
        {
            double maxX = Math.Max(0.0, _imgPxW - _origCrop.Width);
            double maxY = Math.Max(0.0, _imgPxH - _origCrop.Height);
            double nx = Math.Clamp(_origCrop.X - dxPx / _scale, 0.0, maxX);
            double ny = Math.Clamp(_origCrop.Y - dyPx / _scale, 0.0, maxY);
            _crop = new Rect(nx, ny, _origCrop.Width, _origCrop.Height);
            ApplyCardVisualMetrics(ws);
            return;
        }

        if (_dragMode == 2)
        {
            double dSrcX = dxPx / _scale;
            double dSrcY = dyPx / _scale;
            double minSrcW = Math.Min(_imgPxW, Math.Max(8.0, 36.0 / _scale));
            double minSrcH = Math.Min(_imgPxH, Math.Max(8.0, 36.0 / _scale));

            double l = _origCrop.Left;
            double t = _origCrop.Top;
            double r = _origCrop.Right;
            double b = _origCrop.Bottom;

            bool moveL = _cropDir is 0 or 6 or 7;
            bool moveR = _cropDir is 2 or 3 or 4;
            bool moveT = _cropDir is 0 or 1 or 2;
            bool moveB = _cropDir is 4 or 5 or 6;

            if (moveL) l = Math.Clamp(_origCrop.Left + dSrcX, 0.0, r - minSrcW);
            if (moveR) r = Math.Clamp(_origCrop.Right + dSrcX, l + minSrcW, _imgPxW);
            if (moveT) t = Math.Clamp(_origCrop.Top + dSrcY, 0.0, b - minSrcH);
            if (moveB) b = Math.Clamp(_origCrop.Bottom + dSrcY, t + minSrcH, _imgPxH);

            _crop = new Rect(l, t, Math.Max(1.0, r - l), Math.Max(1.0, b - t));
            double exactCardX = _origCardPxX + (l - _origCrop.Left) * _scale;
            double exactCardY = _origCardPxY + (t - _origCrop.Top) * _scale;
            _curOuterCardX = exactCardX;
            _curOuterCardY = exactCardY;
            _cardPxX = (int) Math.Round(exactCardX);
            _cardPxY = (int) Math.Round(exactCardY);

            ApplyCardVisualMetrics(ws);
            int cardWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
            int cardHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));
            EnsureStageCoversBoundsIfMultiMonitor(exactCardX, exactCardY, cardWpx, cardHpx, ws);
            RefreshMonitorWorkBoundsCache(_cardPxX + cardWpx / 2, _cardPxY + 16);

            double cardLeftDip = (exactCardX - _winPxX) / ws;
            double cardTopDip = (exactCardY - _winPxY) / ws;
            Canvas.SetLeft(_cardUnit, cardLeftDip);
            Canvas.SetTop(_cardUnit, cardTopDip);
            PositionSideIslands(ws, cardLeftDip, cardTopDip, cardWpx);
        }
    }

    private void OnCardMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right && _rightArmed)
        {
            _rightArmed = false;
            if (_cardUnit.IsMouseCaptured && _dragMode == 0)
                _cardUnit.ReleaseMouseCapture();

            if (Win32.GetCursorPos(out var upPt) &&
                Math.Abs(upPt.X - _rightDownScreenPt.X) < 14 &&
                Math.Abs(upPt.Y - _rightDownScreenPt.Y) < 14)
            {
                OpenStickerContextMenu();
            }
            e.Handled = true;
            return;
        }

        if (_dragMode == 0) return;
        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        _rightArmed = false;
        if (_dragMode == 0)
        {
            if (_cardUnit.IsMouseCaptured)
                _cardUnit.ReleaseMouseCapture();
            return;
        }
        _dragMode = 0;
        if (_cardUnit.IsMouseCaptured)
            _cardUnit.ReleaseMouseCapture();
        SyncRestingLayoutAndWindow();
        _cardUnit.Cursor = _locked ? Cursors.Arrow : Cursors.SizeAll;
        ScheduleHoverCheck();
    }

    private void OnCardMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_closing || _locked || e.Delta == 0) return;
        if (_morphing)
        {
            StopMorph();
            SyncRestingLayoutAndWindow();
        }
        StopResetAnim();

        CloseContextMenu();
        double ws = WinScale();
        double stepPow = e.Delta / 120.0;
        double factor = Math.Pow(1.14, stepPow);
        bool wholeSticker = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        if (wholeSticker)
        {
            StopInnerZoomAnim();

            double baseScale = _outerZoomTicking ? _targetOuterScale : _scale;
            double minWhole = Math.Max(MinZoom, 36.0 / Math.Max(1.0, Math.Min(_crop.Width, _crop.Height)));
            double nextTarget = Math.Clamp(baseScale * factor, minWhole, MaxZoom);
            if (Math.Abs(nextTarget - baseScale) < 1e-5 && !_outerZoomTicking) return;

            if (!_outerZoomTicking)
            {
                _curOuterCardX = _cardPxX;
                _curOuterCardY = _cardPxY;
            }

            double frameExPx = FrameExtraDip() * ws;
            double curCardW = Math.Max(8.0 * ws, _crop.Width * _scale) + frameExPx;
            double curCardH = Math.Max(8.0 * ws, _crop.Height * _scale) + frameExPx;

            Point stagePt = e.GetPosition(_host.Root);
            double curScreenX = _winPxX + stagePt.X * ws;
            double curScreenY = _winPxY + stagePt.Y * ws;
            double anchorRatioX = curCardW > 1.0 ? Math.Clamp((curScreenX - _curOuterCardX) / curCardW, 0.0, 1.0) : 0.5;
            double anchorRatioY = curCardH > 1.0 ? Math.Clamp((curScreenY - _curOuterCardY) / curCardH, 0.0, 1.0) : 0.5;

            double anchorScreenX = _curOuterCardX + curCardW * anchorRatioX;
            double anchorScreenY = _curOuterCardY + curCardH * anchorRatioY;

            double targetCardW = Math.Max(8.0 * ws, _crop.Width * nextTarget) + frameExPx;
            double targetCardH = Math.Max(8.0 * ws, _crop.Height * nextTarget) + frameExPx;

            _targetOuterScale = nextTarget;
            _targetOuterCardX = Math.Round(anchorScreenX - targetCardW * anchorRatioX);
            _targetOuterCardY = Math.Round(anchorScreenY - targetCardH * anchorRatioY);

            if (!(App.TryInst?.Config.AnimUi ?? true))
            {
                StopOuterZoomAnim(syncResting: false);
                _scale = nextTarget;
                _curOuterCardX = _targetOuterCardX;
                _curOuterCardY = _targetOuterCardY;
                _cardPxX = (int) _targetOuterCardX;
                _cardPxY = (int) _targetOuterCardY;
                SyncRestingLayoutAndWindow();
            }
            else
            {
                EnsureStageCoversBoundsIfMultiMonitor(_targetOuterCardX, _targetOuterCardY, targetCardW, targetCardH, ws);
                RefreshMonitorWorkBoundsCache((int) Math.Round(_targetOuterCardX + targetCardW * 0.5), (int) Math.Round(_targetOuterCardY + 16));

                if (!_outerZoomTicking)
                {
                    _outerZoomTicking = true;
                    _outerZoomLastTicks = Stopwatch.GetTimestamp();
                    CompositionTarget.Rendering += OnOuterZoomFrame;
                }
            }
        }
        else
        {
            if (_outerZoomTicking)
                StopOuterZoomAnim(syncResting: false);

            Point ptView = e.GetPosition(_viewport);
            double uX = _viewport.Width > 1 ? Math.Clamp(ptView.X / _viewport.Width, 0.0, 1.0) : 0.5;
            double uY = _viewport.Height > 1 ? Math.Clamp(ptView.Y / _viewport.Height, 0.0, 1.0) : 0.5;

            double viewPxW = _innerZoomTicking ? _zoomFixedViewPxW : (_crop.Width * _scale);
            double viewPxH = _innerZoomTicking ? _zoomFixedViewPxH : (_crop.Height * _scale);
            double minInnerScale = Math.Max(MinZoom, Math.Max(viewPxW / _imgPxW, viewPxH / _imgPxH));

            double baseTarget = _innerZoomTicking ? _targetInnerScale : _scale;
            double nextTarget = Math.Clamp(baseTarget * factor, minInnerScale, MaxZoom);

            _zoomFixedViewPxW = viewPxW;
            _zoomFixedViewPxH = viewPxH;
            _zoomAnchorUx = uX;
            _zoomAnchorUy = uY;
            _zoomFocusSrcX = _crop.X + _crop.Width * uX;
            _zoomFocusSrcY = _crop.Y + _crop.Height * uY;
            _targetInnerScale = nextTarget;

            if (!(App.TryInst?.Config.AnimUi ?? true))
            {
                ApplyInnerZoomScale(nextTarget, ws);
            }
            else if (!_innerZoomTicking)
            {
                _innerZoomTicking = true;
                _innerZoomLastTicks = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += OnInnerZoomFrame;
            }
        }

        SyncMenuState();
        e.Handled = true;
    }

    private void OnInnerZoomFrame(object? sender, EventArgs e)
    {
        if (!_innerZoomTicking || _closing)
        {
            StopInnerZoomAnim();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _innerZoomLastTicks) / (double) Stopwatch.Frequency, 0.0005, 0.04);
        _innerZoomLastTicks = now;

        double alpha = 1.0 - Math.Exp(-26.0 * dt);
        double next = _scale + (_targetInnerScale - _scale) * alpha;

        if (Math.Abs(_targetInnerScale - next) < 0.0012)
        {
            ApplyInnerZoomScale(_targetInnerScale, WinScale());
            StopInnerZoomAnim();
            return;
        }

        ApplyInnerZoomScale(next, WinScale());
    }

    private void ApplyInnerZoomScale(double nextScale, double ws)
    {
        double nextCropW = Math.Min(_imgPxW, _zoomFixedViewPxW / nextScale);
        double nextCropH = Math.Min(_imgPxH, _zoomFixedViewPxH / nextScale);
        double nextCropX = Math.Clamp(_zoomFocusSrcX - nextCropW * _zoomAnchorUx, 0.0, Math.Max(0.0, _imgPxW - nextCropW));
        double nextCropY = Math.Clamp(_zoomFocusSrcY - nextCropH * _zoomAnchorUy, 0.0, Math.Max(0.0, _imgPxH - nextCropH));

        _scale = nextScale;
        _crop = new Rect(nextCropX, nextCropY, nextCropW, nextCropH);
        ApplyCardVisualMetrics(ws);
    }

    private void StopInnerZoomAnim()
    {
        if (!_innerZoomTicking) return;
        _innerZoomTicking = false;
        CompositionTarget.Rendering -= OnInnerZoomFrame;
    }

    private void OnOuterZoomFrame(object? sender, EventArgs e)
    {
        if (!_outerZoomTicking || _closing)
        {
            StopOuterZoomAnim(syncResting: false);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _outerZoomLastTicks) / (double) Stopwatch.Frequency, 0.0005, 0.04);
        _outerZoomLastTicks = now;

        double ws = WinScale();
        double alpha = 1.0 - Math.Exp(-24.0 * dt);

        double nextScale = _scale + (_targetOuterScale - _scale) * alpha;
        double nextX = _curOuterCardX + (_targetOuterCardX - _curOuterCardX) * alpha;
        double nextY = _curOuterCardY + (_targetOuterCardY - _curOuterCardY) * alpha;

        double frameExPx = FrameExtraDip() * ws;
        double nextW = Math.Max(8.0 * ws, _crop.Width * nextScale) + frameExPx;
        double targetW = Math.Max(8.0 * ws, _crop.Width * _targetOuterScale) + frameExPx;

        if (Math.Abs(_targetOuterScale - nextScale) < 0.0006 &&
            Math.Abs(targetW - nextW) < 0.08 &&
            Math.Abs(_targetOuterCardX - nextX) < 0.06 &&
            Math.Abs(_targetOuterCardY - nextY) < 0.06)
        {
            _scale = _targetOuterScale;
            _curOuterCardX = _targetOuterCardX;
            _curOuterCardY = _targetOuterCardY;
            _cardPxX = (int) _targetOuterCardX;
            _cardPxY = (int) _targetOuterCardY;

            _outerZoomTicking = false;
            CompositionTarget.Rendering -= OnOuterZoomFrame;

            ApplyOuterZoomVisualFrame(ws, _curOuterCardX, _curOuterCardY);
            return;
        }

        _scale = nextScale;
        _curOuterCardX = nextX;
        _curOuterCardY = nextY;
        _cardPxX = (int) Math.Round(nextX);
        _cardPxY = (int) Math.Round(nextY);
        ApplyOuterZoomVisualFrame(ws, nextX, nextY);
    }

    private void ApplyOuterZoomVisualFrame(double ws, double cardXpx, double cardYpx)
    {
        ApplyCardVisualMetrics(ws);
        double cardLeftDip = (cardXpx - _winPxX) / ws;
        double cardTopDip = (cardYpx - _winPxY) / ws;
        Canvas.SetLeft(_cardUnit, cardLeftDip);
        Canvas.SetTop(_cardUnit, cardTopDip);
        PositionSideIslands(ws, cardLeftDip, cardTopDip, Math.Max(16, (int) Math.Round(_cardUnit.Width * ws)));
    }

    private void StopOuterZoomAnim(bool syncResting)
    {
        if (_outerZoomTicking)
        {
            _outerZoomTicking = false;
            CompositionTarget.Rendering -= OnOuterZoomFrame;
            _cardPxX = (int) Math.Round(_curOuterCardX);
            _cardPxY = (int) Math.Round(_curOuterCardY);
            _curOuterCardX = _cardPxX;
            _curOuterCardY = _cardPxY;
        }

        if (syncResting && !_closing)
            SyncRestingLayoutAndWindow();
    }

    internal void StartSmoothResetTo100()
    {
        double ws = WinScale();
        double frameExPx = FrameExtraDip() * ws;

        double curViewW = Math.Max(1.0, _crop.Width * _scale);
        double curViewH = Math.Max(1.0, _crop.Height * _scale);
        double curCardW = curViewW + frameExPx;
        double curCardH = curViewH + frameExPx;

        double curX = _resetTicking || _outerZoomTicking ? _curOuterCardX : _cardPxX;
        double curY = _resetTicking || _outerZoomTicking ? _curOuterCardY : _cardPxY;
        double cx = curX + curCardW * 0.5;
        double cy = curY + curCardH * 0.5;

        double targetCardW = _imgPxW + frameExPx;
        double targetCardH = _imgPxH + frameExPx;
        double targetX = Math.Round(cx - targetCardW * 0.5);
        double targetY = Math.Round(cy - targetCardH * 0.5);

        RefreshMonitorWorkBoundsCache((int) Math.Round(cx), (int) Math.Round(cy));
        if (_hasCachedWork)
        {
            int marginPx = (int) Math.Round(8.0 * ws);
            int workW = Math.Max(64, _cachedWorkR - _cachedWorkL);
            int workH = Math.Max(64, _cachedWorkB - _cachedWorkT);
            if (targetCardW <= workW - marginPx * 2)
                targetX = Math.Clamp(targetX, _cachedWorkL + marginPx, _cachedWorkR - targetCardW - marginPx);
            if (targetCardH <= workH - marginPx * 2)
                targetY = Math.Clamp(targetY, _cachedWorkT + marginPx, _cachedWorkB - targetCardH - marginPx);
        }

        bool alreadyAt100 =
            Math.Abs(_scale - 1.0) < 0.0008 &&
            Math.Abs(_crop.X) < 0.25 &&
            Math.Abs(_crop.Y) < 0.25 &&
            Math.Abs(_crop.Width - _imgPxW) < 0.25 &&
            Math.Abs(_crop.Height - _imgPxH) < 0.25 &&
            Math.Abs(curX - targetX) < 0.5 &&
            Math.Abs(curY - targetY) < 0.5;

        if (alreadyAt100 || !(App.TryInst?.Config.AnimUi ?? true))
        {
            StopResetAnim();
            _crop = new Rect(0, 0, _imgPxW, _imgPxH);
            _scale = 1.0;
            _cardPxX = (int) targetX;
            _cardPxY = (int) targetY;
            SyncRestingLayoutAndWindow();
            return;
        }

        EnsureStageCoversBoundsIfMultiMonitor(targetX, targetY, targetCardW, targetCardH, ws);

        _resetScale0 = _scale;
        _resetCardX0 = curX;
        _resetCardY0 = curY;
        _resetCardX1 = targetX;
        _resetCardY1 = targetY;
        _resetViewW0 = curViewW;
        _resetViewH0 = curViewH;
        _resetOffX0 = _crop.X * _scale;
        _resetOffY0 = _crop.Y * _scale;
        _resetStartTicks = Stopwatch.GetTimestamp();

        if (!_resetTicking)
        {
            _resetTicking = true;
            CompositionTarget.Rendering += OnResetAnimFrame;
        }
    }

    private void OnResetAnimFrame(object? sender, EventArgs e)
    {
        if (!_resetTicking || _closing)
        {
            StopResetAnim();
            return;
        }

        double t = Math.Clamp((Stopwatch.GetTimestamp() - _resetStartTicks) / (Stopwatch.Frequency * 0.30), 0.0, 1.0);
        double ws = WinScale();

        if (t >= 1.0)
        {
            StopResetAnim();
            _crop = new Rect(0, 0, _imgPxW, _imgPxH);
            _scale = 1.0;
            _curOuterCardX = _resetCardX1;
            _curOuterCardY = _resetCardY1;
            _cardPxX = (int) _resetCardX1;
            _cardPxY = (int) _resetCardY1;
            SyncRestingLayoutAndWindow();
            SyncMenuState();
            return;
        }

        double k = Md3EmphasizedEase.EvalDecel(t);

        double nextScale = Math.Max(MinZoom, _resetScale0 + (1.0 - _resetScale0) * k);
        double nextViewW = _resetViewW0 + (_imgPxW - _resetViewW0) * k;
        double nextViewH = _resetViewH0 + (_imgPxH - _resetViewH0) * k;
        double nextOffX = _resetOffX0 * (1.0 - k);
        double nextOffY = _resetOffY0 * (1.0 - k);

        double cropW = Math.Clamp(nextViewW / nextScale, 1.0, _imgPxW);
        double cropH = Math.Clamp(nextViewH / nextScale, 1.0, _imgPxH);
        double cropX = Math.Clamp(nextOffX / nextScale, 0.0, Math.Max(0.0, _imgPxW - cropW));
        double cropY = Math.Clamp(nextOffY / nextScale, 0.0, Math.Max(0.0, _imgPxH - cropH));

        double nextX = _resetCardX0 + (_resetCardX1 - _resetCardX0) * k;
        double nextY = _resetCardY0 + (_resetCardY1 - _resetCardY0) * k;

        _scale = nextScale;
        _crop = new Rect(cropX, cropY, cropW, cropH);
        _curOuterCardX = nextX;
        _curOuterCardY = nextY;
        _cardPxX = (int) Math.Round(nextX);
        _cardPxY = (int) Math.Round(nextY);

        ApplyOuterZoomVisualFrame(ws, nextX, nextY);
    }

    private void StopResetAnim()
    {
        if (!_resetTicking) return;
        _resetTicking = false;
        CompositionTarget.Rendering -= OnResetAnimFrame;
        _cardPxX = (int) Math.Round(_curOuterCardX);
        _cardPxY = (int) Math.Round(_curOuterCardY);
    }

    private void AnimateClose()
    {
        if (_closing) return;
        _closing = true;
        StopMorph();
        StopResetAnim();
        StopInnerZoomAnim();
        StopOuterZoomAnim(syncResting: false);
        StopHoverCheckTimer();
        CloseContextMenu();
        SetIslandsOpen(false, immediate: false);
        Active.Remove(this);
        _host?.PollPassThrough();

        if (!(App.TryInst?.Config.AnimUi ?? true))
        {
            CloseImmediate();
            return;
        }

        _stage.IsHitTestVisible = false;
        Subpx.Begin(_cardUnit);
        var ease = Md3AccelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(150);
        _wobbleSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.90, dur) { EasingFunction = ease });
        _wobbleSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.90, dur) { EasingFunction = ease });
        var fade = new DoubleAnimation(1.0, 0.0, dur) { EasingFunction = ease };
        fade.Completed += (_, _) => CloseImmediate();
        _cardUnit.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void CloseImmediate()
    {
        _closing = true;
        StopMorph();
        StopResetAnim();
        StopInnerZoomAnim();
        StopOuterZoomAnim(syncResting: false);
        StopHoverCheckTimer();
        CloseContextMenu();
        Active.Remove(this);
        _imgElem.Source = null;
        _host?.DetachItem(this);
    }
}
