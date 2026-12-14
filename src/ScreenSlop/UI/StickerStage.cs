using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ScreenSlop;

internal sealed partial class StickerWin
{
    private sealed class StickerStageHost : Window
    {
        public IntPtr Hwnd { get; private set; }
        public readonly Canvas Root = new() { Background = null, ClipToBounds = false };
        public readonly List<StickerWin> Items = new();
        public StickerWin? ActiveItem;

        public int WinPxX, WinPxY, WinPxW, WinPxH;
        public bool CoversVirtualDesktop;
        public bool HostUncloaked;

        private readonly bool _isTopBand;
        private IntPtr _origWndProc;
        private Win32.WndProcDelegate? _subProcDel;
        private DispatcherTimer? _hitTimer;
        private bool _isPassThrough;
        private int _zCounter = 10;

        private int _layoutStamp = 1;
        private bool _hasPollCache;
        private Win32.POINT _lastPollPt;
        private int _lastPollStamp;
        private int _lastTopStamp;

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

        public void MarkLayoutDirty() { unchecked { _layoutStamp++; } } // statement block beats CS0201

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

            _subProcDel = (h, m, w, l) => Win32.KeepLayeredWndProc(_origWndProc, h, m, w, l);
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

        private IntPtr StageWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Win32.WM_NCCALCSIZE && wParam != IntPtr.Zero)
            {
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == Win32.WM_GETMINMAXINFO && lParam != IntPtr.Zero)
            {
                unsafe
                {
                    var mmi = (Win32.MINMAXINFO*) lParam;
                    mmi->ptMaxSize.X = 32767;
                    mmi->ptMaxSize.Y = 32767;
                    mmi->ptMaxTrackSize.X = 32767;
                    mmi->ptMaxTrackSize.Y = 32767;
                }
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == Win32.WM_DPICHANGED && lParam != IntPtr.Zero)
            {
                MarkLayoutDirty();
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
            int vw = Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

            WinPxX = vx;
            WinPxY = vy;
            WinPxW = vw;
            WinPxH = vh;
            CoversVirtualDesktop = true;
            MarkLayoutDirty();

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
                MarkLayoutDirty();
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
            MarkLayoutDirty();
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
            MarkLayoutDirty();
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
            MarkLayoutDirty();
        }

        public void ScheduleDestroyIfEmpty()
        {
            if (Items.Count > 0)
            {
                PollPassThrough(force: true);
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
                PollPassThrough(force: true);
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
            PollPassThrough(force: true);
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

        public void PollPassThrough(bool force = false)
        {
            if (Hwnd == IntPtr.Zero || !HostUncloaked) return;

            for (int i = Items.Count - 1; i >= 0; i--)
            {
                var it = Items[i];
                if (!it._closing && !it._cloakedWaiting && (it._dragMode != 0 || it._rightArmed || it._morphing))
                {
                    _hasPollCache = false;
                    SetPassThrough(false);
                    return;
                }
            }

            if (!Win32.GetCursorPos(out var pt))
            {
                _hasPollCache = false;
                SetPassThrough(true);
                return;
            }

            int topStamp = !_isTopBand && TopHost is { HostUncloaked: true } th0 ? th0._layoutStamp : -1;
            if (!force &&
                _hasPollCache &&
                pt.X == _lastPollPt.X &&
                pt.Y == _lastPollPt.Y &&
                _layoutStamp == _lastPollStamp &&
                topStamp == _lastTopStamp)
            {
                return;
            }

            _hasPollCache = true;
            _lastPollPt = pt;
            _lastPollStamp = _layoutStamp;
            _lastTopStamp = topStamp;

            bool occludedByTopBand = !_isTopBand && TopHost is { HostUncloaked: true } th && th.HitVisibleItem(pt) != null;
            StickerWin? hit = occludedByTopBand ? null : HitVisibleItem(pt);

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

        if (NormalHost == null || NormalHost.Hwnd == IntPtr.Zero)
            NormalHost = new StickerStageHost(isTopBand: false, refPxX, refPxY);
        return NormalHost;
    }

    private static readonly BitmapSource NineSliceShadowTex = BakeGaussianShadowNineSlice();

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
                px[(y * sz + x) * 4 + 3] = (byte) Math.Clamp((int) Math.Round(255.0 * maxOpacity * cdf), 0, 255);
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
}
