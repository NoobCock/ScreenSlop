using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace ScreenSlop;

public partial class OverlayWin
{
    private static readonly Color[] Palette =
    {
        Color.FromRgb(229, 57, 53),
        Color.FromRgb(251, 140, 0),
        Color.FromRgb(253, 216, 53),
        Color.FromRgb(67, 160, 71),
        Color.FromRgb(0, 120, 212),
        Color.FromRgb(142, 36, 170),
        Color.FromRgb(255, 255, 255),
        Color.FromRgb(24, 26, 31)
    };

    private static readonly int[] StrokeSnaps = [1, 2, 4, 8, 12, 16, 20, 24];
    private static readonly int[] MosBrushSnaps = [8, 16, 24, 36, 48, 64];
    private static readonly int[] MosBlockSnaps = [4, 8, 12, 18, 24, 32];

    private static readonly SolidColorBrush DarkBarBg = Frozen(Color.FromRgb(36, 39, 46));
    private static readonly SolidColorBrush DarkBarBd = Frozen(Color.FromRgb(60, 66, 78));
    private static readonly SolidColorBrush DarkFg = Frozen(Color.FromRgb(242, 245, 249));
    private static readonly SolidColorBrush DarkSubFg = Frozen(Color.FromRgb(176, 184, 196));
    private static readonly SolidColorBrush DarkSep = Frozen(Color.FromRgb(65, 72, 84));
    private static readonly SolidColorBrush DarkBoxBg = Frozen(Color.FromRgb(26, 29, 35));
    private static readonly SolidColorBrush DarkBoxBd = Frozen(Color.FromRgb(72, 80, 94));
    private static readonly SolidColorBrush DarkActiveBg = Frozen(Color.FromArgb(56, 76, 194, 255));
    private static readonly SolidColorBrush DarkAccentFg = Frozen(Color.FromRgb(76, 194, 255));

    private static readonly SolidColorBrush LightBarBg = Frozen(Color.FromRgb(249, 250, 252));
    private static readonly SolidColorBrush LightBarBd = Frozen(Color.FromRgb(210, 216, 224));
    private static readonly SolidColorBrush LightFg = Frozen(Color.FromRgb(26, 29, 35));
    private static readonly SolidColorBrush LightSubFg = Frozen(Color.FromRgb(104, 114, 128));
    private static readonly SolidColorBrush LightSep = Frozen(Color.FromRgb(216, 222, 230));
    private static readonly SolidColorBrush LightBoxBg = Frozen(Color.FromRgb(255, 255, 255));
    private static readonly SolidColorBrush LightBoxBd = Frozen(Color.FromRgb(194, 202, 212));
    private static readonly SolidColorBrush LightActiveBg = Frozen(Color.FromArgb(36, 0, 120, 212));
    private static readonly SolidColorBrush LightAccentFg = Frozen(Color.FromRgb(0, 120, 212));

    private static readonly Duration FadeDur = new(TimeSpan.FromMilliseconds(150));

    private bool _syncingProp;
    private bool _propUndoArmed;
    private bool _propWantOpen;
    private int _propAnimTok;
    private bool _barPlaced;
    private double _barLeft, _barTop;
    private int _barMoveTok;

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public void ApplyOverlayTheme(bool dark)
    {
        _isDark = dark;
        var bg = dark ? DarkBarBg : LightBarBg;
        var bd = dark ? DarkBarBd : LightBarBd;
        var fg = dark ? DarkFg : LightFg;
        var subFg = dark ? DarkSubFg : LightSubFg;
        var sep = dark ? DarkSep : LightSep;
        var boxBg = dark ? DarkBoxBg : LightBoxBg;
        var boxBd = dark ? DarkBoxBd : LightBoxBd;

        MainBar.Background = bg;
        MainBar.BorderBrush = bd;
        PropBar.Background = bg;
        PropBar.BorderBrush = bd;

        Sep1.Fill = sep;
        SepMode.Fill = sep;
        Sep2.Fill = sep;
        PropSep.Fill = sep;
        MosKindSep.Fill = sep;
        MosModeSep.Fill = sep;

        ShpGrabWin.Stroke = fg;
        ShpScroll.Stroke = fg;
        IcoUndo.Foreground = fg;
        IcoRedo.Foreground = fg;
        IcoPin.Foreground = fg;
        IcoSaveAs.Foreground = fg;
        IcoQuickSave.Foreground = fg;
        IcoCancel.Foreground = fg;

        DotStrokePreview.Fill = fg;
        DotMosBrush.Fill = subFg;
        ShpMosGrid.Stroke = subFg;

        BtFontDec.Foreground = fg;
        BtFontInc.Foreground = fg;
        LblFontSz.Foreground = fg;

        var accent = dark ? DarkAccentFg : LightAccentFg;
        foreach (var tb in new[] { TxtStroke, TxtMosBrush, TxtMosBlock })
        {
            tb.Background = boxBg;
            tb.BorderBrush = boxBd;
            tb.Foreground = fg;
            tb.CaretBrush = fg;
            tb.Tag = accent;
        }

        UpdateToolButtons();
        SyncCaptureModeButtons();
        SetToolVisual(BtMosPixel, _mosKind == MosKind.Pixel, shp: ShpMosPixel);
        SetToolVisual(BtMosGauss, _mosKind == MosKind.Gaussian, shp: ShpMosGauss);
        SetToolVisual(BtMosSmudge, _mosKind == MosKind.Smudge, shp: ShpMosSmudge);
        SetToolVisual(BtMosBrush, !_mosRect, shp: ShpMosBrush);
        SetToolVisual(BtMosRect, _mosRect, shp: ShpMosRect);
        BuildColorSwatches(animate: false);
    }

    private void SetupToolbarUi()
    {
        BtRect.Click += (_, _) => SelectTool(ToolKind.Rect);
        BtEllipse.Click += (_, _) => SelectTool(ToolKind.Ellipse);
        BtArrow.Click += (_, _) => SelectTool(ToolKind.Arrow);
        BtLine.Click += (_, _) => SelectTool(ToolKind.Line);
        BtPen.Click += (_, _) => SelectTool(ToolKind.Pen);
        BtMarker.Click += (_, _) => SelectTool(ToolKind.Marker);
        BtText.Click += (_, _) => SelectTool(ToolKind.Text);
        BtMosaic.Click += (_, _) => SelectTool(ToolKind.Mosaic);

        BtGrabWin.Click += (_, _) => GrabSelectedWindowContent();
        BtScroll.Click += (_, _) => BeginScrollPickMode();

        BtUndo.Click += (_, _) => DoUndo();
        BtRedo.Click += (_, _) => DoRedo();
        BtPin.Click += (_, _) => PinAndClose();
        BtSaveAs.Click += async (_, _) => await SaveAsAndCloseAsync();
        BtQuickSave.Click += async (_, _) => await QuickSaveAndCloseAsync();
        BtCancel.Click += (_, _) => Disengage();
        BtCopy.Click += async (_, _) => await CopyAndCloseAsync();

        BtFontDec.Click += (_, _) => SetFontSz(Math.Max(10, _fontSz - 2));
        BtFontInc.Click += (_, _) => SetFontSz(Math.Min(128, _fontSz + 2));

        BtMosPixel.Click += (_, _) => SelectMosaicKind(MosKind.Pixel);
        BtMosGauss.Click += (_, _) => SelectMosaicKind(MosKind.Gaussian);
        BtMosSmudge.Click += (_, _) => SelectMosaicKind(MosKind.Smudge);
        BtMosBrush.Click += (_, _) => { _mosRect = false; RefreshPropBar(); Focus(); };
        BtMosRect.Click += (_, _) => { _mosRect = true; RefreshPropBar(); Focus(); };

        WireSnapSliderBox(
            SldStroke, TxtStroke, StrokeSnaps, snapTol: 0.85, minVal: 1, maxVal: 128,
            getter: () => _strokeW,
            apply: ApplyStrokeW);

        WireSnapSliderBox(
            SldMosBrush, TxtMosBrush, MosBrushSnaps, snapTol: 1.6, minVal: 4, maxVal: 200,
            getter: () => _mosBrush,
            apply: ApplyMosBrush);

        WireSnapSliderBox(
            SldMosBlock, TxtMosBlock, MosBlockSnaps, snapTol: 1.1, minVal: 2, maxVal: 128,
            getter: () => _mosBlock,
            apply: ApplyMosBlock);

        SyncAllPropControls();
        ApplyOverlayTheme(true);
        ApplyLang();
        SyncUndoButtons();
    }

    private void WireSnapSliderBox(
        Slider sld, TextBox box,
        int[] snaps, double snapTol, int minVal, int maxVal,
        Func<int> getter, Action<int> apply)
    {
        sld.PreviewMouseLeftButtonDown += (_, _) => _propUndoArmed = true;
        sld.PreviewMouseLeftButtonUp += (_, _) => _propUndoArmed = false;
        sld.LostMouseCapture += (_, _) => _propUndoArmed = false;

        sld.ValueChanged += (_, e) =>
        {
            if (_syncingProp) return;
            double raw = e.NewValue;
            int snapped = (int) Math.Round(raw);
            foreach (int sp in snaps)
            {
                if (Math.Abs(raw - sp) <= snapTol)
                {
                    snapped = sp;
                    break;
                }
            }
            snapped = Math.Clamp(snapped, (int) sld.Minimum, (int) sld.Maximum);

            _syncingProp = true;
            if (Math.Abs(sld.Value - snapped) > 0.001)
                sld.Value = snapped;
            box.Text = snapped.ToString();
            _syncingProp = false;

            if (snapped != getter())
            {
                ArmUndoIfActive();
                apply(snapped);
            }
        };

        sld.PreviewMouseWheel += (_, e) =>
        {
            int delta = (e.Delta > 0 ? 1 : -1) * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 4 : 1);
            int next = Math.Clamp(getter() + delta, minVal, maxVal);
            if (next != getter())
            {
                PushUndoForActiveOnce();
                apply(next);
                SyncPair(sld, box, next);
            }
            e.Handled = true;
        };

        box.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!box.IsKeyboardFocusWithin)
            {
                box.Focus();
                box.SelectAll();
                e.Handled = true;
            }
        };

        box.GotKeyboardFocus += (_, _) =>
        {
            _propUndoArmed = true;
            box.SelectAll();
        };

        box.PreviewTextInput += (_, e) =>
        {
            e.Handled = string.IsNullOrEmpty(e.Text) || !e.Text.All(char.IsDigit);
        };

        DataObject.AddPastingHandler(box, (_, e) =>
        {
            if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText) ||
                e.DataObject.GetData(DataFormats.UnicodeText) is not string s ||
                string.IsNullOrWhiteSpace(s) || !s.Trim().All(char.IsDigit))
            {
                e.CancelCommand();
            }
        });

        box.TextChanged += (_, _) =>
        {
            if (_syncingProp) return;
            if (!int.TryParse(box.Text, out int parsed)) return;
            int clamped = Math.Clamp(parsed, minVal, maxVal);
            _syncingProp = true;
            sld.Value = Math.Clamp(clamped, sld.Minimum, sld.Maximum);
            _syncingProp = false;

            if (clamped != getter())
            {
                ArmUndoIfActive();
                apply(clamped);
            }
        };

        box.PreviewMouseWheel += (_, e) =>
        {
            int delta = (e.Delta > 0 ? 1 : -1) * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 4 : 1);
            int next = Math.Clamp(getter() + delta, minVal, maxVal);
            if (next != getter())
            {
                PushUndoForActiveOnce();
                apply(next);
                SyncPair(sld, box, next);
                if (box.IsKeyboardFocusWithin) box.SelectAll();
            }
            e.Handled = true;
        };

        box.LostKeyboardFocus += (_, _) =>
        {
            _propUndoArmed = false;
            CommitBoxValue(sld, box, minVal, maxVal, getter, apply);
        };
    }

    private void ArmUndoIfActive()
    {
        if (!_propUndoArmed) return;
        _propUndoArmed = false;
        PushUndoForActiveOnce();
    }

    private void PushUndoForActiveOnce()
    {
        if (_active == null) return;
        if (_active.HasStroke || _active is MosaicAnn)
            PushUndo();
    }

    private void CommitBoxValue(Slider sld, TextBox box, int minVal, int maxVal, Func<int> getter, Action<int> apply)
    {
        int val = int.TryParse(box.Text, out int p) ? Math.Clamp(p, minVal, maxVal) : getter();
        if (val != getter())
        {
            ArmUndoIfActive();
            apply(val);
        }
        SyncPair(sld, box, val);
    }

    private void SyncPair(Slider sld, TextBox box, int val)
    {
        _syncingProp = true;
        sld.Value = Math.Clamp(val, sld.Minimum, sld.Maximum);
        box.Text = val.ToString();
        _syncingProp = false;
    }

    internal bool IsPropNumFocused()
        => TxtStroke.IsKeyboardFocusWithin || TxtMosBrush.IsKeyboardFocusWithin || TxtMosBlock.IsKeyboardFocusWithin;

    internal bool HandlePropNumKeyDown(KeyEventArgs e, Key k, bool shift)
    {
        TextBox? box = TxtStroke.IsKeyboardFocusWithin ? TxtStroke :
                       TxtMosBrush.IsKeyboardFocusWithin ? TxtMosBrush :
                       TxtMosBlock.IsKeyboardFocusWithin ? TxtMosBlock : null;
        if (box == null) return false;

        Slider sld = ReferenceEquals(box, TxtStroke) ? SldStroke :
                     ReferenceEquals(box, TxtMosBrush) ? SldMosBrush : SldMosBlock;
        int minV = ReferenceEquals(box, TxtStroke) ? 1 : ReferenceEquals(box, TxtMosBrush) ? 4 : 2;
        int maxV = ReferenceEquals(box, TxtMosBrush) ? 200 : 128;
        Func<int> getter = ReferenceEquals(box, TxtStroke) ? () => _strokeW :
                           ReferenceEquals(box, TxtMosBrush) ? () => _mosBrush : () => _mosBlock;
        Action<int> apply = ReferenceEquals(box, TxtStroke) ? ApplyStrokeW :
                            ReferenceEquals(box, TxtMosBrush) ? ApplyMosBrush : ApplyMosBlock;

        if (k == Key.Enter)
        {
            CommitBoxValue(sld, box, minV, maxV, getter, apply);
            Focus();
            e.Handled = true;
            return true;
        }

        if (k == Key.Escape)
        {
            SyncPair(sld, box, getter());
            Focus();
            e.Handled = true;
            return true;
        }

        if (k is Key.Up or Key.Down)
        {
            int step = (k == Key.Up ? 1 : -1) * (shift ? 5 : 1);
            int next = Math.Clamp(getter() + step, minV, maxV);
            if (next != getter())
            {
                ArmUndoIfActive();
                apply(next);
            }
            SyncPair(sld, box, next);
            box.SelectAll();
            e.Handled = true;
            return true;
        }

        // let TextBox process digits, Backspace, Delete, Left/Right, Ctrl+A/C/V natively without triggering overlay hotkeys
        return true;
    }

    private void SyncAllPropControls()
    {
        SyncPair(SldStroke, TxtStroke, _strokeW);
        SyncPair(SldMosBrush, TxtMosBrush, _mosBrush);
        SyncPair(SldMosBlock, TxtMosBlock, _mosBlock);
        UpdateStrokeDotPreview();
    }

    private void UpdateStrokeDotPreview()
    {
        double d = Math.Clamp(2.5 + _strokeW * 0.48, 3.0, 14.0);
        DotStrokePreview.Width = d;
        DotStrokePreview.Height = d;

        double md = Math.Clamp(4.0 + _mosBrush * 0.16, 4.5, 13.5);
        DotMosBrush.Width = md;
        DotMosBrush.Height = md;
    }

    private void ApplyStrokeW(int w)
    {
        _strokeW = w;
        UpdateStrokeDotPreview();
        if (_shot != null && _active != null && _active.HasStroke)
        {
            double sc = _shot.MonAt(_curX, _curY).Scale;
            _active.StrokeW = Math.Max(1, (int) Math.Round(w * sc));
            Repaint();
        }
    }

    private void ApplyMosBrush(int sz)
    {
        _mosBrush = sz;
        UpdateStrokeDotPreview();
        if (_shot != null && _active is MosaicAnn ma && !ma.IsRect)
        {
            ma.BrushSz = Math.Max(4, (int) Math.Round(sz * _shot.MonAt(_curX, _curY).Scale));
            Repaint();
        }
    }

    private void ApplyMosBlock(int blk)
    {
        _mosBlock = blk;
        if (_shot != null && _active is MosaicAnn ma)
        {
            ma.BlockSz = Math.Max(2, (int) Math.Round(blk * _shot.MonAt(_curX, _curY).Scale));
            Repaint();
        }
    }

    public void ApplyLang()
    {
        BtRect.ToolTip = L.S("矩形 (R)", "Rectangle (R)");
        BtEllipse.ToolTip = L.S("椭圆 (E)", "Ellipse (E)");
        BtArrow.ToolTip = L.S("箭头 (A)", "Arrow (A)");
        BtLine.ToolTip = L.S("直线 (L)", "Line (L)");
        BtPen.ToolTip = L.S("画笔 (P)", "Pen (P)");
        BtMarker.ToolTip = L.S("荧光笔 (H)", "Highlighter (H)");
        BtText.ToolTip = L.S("文字 (T)", "Text (T)");
        BtMosaic.ToolTip = L.S("马赛克 (M)", "Mosaic (M)");

        BtGrabWin.ToolTip = L.S("截取选中窗口内容，无视前台遮挡 (W)", "Capture Selected Window Content Unoccluded (W)");
        BtScroll.ToolTip = L.S("滚动截图 (G)", "Scrolling Capture (G)");

        BtUndo.ToolTip = L.S("撤销 (Ctrl+Z)", "Undo (Ctrl+Z)");
        BtRedo.ToolTip = L.S("重做 (Ctrl+Y)", "Redo (Ctrl+Y)");
        BtPin.ToolTip = L.S("贴为磁贴 (F3)", "Pin as Sticker (F3)");
        BtSaveAs.ToolTip = L.S("另存为 (Ctrl+S)", "Save As (Ctrl+S)");
        BtQuickSave.ToolTip = L.S("快速保存", "Quick Save");
        BtCancel.ToolTip = L.S("取消 (Esc)", "Cancel (Esc)");
        BtCopy.ToolTip = L.S("完成 (Enter)", "Done (Enter)");
        TxtDoneBtn.Text = L.S("完成", "Done");

        string strokeTip = L.S("画笔粗细", "Stroke Thickness");
        SldStroke.ToolTip = strokeTip;
        TxtStroke.ToolTip = strokeTip;

        BtMosPixel.ToolTip = L.S("像素块马赛克", "Pixelate Mosaic");
        BtMosGauss.ToolTip = L.S("高斯模糊", "Gaussian Blur");
        BtMosSmudge.ToolTip = L.S("涂抹模糊（顺拖动方向推色揉混）", "Smudge Blur (Finger-smear along stroke)");
        BtMosBrush.ToolTip = L.S("画笔涂抹区域", "Brush Stroke");
        BtMosRect.ToolTip = L.S("矩形框选区域", "Rectangle Area");

        string mosBrushTip = L.S("涂抹笔刷粗细", "Brush Size");
        SldMosBrush.ToolTip = mosBrushTip;
        TxtMosBrush.ToolTip = mosBrushTip;

        SyncMosaicStrengthTooltip();
    }

    private void SyncMosaicStrengthTooltip()
    {
        string tip = _mosKind switch
        {
            MosKind.Gaussian => L.S("高斯模糊强度", "Gaussian Blur Strength"),
            MosKind.Smudge => L.S("涂抹混合强度", "Smudge Strength"),
            _ => L.S("马赛克粒度", "Mosaic Pixel Size")
        };
        SldMosBlock.ToolTip = tip;
        TxtMosBlock.ToolTip = tip;
        ShpMosGrid.Data = _mosKind switch
        {
            MosKind.Gaussian => MosaicAnn.GeoIconGauss,
            MosKind.Smudge => MosaicAnn.GeoIconSmudge,
            _ => MosaicAnn.GeoIconPixel
        };
    }

    private void SelectMosaicKind(MosKind kind)
    {
        _mosKind = kind;
        if (_active is MosaicAnn ma && (kind != MosKind.Smudge || !ma.IsRect))
        {
            PushUndo();
            ma.Kind = kind;
            Repaint();
        }
        RefreshPropBar();
        Focus();
    }

    private void BuildColorSwatches(bool animate = true)
    {
        Color accent = _isDark ? Color.FromRgb(76, 194, 255) : Color.FromRgb(0, 120, 212);
        ColorSwatches.Sync(
            PnlColors,
            Palette,
            _curColor,
            accent,
            Color.FromArgb(100, 128, 128, 128),
            size: 20,
            cornerRadius: 4,
            itemMargin: new Thickness(0, 0, 5, 0),
            canAnimate: () => BarRoot.Visibility == Visibility.Visible && _propWantOpen && App.Inst.Config.AnimOverlay,
            onPick: c =>
            {
                _curColor = c;
                if (_active != null && _active.HasColor)
                {
                    PushUndo();
                    _active.Color = c;
                    Repaint();
                }
                if (InlineTxt.Visibility == Visibility.Visible)
                    InlineTxt.Foreground = Frozen(c);
                if (IsPropNumFocused())
                    Focus();
            },
            animate: animate);
    }

    private void SelectTool(ToolKind tk)
    {
        CommitInlineText();
        _tool = _tool == tk ? ToolKind.None : tk;
        _active = null;
        UpdateToolButtons();
        RefreshPropBar();
        Repaint();
        Focus();
    }

    private void UpdateToolButtons()
    {
        SetToolVisual(BtRect, _tool == ToolKind.Rect, shp: ShpRect);
        SetToolVisual(BtEllipse, _tool == ToolKind.Ellipse, shp: ShpEllipse);
        SetToolVisual(BtArrow, _tool == ToolKind.Arrow, tb: IcoArrow);
        SetToolVisual(BtLine, _tool == ToolKind.Line, shp: ShpLine);
        SetToolVisual(BtPen, _tool == ToolKind.Pen, tb: IcoPen);
        SetToolVisual(BtMarker, _tool == ToolKind.Marker, tb: IcoMarker);
        SetToolVisual(BtText, _tool == ToolKind.Text, tb: IcoText);
        SetToolVisual(BtMosaic, _tool == ToolKind.Mosaic, tb: IcoMosaic);
    }

    private void SetToolVisual(Button b, bool on, Shape? shp = null, TextBlock? tb = null)
    {
        var fg = on ? (_isDark ? DarkAccentFg : LightAccentFg) : (_isDark ? DarkFg : LightFg);
        b.Background = on ? (_isDark ? DarkActiveBg : LightActiveBg) : Brushes.Transparent;
        b.Foreground = fg;
        if (shp != null) shp.Stroke = fg;
        if (tb != null) tb.Foreground = fg;
    }

    private void SetFontSz(int sz)
    {
        _fontSz = sz;
        LblFontSz.Text = sz.ToString();
        if (_shot == null) return;
        double sc = _shot.MonAt(_curX, _curY).Scale;
        if (_active is TextAnn ta)
        {
            PushUndo();
            ta.FontSz = Math.Max(10, (int) Math.Round(sz * sc));
            Repaint();
        }
        if (InlineTxt.Visibility == Visibility.Visible)
            InlineTxt.FontSize = Math.Max(10, (sz * sc) / WinScale());
    }

    private void SyncFromActive(AnnItem item)
    {
        if (_shot == null) return;
        double sc = _shot.MonAt(_curX, _curY).Scale;
        if (item.HasColor) { _curColor = item.Color; BuildColorSwatches(); }
        if (item.HasStroke)
        {
            _strokeW = Math.Max(1, (int) Math.Round(item.StrokeW / sc));
            SyncPair(SldStroke, TxtStroke, _strokeW);
            UpdateStrokeDotPreview();
        }
        if (item is TextAnn ta)
        {
            _fontSz = Math.Max(10, (int) Math.Round(ta.FontSz / sc));
            LblFontSz.Text = _fontSz.ToString();
        }
        if (item is MosaicAnn ma)
        {
            _mosKind = ma.Kind;
            _mosBlock = Math.Max(2, (int) Math.Round(ma.BlockSz / sc));
            SyncPair(SldMosBlock, TxtMosBlock, _mosBlock);
            if (!ma.IsRect)
            {
                _mosBrush = Math.Max(4, (int) Math.Round(ma.BrushSz / sc));
                SyncPair(SldMosBrush, TxtMosBrush, _mosBrush);
                UpdateStrokeDotPreview();
            }
        }
    }

    private void SyncUndoButtons()
    {
        IcoUndo.Opacity = _undo.Count > 0 ? 1.0 : 0.35;
        IcoRedo.Opacity = _redo.Count > 0 ? 1.0 : 0.35;
    }

    private void RefreshPropBar(bool animate = true)
    {
        UpdateToolButtons();
        bool wantStroke = false, wantFont = false, wantMos = false, wantCol = false;

        if (_active != null)
        {
            if (_active is TextAnn) { wantFont = true; wantCol = true; }
            else if (_active is MosaicAnn ma) { wantMos = true; _mosKind = ma.Kind; if (ma.Kind != MosKind.Smudge) _mosRect = ma.IsRect; }
            else { wantStroke = true; wantCol = true; }
        }
        else if (_tool != ToolKind.None)
        {
            if (_tool == ToolKind.Text) { wantFont = true; wantCol = true; }
            else if (_tool == ToolKind.Mosaic) { wantMos = true; }
            else { wantStroke = true; wantCol = true; }
        }

        bool show = wantStroke || wantFont || wantMos || wantCol;
        if (show)
        {
            PnlStroke.Visibility = wantStroke ? Visibility.Visible : Visibility.Collapsed;
            PnlFont.Visibility = wantFont ? Visibility.Visible : Visibility.Collapsed;
            PnlMosaic.Visibility = wantMos ? Visibility.Visible : Visibility.Collapsed;
            PnlColors.Visibility = wantCol ? Visibility.Visible : Visibility.Collapsed;
            PropSep.Visibility = ((wantStroke || wantFont) && wantCol) ? Visibility.Visible : Visibility.Collapsed;

            SyncAllPropControls();
            LblFontSz.Text = _fontSz.ToString();

            SetToolVisual(BtMosPixel, _mosKind == MosKind.Pixel, shp: ShpMosPixel);
            SetToolVisual(BtMosGauss, _mosKind == MosKind.Gaussian, shp: ShpMosGauss);
            SetToolVisual(BtMosSmudge, _mosKind == MosKind.Smudge, shp: ShpMosSmudge);
            SetToolVisual(BtMosBrush, !_mosRect, shp: ShpMosBrush);
            SetToolVisual(BtMosRect, _mosRect, shp: ShpMosRect);
            PnlMosShape.Visibility = _mosKind != MosKind.Smudge ? Visibility.Visible : Visibility.Collapsed;
            PnlMosBrush.Visibility = (_mosKind == MosKind.Smudge || !_mosRect) ? Visibility.Visible : Visibility.Collapsed;
            SyncMosaicStrengthTooltip();
        }

        bool wasOpen = _propWantOpen;
        _propWantOpen = show;
        bool doAnim = animate && App.Inst.Config.AnimOverlay;

        if (show && !wasOpen)
        {
            _propAnimTok++;
            PropBar.Visibility = Visibility.Visible;
            PropBar.IsHitTestVisible = true;
            if (doAnim)
            {
                var ease = Md3DecelEase.Shared;
                PropBar.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(165)) { EasingFunction = ease });
                PropTrans.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(-6.0, 0.0, TimeSpan.FromMilliseconds(195)) { EasingFunction = ease });
            }
            else
            {
                PropBar.BeginAnimation(OpacityProperty, null);
                PropTrans.BeginAnimation(TranslateTransform.YProperty, null);
                PropBar.Opacity = 1.0;
                PropTrans.Y = 0.0;
            }
        }
        else if (show)
        {
            PropBar.Visibility = Visibility.Visible;
            PropBar.IsHitTestVisible = true;
            if (!doAnim)
            {
                PropBar.BeginAnimation(OpacityProperty, null);
                PropTrans.BeginAnimation(TranslateTransform.YProperty, null);
                PropBar.Opacity = 1.0;
                PropTrans.Y = 0.0;
            }
        }
        else if (wasOpen && doAnim && PropBar.Visibility == Visibility.Visible)
        {
            int tok = ++_propAnimTok;
            PropBar.IsHitTestVisible = false;
            var ease = Md3DecelEase.Shared;
            var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(135)) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                if (_propAnimTok != tok || _propWantOpen) return;
                PropBar.BeginAnimation(OpacityProperty, null);
                PropTrans.BeginAnimation(TranslateTransform.YProperty, null);
                PropBar.Opacity = 0.0;
                PropTrans.Y = 0.0;
                PropBar.Visibility = Visibility.Collapsed;
            };
            PropBar.BeginAnimation(OpacityProperty, fade);
            PropTrans.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-8.0, TimeSpan.FromMilliseconds(145)) { EasingFunction = ease });
        }
        else if (!show)
        {
            _propAnimTok++;
            PropBar.BeginAnimation(OpacityProperty, null);
            PropTrans.BeginAnimation(TranslateTransform.YProperty, null);
            PropBar.Opacity = 0.0;
            PropTrans.Y = 0.0;
            PropBar.IsHitTestVisible = true;
            PropBar.Visibility = Visibility.Collapsed;
        }

        if (BarRoot.Visibility == Visibility.Visible)
            PlaceToolbar(animate: doAnim);
    }

    private void ShowToolbar()
    {
        bool wasHidden = BarRoot.Visibility != Visibility.Visible;
        if (wasHidden)
        {
            _barPlaced = false;
            ResetBarMotion();
        }
        BarRoot.Visibility = Visibility.Visible;
        SyncCaptureModeButtons();
        RefreshPropBar(animate: !wasHidden);

        if (wasHidden && App.Inst.Config.AnimOverlay)
            BarRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, FadeDur) { EasingFunction = Md3EmphasizedEase.Shared });
        else if (wasHidden)
        {
            BarRoot.BeginAnimation(OpacityProperty, null);
            BarRoot.Opacity = 1.0;
        }
    }

    private void ResetBarMotion()
    {
        _barMoveTok++;
        BarTrans.BeginAnimation(TranslateTransform.XProperty, null);
        BarTrans.BeginAnimation(TranslateTransform.YProperty, null);
        BarTrans.X = 0.0;
        BarTrans.Y = 0.0;
        Subpx.End(BarRoot);
    }

    private void HideToolbarTemp()
    {
        _barPlaced = false;
        _propWantOpen = false;
        _propAnimTok++;
        ResetBarMotion();
        BarRoot.BeginAnimation(OpacityProperty, null);
        PropBar.BeginAnimation(OpacityProperty, null);
        PropTrans.BeginAnimation(TranslateTransform.YProperty, null);
        BarRoot.Opacity = 0.0;
        PropBar.Opacity = 0.0;
        PropTrans.Y = 0.0;
        PropBar.IsHitTestVisible = true;
        PropBar.Visibility = Visibility.Collapsed;
        BarRoot.Visibility = Visibility.Collapsed;
    }

    private void HideToolbar()
    {
        HideToolbarTemp();
    }

    private void PlaceToolbar(bool animate = false, double minAnimDistDip = 0.5)
    {
        if (_shot == null || !_hasSel || _sel.Empty) return;

        double ws = WinScale();
        var mon = _shot.MonAt(Math.Clamp(_sel.R - 1, 0, _shot.W - 1), Math.Clamp(_sel.B - 1, 0, _shot.H - 1));
        double u = mon.Scale / ws;

        BarRoot.LayoutTransform = new ScaleTransform(u, u);
        double bw, bh;
        if (_propWantOpen)
        {
            BarRoot.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            bw = BarRoot.DesiredSize.Width;
            bh = BarRoot.DesiredSize.Height;
        }
        else
        {
            MainBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            bw = MainBar.DesiredSize.Width * u;
            bh = MainBar.DesiredSize.Height * u;
        }

        Rect mDip = mon.Bounds.ToDip(ws);
        Rect sDip = _sel.ToDip(ws);
        double gap = 8 * u;

        double x = sDip.Right - bw;
        x = Math.Clamp(x, mDip.Left + 6 * u, Math.Max(mDip.Left + 6 * u, mDip.Right - bw - 6 * u));

        double y = sDip.Bottom + gap;
        if (y + bh > mDip.Bottom - 6 * u)
        {
            double above = sDip.Top - gap - bh;
            y = above >= mDip.Top + 6 * u ? above : mDip.Bottom - bh - 10 * u;
        }

        double prevVisX = _barPlaced ? (_barLeft + BarTrans.X) : x;
        double prevVisY = _barPlaced ? (_barTop + BarTrans.Y) : y;

        _barLeft = x;
        _barTop = y;
        _barPlaced = true;
        Canvas.SetLeft(BarRoot, x);
        Canvas.SetTop(BarRoot, y);

        double dx = prevVisX - x;
        double dy = prevVisY - y;
        bool shouldGlide = animate &&
                           App.Inst.Config.AnimOverlay &&
                           (Math.Abs(dx) > minAnimDistDip || Math.Abs(dy) > minAnimDistDip);

        if (!shouldGlide)
        {
            ResetBarMotion();
            return;
        }

        int tok = ++_barMoveTok;
        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(240);

        Subpx.Begin(BarRoot);
        BarTrans.BeginAnimation(TranslateTransform.XProperty, null);
        BarTrans.BeginAnimation(TranslateTransform.YProperty, null);
        BarTrans.X = dx;
        BarTrans.Y = dy;

        // If MainBar is gliding downward as PropBar closes, counter-slide PropBar so it never dips over the taskbar
        if (!_propWantOpen && PropBar.Visibility == Visibility.Visible && dy < -1.0)
        {
            PropTrans.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(dy / Math.Max(0.25, u), dur) { EasingFunction = ease });
        }

        BarTrans.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
        var glideY = new DoubleAnimation(0.0, dur) { EasingFunction = ease };
        glideY.Completed += (_, _) =>
        {
            if (_barMoveTok != tok) return;
            ResetBarMotion();
        };
        BarTrans.BeginAnimation(TranslateTransform.YProperty, glideY);
    }

    private void OpenInlineText(int pxX, int pxY, TextAnn? existing)
    {
        if (_shot == null) return;
        CommitInlineText();
        double ws = WinScale();
        var mon = _shot.MonAt(pxX, pxY);
        int effFontPx = existing != null ? existing.FontSz : (int) Math.Round(_fontSz * mon.Scale);

        _editingTxt = existing;
        _txtPxX = pxX;
        _txtPxY = pxY;
        if (existing != null) _items.Remove(existing);

        InlineTxt.Text = existing?.Text ?? "";
        InlineTxt.Foreground = Frozen(existing?.Color ?? _curColor);
        InlineTxt.FontSize = Math.Max(10, effFontPx / ws);
        Canvas.SetLeft(InlineTxt, pxX / ws);
        Canvas.SetTop(InlineTxt, pxY / ws);
        InlineTxt.Visibility = Visibility.Visible;
        Repaint();
        InlineTxt.Focus();
        InlineTxt.CaretIndex = InlineTxt.Text.Length;
    }

    private void CommitInlineText()
    {
        if (InlineTxt.Visibility != Visibility.Visible) return;
        string txt = InlineTxt.Text.TrimEnd('\r', '\n');
        InlineTxt.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(txt))
        {
            PushUndo();
            int pxFont = Math.Max(10, (int) Math.Round(InlineTxt.FontSize * WinScale()));
            Color col = (InlineTxt.Foreground as SolidColorBrush)?.Color ?? _curColor;
            _items.Add(new TextAnn(_txtPxX, _txtPxY, txt, col, pxFont));
        }
        else if (_editingTxt != null)
        {
            PushUndo();
        }
        _editingTxt = null;
        InlineTxt.Text = "";
    }

    private void CancelInlineText()
    {
        if (InlineTxt.Visibility != Visibility.Visible) return;
        InlineTxt.Visibility = Visibility.Collapsed;
        if (_editingTxt != null) _items.Add(_editingTxt);
        _editingTxt = null;
        InlineTxt.Text = "";
        Repaint();
    }
}
