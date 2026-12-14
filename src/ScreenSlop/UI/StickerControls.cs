using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenSlop;

internal sealed partial class StickerWin
{
    private sealed class FloatingIsland
    {
        public required Button Button;
        public required Border Card;
        public required TextBlock Icon;
        public required ScaleTransform Scale;
        public required TranslateTransform Trans;
    }

    private static readonly BackEase IslandOvershootEase = CreateFrozenBackEase();

    private Rectangle _hoverBridge = null!;
    private Canvas _islandDock = null!;
    private FloatingIsland _islClose = null!;
    private FloatingIsland _islPin = null!;
    private FloatingIsland _islLock = null!;
    private FloatingIsland[] _islands = null!;

    private bool _islandsOnRight = true;
    private bool _islandsOpen;
    private int _islandAnimTok;
    private DispatcherTimer? _hoverCheckTimer;

    private Popup? _ctxPopup;
    private Grid? _ctxCard;
    private ScaleTransform? _ctxScale;
    private TranslateTransform? _ctxTrans;
    private Border? _ctxShadowBd;
    private Border? _ctxBodyBd;

    private TextBlock? _lblMenuPin, _lblMenuLock, _lblMenuBorder, _lblMenuBorderVal;
    private TextBlock? _icoMenuPinChk, _icoMenuLockChk;
    private Slider? _sldMenuBorder;
    private Button? _miPin, _miLock, _miReset, _miCopy, _miEdit, _miSaveAs, _miClose;
    private TextBlock? _txtMiReset, _txtMiCopy, _txtMiEdit, _txtMiSaveAs, _txtMiClose;
    private bool _syncingBorderSld;

    private bool IsContextMenuOpen => _ctxPopup is { IsOpen: true };

    private static BackEase CreateFrozenBackEase()
    {
        var e = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.48 };
        e.Freeze();
        return e;
    }

    private void BuildSideIslandsAndMenu()
    {
        var icons = TryFindResource("FluentIcons") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        // Invisible alpha=1 hover bridge (ONLY active when islands are open so moving across the 8px gap never drops hover)
        _hoverBridge = new Rectangle
        {
            Width = 20,
            Height = 108,
            Fill = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            Visibility = Visibility.Collapsed
        };
        _hoverBridge.MouseEnter += (_, _) => NotifyHoverActivity();
        _hoverBridge.MouseLeave += (_, _) => ScheduleHoverCheck();

        _islandDock = new Canvas
        {
            Width = 34,
            Height = 106,
            Background = null,
            Visibility = Visibility.Collapsed
        };

        _islClose = MakeFloatingIsland(icons, "\uE711", isClose: true, AnimateClose);
        _islPin = MakeFloatingIsland(icons, "\uE718", isClose: false, ToggleTopmost);
        _islLock = MakeFloatingIsland(icons, "\uE785", isClose: false, ToggleLocked);
        _islands = [_islClose, _islPin, _islLock];

        for (int i = 0; i < _islands.Length; i++)
        {
            Canvas.SetLeft(_islands[i].Button, 0);
            Canvas.SetTop(_islands[i].Button, i * 36.0);
            _islandDock.Children.Add(_islands[i].Button);
        }

        // Keep islands BEHIND _cardUnit in Z-order so they physically emerge from behind the sticker's outer edge!
        Panel.SetZIndex(_hoverBridge, 1);
        Panel.SetZIndex(_islandDock, 2);
        Panel.SetZIndex(_cardUnit, 5);

        _stage.Children.Add(_hoverBridge);
        _stage.Children.Add(_islandDock);

        SyncIslandStateVisuals();
        ApplyStickerTheme(App.TryInst?.IsDarkTheme ?? true);
        ApplyStickerLang();
    }

    private FloatingIsland MakeFloatingIsland(FontFamily icons, string glyph, bool isClose, Action onClick)
    {
        var tb = new TextBlock
        {
            FontFamily = icons,
            Text = glyph,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var shadow = BuildNineSliceShadowGrid(outsetDip: 10.0, cornerSliceDip: 14.0, opacity: 0.78);

        var card = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = tb,
            SnapsToDevicePixels = false
        };

        var sc = new ScaleTransform(0.68, 0.68);
        var tr = new TranslateTransform(-22, 0);
        var tg = new TransformGroup();
        tg.Children.Add(sc);
        tg.Children.Add(tr);

        var root = new Grid
        {
            Width = 30,
            Height = 30,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = tg
        };
        root.Children.Add(shadow);
        root.Children.Add(card);

        var btn = new Button
        {
            Width = 30,
            Height = 30,
            OverridesDefaultStyle = true,
            FocusVisualStyle = null,
            Focusable = false,
            Cursor = Cursors.Hand,
            Opacity = 0.0,
            IsHitTestVisible = false,
            Content = root
        };
        var tpl = new ControlTemplate(typeof(Button));
        tpl.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        btn.Template = tpl;

        var isl = new FloatingIsland
        {
            Button = btn,
            Card = card,
            Icon = tb,
            Scale = sc,
            Trans = tr
        };

        btn.MouseEnter += (_, _) =>
        {
            NotifyHoverActivity();
            ApplyIslandHoverVisual(isl, over: true, isClose: isClose);
        };
        btn.MouseLeave += (_, _) =>
        {
            ApplyIslandHoverVisual(isl, over: false, isClose: isClose);
            ScheduleHoverCheck();
        };
        btn.Click += (_, e) => { e.Handled = true; onClick(); };

        return isl;
    }

    private void ApplyIslandHoverVisual(FloatingIsland isl, bool over, bool isClose)
    {
        bool dark = App.TryInst?.IsDarkTheme ?? true;
        if (over && isClose)
        {
            isl.Card.Background = new SolidColorBrush(Color.FromRgb(214, 48, 56));
            isl.Card.BorderBrush = new SolidColorBrush(Color.FromRgb(236, 92, 98));
            isl.Icon.Foreground = Brushes.White;
            return;
        }

        Color baseBg = dark ? Color.FromRgb(36, 40, 49) : Color.FromRgb(250, 251, 254);
        Color hovBg = dark ? Color.FromRgb(52, 58, 70) : Color.FromRgb(236, 240, 248);
        Color bdCol = dark ? Color.FromArgb(110, 120, 130, 148) : Color.FromArgb(140, 184, 192, 206);

        isl.Card.Background = new SolidColorBrush(over ? hovBg : baseBg);
        isl.Card.BorderBrush = new SolidColorBrush(bdCol);
        SyncIslandStateVisuals();
    }

    private void PositionSideIslands(double ws, double cardLeftDip, double cardTopDip, int cardWpx)
    {
        // Auto-flip to left outer flank if sticker sits within 50 DIP of the monitor's right edge
        if (!_hasCachedWork)
            RefreshMonitorWorkBoundsCache(_cardPxX + cardWpx / 2, _cardPxY + 16);

        bool placeRight = true;
        if (_hasCachedWork)
        {
            int neededRightPx = (int) Math.Ceiling(44.0 * ws);
            if (_cardPxX + cardWpx + neededRightPx > _cachedWorkR &&
                _cardPxX - neededRightPx >= _cachedWorkL)
            {
                placeRight = false;
            }
        }

        bool prevOnRight = _islandsOnRight;
        _islandsOnRight = placeRight;
        double cardW = _cardUnit.Width;
        const double gap = 8.0;
        const double islW = 30.0;

        double dockX = placeRight ? (cardLeftDip + cardW + gap) : (cardLeftDip - gap - islW);
        double dockY = cardTopDip + 2.0;

        Canvas.SetLeft(_islandDock, dockX);
        Canvas.SetTop(_islandDock, dockY);

        double bridgeX = placeRight ? (cardLeftDip + cardW - 2.0) : (dockX + islW - 4.0);
        Canvas.SetLeft(_hoverBridge, bridgeX);
        Canvas.SetTop(_hoverBridge, cardTopDip);
        _hoverBridge.Width = gap + 8.0;
        _hoverBridge.Height = Math.Max(104.0, Math.Min(_cardUnit.Height, 112.0));

        if (prevOnRight != placeRight && _islandsOpen && !_closing)
        {
            foreach (var isl in _islands)
                isl.Button.Opacity = 0.0;
            _islandsOpen = false;
            SetIslandsOpen(true, immediate: false);
        }
    }

    private void NotifyHoverActivity()
    {
        _hoverCheckTimer?.Stop();
        if (!_closing && !_morphing)
            SetIslandsOpen(true, immediate: false);
    }

    private void ScheduleHoverCheck()
    {
        if (_closing) return;
        if (_hoverCheckTimer == null)
        {
            _hoverCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
            _hoverCheckTimer.Tick += (_, _) =>
            {
                _hoverCheckTimer.Stop();
                if (_closing || _dragMode != 0 || IsContextMenuOpen) return;
                if (IsPointerOverStickerOrIslands()) return;
                SetIslandsOpen(false, immediate: false);
            };
        }
        _hoverCheckTimer.Stop();
        _hoverCheckTimer.Start();
    }

    private void StopHoverCheckTimer() => _hoverCheckTimer?.Stop();

    private bool IsPointerOverStickerOrIslands()
    {
        if (IsCursorInInteractiveBounds()) return true;
        if (_cardUnit.IsMouseOver || _hoverBridge.IsMouseOver) return true;
        foreach (var isl in _islands)
            if (isl.Button.IsMouseOver) return true;
        return false;
    }

    private void SetIslandsOpen(bool open, bool immediate)
    {
        if (_islandsOpen == open && !immediate) return;
        _islandsOpen = open;
        int tok = ++_islandAnimTok;

        double tuckedX = _islandsOnRight ? -26.0 : 26.0;
        bool doAnim = !immediate && (App.TryInst?.Config.AnimUi ?? true);

        if (open)
        {
            _hoverBridge.Visibility = Visibility.Visible;
            _islandDock.Visibility = Visibility.Visible;

            for (int i = 0; i < _islands.Length; i++)
            {
                var isl = _islands[i];
                isl.Button.IsHitTestVisible = true;

                if (!doAnim)
                {
                    isl.Button.BeginAnimation(OpacityProperty, null);
                    isl.Trans.BeginAnimation(TranslateTransform.XProperty, null);
                    isl.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    isl.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    isl.Button.Opacity = 1.0;
                    isl.Trans.X = 0.0;
                    isl.Scale.ScaleX = 1.0;
                    isl.Scale.ScaleY = 1.0;
                    continue;
                }

                var delay = TimeSpan.FromMilliseconds(i * 34);
                var dur = TimeSpan.FromMilliseconds(265);

                if (isl.Button.Opacity < 0.05)
                {
                    isl.Trans.BeginAnimation(TranslateTransform.XProperty, null);
                    isl.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    isl.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    isl.Trans.X = tuckedX;
                    isl.Scale.ScaleX = 0.65;
                    isl.Scale.ScaleY = 0.65;
                }

                isl.Button.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(145))
                {
                    BeginTime = delay,
                    EasingFunction = Md3DecelEase.Shared
                });
                isl.Trans.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0.0, dur)
                {
                    BeginTime = delay,
                    EasingFunction = IslandOvershootEase
                });
                isl.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur)
                {
                    BeginTime = delay,
                    EasingFunction = IslandOvershootEase
                });
                isl.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur)
                {
                    BeginTime = delay,
                    EasingFunction = IslandOvershootEase
                });
            }
        }
        else
        {
            _hoverBridge.Visibility = Visibility.Collapsed;

            for (int i = 0; i < _islands.Length; i++)
            {
                var isl = _islands[i];
                isl.Button.IsHitTestVisible = false;

                if (!doAnim)
                {
                    isl.Button.BeginAnimation(OpacityProperty, null);
                    isl.Trans.BeginAnimation(TranslateTransform.XProperty, null);
                    isl.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    isl.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    isl.Button.Opacity = 0.0;
                    isl.Trans.X = tuckedX;
                    isl.Scale.ScaleX = 0.65;
                    isl.Scale.ScaleY = 0.65;
                    if (i == _islands.Length - 1)
                        _islandDock.Visibility = Visibility.Collapsed;
                    continue;
                }

                var delay = TimeSpan.FromMilliseconds(i * 22);
                var dur = TimeSpan.FromMilliseconds(175);
                var ease = Md3AccelEase.Shared;

                var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
                {
                    BeginTime = delay,
                    EasingFunction = ease
                };
                if (i == _islands.Length - 1)
                {
                    fade.Completed += (_, _) =>
                    {
                        if (_islandAnimTok == tok && !_islandsOpen)
                            _islandDock.Visibility = Visibility.Collapsed;
                    };
                }

                isl.Button.BeginAnimation(OpacityProperty, fade);
                isl.Trans.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(tuckedX, dur) { BeginTime = delay, EasingFunction = ease });
                isl.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.68, dur) { BeginTime = delay, EasingFunction = ease });
                isl.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.68, dur) { BeginTime = delay, EasingFunction = ease });
            }
        }
    }

    private void ToggleTopmost()
    {
        _pinTop = !_pinTop;
        Topmost = _pinTop;
        if (Hwnd != IntPtr.Zero)
        {
            Win32.SetWindowPos(Hwnd, _pinTop ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
        SyncIslandStateVisuals();
        SyncMenuState();
    }

    private void ToggleLocked()
    {
        _locked = !_locked;
        if (_locked) EndDrag();
        _cardUnit.Cursor = _locked ? Cursors.Arrow : Cursors.SizeAll;
        SyncIslandStateVisuals();
        SyncMenuState();
    }

    private void SetBorderSizeDip(int nextBorder)
    {
        nextBorder = Math.Clamp(nextBorder, 0, 16);
        if (nextBorder == _borderDip) return;

        StopResetAnim();
        StopOuterZoomAnim(syncResting: false);
        double ws = WinScale();
        double oldExPx = FrameExtraDip() * ws;
        _borderDip = nextBorder;
        double newExPx = FrameExtraDip() * ws;

        int deltaHalf = (int) Math.Round((newExPx - oldExPx) * 0.5);
        _cardPxX -= deltaHalf;
        _cardPxY -= deltaHalf;
        SyncRestingLayoutAndWindow();

        if (App.TryInst != null)
        {
            App.TryInst.Config.StickerBorderSize = _borderDip;
            App.TryInst.Config.Save();
        }
        SyncMenuState();
    }

    private void ResetCropAndZoom()
    {
        if (_locked) return;
        StopInnerZoomAnim();
        StopOuterZoomAnim(syncResting: false);
        StartSmoothResetTo100();
        SyncMenuState();
    }

    private BitmapSource ExtractVisibleCroppedBitmap()
    {
        int x = Math.Clamp((int) Math.Round(_crop.X), 0, Math.Max(0, _imgPxW - 1));
        int y = Math.Clamp((int) Math.Round(_crop.Y), 0, Math.Max(0, _imgPxH - 1));
        int w = Math.Clamp((int) Math.Round(_crop.Width), 1, _imgPxW - x);
        int h = Math.Clamp((int) Math.Round(_crop.Height), 1, _imgPxH - y);

        if (x == 0 && y == 0 && w == _imgPxW && h == _imgPxH)
            return _bmp;

        var cb = new CroppedBitmap(_bmp, new Int32Rect(x, y, w, h));
        cb.Freeze();
        return cb;
    }

    private void CopyCroppedSticker()
    {
        CloseContextMenu();
        Exporter.CopyBitmapToClipboard(ExtractVisibleCroppedBitmap());
    }

    private void EditStickerInBuiltIn()
    {
        CloseContextMenu();
        var cropped = ExtractVisibleCroppedBitmap();
        var rc = GetVisibleCardGlobalPx();
        ScrollEditWin.OpenFromBitmap(cropped, rc);
    }

    private async void SaveStickerAs()
    {
        CloseContextMenu();
        var cfg = App.Inst.Config;
        string defExt = cfg.DefaultExt;
        DateTime now = DateTime.Now;
        var cropped = ExtractVisibleCroppedBitmap();
        var effMeta = _meta is { } m
            ? m with { Width = cropped.PixelWidth, Height = cropped.PixelHeight }
            : new NameFmt.CaptureMeta(cropped.PixelWidth, cropped.PixelHeight, "", "");

        string initDir = NameFmt.ResolveDirectory(cfg, now, isPreview: true, out _, effMeta);
        string initName = NameFmt.ResolveFileName(cfg, now, cfg.AutoIncrement + 1, isPreview: true, out _, effMeta);
        if (!initName.EndsWith(defExt, StringComparison.OrdinalIgnoreCase))
            initName += defExt;

        bool wasTop = _pinTop;
        if (wasTop && Hwnd != IntPtr.Zero)
            Win32.SetWindowPos(Hwnd, Win32.HWND_NOTOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

        var dlg = new SaveFileDialog
        {
            Title = L.S("另存磁贴图像", "Save Sticker As"),
            InitialDirectory = Directory.Exists(initDir) ? initDir : (Directory.Exists(cfg.SaveDir) ? cfg.SaveDir : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            FileName = initName,
            DefaultExt = defExt,
            FilterIndex = Math.Clamp(cfg.ImgFormat, 0, 4) + 1,
            Filter = L.S(
                "PNG 无损图像 (*.png)|*.png|JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP 图像 (*.webp)|*.webp|AVIF 图像 (*.avif)|*.avif|BMP 位图 (*.bmp)|*.bmp",
                "PNG Image (*.png)|*.png|JPEG Image (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP Image (*.webp)|*.webp|AVIF Image (*.avif)|*.avif|BMP Bitmap (*.bmp)|*.bmp")
        };

        bool ok = dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName);
        if (wasTop && Hwnd != IntPtr.Zero)
            Win32.SetWindowPos(Hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

        if (ok)
            await Exporter.SaveBitmapToPathAsync(cropped, dlg.FileName, cfg);
    }

    private void SyncIslandStateVisuals()
    {
        bool dark = App.TryInst?.IsDarkTheme ?? true;
        var accent = new SolidColorBrush(dark ? Color.FromRgb(76, 194, 255) : Color.FromRgb(0, 120, 212));
        accent.Freeze();
        var amber = new SolidColorBrush(dark ? Color.FromRgb(255, 196, 82) : Color.FromRgb(214, 128, 0));
        amber.Freeze();
        var normal = new SolidColorBrush(dark ? Color.FromRgb(236, 240, 248) : Color.FromRgb(32, 36, 44));
        normal.Freeze();

        if (!_islClose.Button.IsMouseOver)
            _islClose.Icon.Foreground = normal;

        _islPin.Icon.Foreground = _pinTop ? accent : normal;
        _islPin.Icon.Opacity = _pinTop ? 1.0 : 0.65;

        _islLock.Icon.Text = _locked ? "\uE72E" : "\uE785";
        _islLock.Icon.Foreground = _locked ? amber : normal;
    }

    internal void ApplyStickerLang()
    {
        _islClose.Button.ToolTip = L.S("关闭磁贴 (Esc)", "Close Sticker (Esc)");
        _islPin.Button.ToolTip = L.S("置顶磁贴", "Always on Top");
        _islLock.Button.ToolTip = L.S("锁定位置与尺寸", "Lock Position & Size");

        if (_lblMenuPin == null) return;
        _lblMenuPin.Text = L.S("置顶显示", "Always on Top");
        _lblMenuLock!.Text = L.S("锁定位置与尺寸", "Lock Position & Size");
        _lblMenuBorder!.Text = L.S("边框大小", "Border Size");
        _txtMiReset!.Text = L.S("重置裁切与 100% 缩放", "Reset Crop & 100% Zoom");
        _txtMiCopy!.Text = L.S("复制当前画面 (Ctrl+C)", "Copy Sticker (Ctrl+C)");
        _txtMiEdit!.Text = L.S("在内置编辑器中打开", "Open in Built-in Editor");
        _txtMiSaveAs!.Text = L.S("另存为...", "Save As...");
        _txtMiClose!.Text = L.S("关闭磁贴 (Esc)", "Close Sticker (Esc)");
    }

    internal void ApplyStickerTheme(bool dark)
    {
        Color baseBg = dark ? Color.FromRgb(36, 40, 49) : Color.FromRgb(250, 251, 254);
        Color bdCol = dark ? Color.FromArgb(110, 120, 130, 148) : Color.FromArgb(140, 184, 192, 206);
        foreach (var isl in _islands)
        {
            isl.Card.Background = new SolidColorBrush(baseBg);
            isl.Card.BorderBrush = new SolidColorBrush(bdCol);
        }
        SyncIslandStateVisuals();

        if (_ctxBodyBd == null || _ctxShadowBd == null) return;
        var mBg = new SolidColorBrush(dark ? Color.FromRgb(38, 41, 49) : Color.FromRgb(249, 250, 253));
        var mBd = new SolidColorBrush(dark ? Color.FromRgb(64, 70, 84) : Color.FromRgb(212, 218, 228));
        _ctxBodyBd.Background = mBg;
        _ctxBodyBd.BorderBrush = mBd;
        _ctxShadowBd.Background = mBg;
    }

    private void EnsureContextMenuBuilt()
    {
        if (_ctxPopup != null) return;

        var icons = TryFindResource("FluentIcons") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        bool dark = App.TryInst?.IsDarkTheme ?? true;

        _miPin = MakeMenuRow(icons, "\uE718", out _lblMenuPin, out _icoMenuPinChk, isToggle: true, ToggleTopmost);
        _miLock = MakeMenuRow(icons, "\uE72E", out _lblMenuLock, out _icoMenuLockChk, isToggle: true, ToggleLocked);

        var borderGrid = new Grid { Margin = new Thickness(12, 6, 12, 8) };
        borderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        borderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdrRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        _lblMenuBorder = new TextBlock { FontSize = 12.5 };
        _lblMenuBorder.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _lblMenuBorderVal = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _lblMenuBorderVal.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        DockPanel.SetDock(_lblMenuBorderVal, Dock.Right);
        hdrRow.Children.Add(_lblMenuBorderVal);
        hdrRow.Children.Add(_lblMenuBorder);
        borderGrid.Children.Add(hdrRow);

        _sldMenuBorder = new Slider
        {
            Minimum = 0,
            Maximum = 16,
            Ticks = [0, 4, 8, 12, 16],
            TickPlacement = TickPlacement.BottomRight,
            IsSnapToTickEnabled = false,
            Focusable = false
        };
        _sldMenuBorder.ValueChanged += (_, ev) =>
        {
            if (_syncingBorderSld) return;
            int iv = Math.Clamp((int) Math.Round(ev.NewValue), 0, 16);
            SetBorderSizeDip(iv);
        };
        Grid.SetRow(_sldMenuBorder, 1);
        borderGrid.Children.Add(_sldMenuBorder);

        _miReset = MakeMenuRow(icons, "\uE777", out _txtMiReset, out _, isToggle: false, () => { CloseContextMenu(); ResetCropAndZoom(); });
        _miCopy = MakeMenuRow(icons, "\uE8C8", out _txtMiCopy, out _, isToggle: false, CopyCroppedSticker);
        _miEdit = MakeMenuRow(icons, "\uE70F", out _txtMiEdit, out _, isToggle: false, EditStickerInBuiltIn);
        _miSaveAs = MakeMenuRow(icons, "\uE74E", out _txtMiSaveAs, out _, isToggle: false, SaveStickerAs);
        _miClose = MakeMenuRow(icons, "\uE711", out _txtMiClose, out _, isToggle: false, AnimateClose);

        var stack = new StackPanel { MinWidth = 226 };
        stack.Children.Add(_miPin);
        stack.Children.Add(_miLock);
        stack.Children.Add(MakeMenuSep());
        stack.Children.Add(borderGrid);
        stack.Children.Add(MakeMenuSep());
        stack.Children.Add(_miReset);
        stack.Children.Add(_miCopy);
        stack.Children.Add(_miEdit);
        stack.Children.Add(_miSaveAs);
        stack.Children.Add(MakeMenuSep());
        stack.Children.Add(_miClose);

        _ctxShadowBd = new Border
        {
            Margin = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 4, Direction = 270, Opacity = 0.28 }
        };

        _ctxBodyBd = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 5, 4, 5),
            Child = stack
        };

        _ctxScale = new ScaleTransform(1, 1);
        _ctxTrans = new TranslateTransform(0, 0);
        var tg = new TransformGroup();
        tg.Children.Add(_ctxScale);
        tg.Children.Add(_ctxTrans);

        _ctxCard = new Grid
        {
            RenderTransformOrigin = new Point(0.0, 0.0),
            RenderTransform = tg
        };
        _ctxCard.Children.Add(_ctxShadowBd);
        _ctxCard.Children.Add(_ctxBodyBd);

        var host = new Grid { Margin = new Thickness(16, 14, 16, 20) };
        host.Children.Add(_ctxCard);

        // StaysOpen = true prevents WPF Popup's broken SubTree capture from closing when MouseRightButtonUp fires or Slider.Thumb captures mouse!
        _ctxPopup = new Popup
        {
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            PlacementTarget = this,
            Placement = PlacementMode.MousePoint,
            StaysOpen = true,
            Child = host
        };
        _ctxPopup.Closed += (_, _) => ScheduleHoverCheck();

        ApplyStickerTheme(dark);
        ApplyStickerLang();
        SyncMenuState();
    }

    private static Border MakeMenuSep()
    {
        var sep = new Border { Height = 1, Margin = new Thickness(8, 4, 8, 4) };
        sep.SetResourceReference(Border.BackgroundProperty, "CardStrokeColorDefaultBrush");
        return sep;
    }

    private static Button MakeMenuRow(FontFamily icons, string glyph, out TextBlock labelTb, out TextBlock? checkTb, bool isToggle, Action onClick)
    {
        var ico = new TextBlock
        {
            FontFamily = icons,
            Text = glyph,
            FontSize = 13.5,
            Width = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        ico.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var lbl = new TextBlock
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        labelTb = lbl;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(ico);
        Grid.SetColumn(lbl, 1);
        grid.Children.Add(lbl);

        checkTb = null;
        if (isToggle)
        {
            var chk = new TextBlock
            {
                FontFamily = icons,
                Text = "\uE73E",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            chk.SetResourceReference(TextBlock.ForegroundProperty, "AccentFillColorDefaultBrush");
            Grid.SetColumn(chk, 2);
            grid.Children.Add(chk);
            checkTb = chk;
        }

        var rowBd = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7, 10, 7),
            Background = Brushes.Transparent,
            Child = grid
        };

        var btn = new Button
        {
            OverridesDefaultStyle = true,
            FocusVisualStyle = null,
            Focusable = false,
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = rowBd
        };
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = cp };
        btn.Template = tpl;

        btn.MouseEnter += (_, _) => rowBd.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        btn.MouseLeave += (_, _) => rowBd.Background = Brushes.Transparent;
        btn.Click += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private void SyncMenuState()
    {
        if (_ctxPopup == null) return;
        if (_icoMenuPinChk != null)
            _icoMenuPinChk.Visibility = _pinTop ? Visibility.Visible : Visibility.Hidden;
        if (_icoMenuLockChk != null)
            _icoMenuLockChk.Visibility = _locked ? Visibility.Visible : Visibility.Hidden;
        if (_miReset != null)
        {
            _miReset.IsEnabled = !_locked;
            _miReset.Opacity = _locked ? 0.45 : 1.0;
        }
        if (_lblMenuBorderVal != null)
            _lblMenuBorderVal.Text = $"{_borderDip.ToString(CultureInfo.InvariantCulture)} px";
        if (_sldMenuBorder != null && Math.Abs(_sldMenuBorder.Value - _borderDip) > 0.01)
        {
            _syncingBorderSld = true;
            _sldMenuBorder.Value = _borderDip;
            _syncingBorderSld = false;
        }
    }

    private void OpenStickerContextMenu()
    {
        // Ensure StickerWin is foreground/active so clicking any external window or desktop fires Deactivated -> CloseContextMenu()!
        Activate();
        Focus();

        EnsureContextMenuBuilt();
        ApplyStickerTheme(App.TryInst?.IsDarkTheme ?? true);
        ApplyStickerLang();
        SyncMenuState();

        if (_ctxPopup == null || _ctxCard == null || _ctxScale == null || _ctxTrans == null) return;
        _ctxPopup.IsOpen = false;
        _ctxPopup.IsOpen = true;

        if (!(App.TryInst?.Config.AnimUi ?? true))
        {
            _ctxCard.Opacity = 1.0;
            _ctxScale.ScaleX = 1.0;
            _ctxScale.ScaleY = 1.0;
            _ctxTrans.Y = 0.0;
            return;
        }

        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(190);
        if (_ctxBodyBd != null) Subpx.Begin(_ctxBodyBd);

        _ctxCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        _ctxScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
        _ctxScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
        var slide = new DoubleAnimation(-8.0, 0.0, dur) { EasingFunction = ease };
        slide.Completed += (_, _) => { if (_ctxBodyBd != null) Subpx.End(_ctxBodyBd); };
        _ctxTrans.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void CloseContextMenu()
    {
        if (_ctxPopup is { IsOpen: true })
            _ctxPopup.IsOpen = false;
    }
}
