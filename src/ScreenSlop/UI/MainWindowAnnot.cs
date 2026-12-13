using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ScreenSlop;

public partial class MainWindow
{
    private static readonly Color[] DefPalette =
    [
        Color.FromRgb(229, 57, 53),
        Color.FromRgb(251, 140, 0),
        Color.FromRgb(253, 216, 53),
        Color.FromRgb(67, 160, 71),
        Color.FromRgb(0, 120, 212),
        Color.FromRgb(142, 36, 170),
        Color.FromRgb(255, 255, 255),
        Color.FromRgb(24, 26, 31)
    ];

    private static readonly int[] DefStrokeSnaps = [1, 2, 4, 8, 12, 16, 20, 24];
    private static readonly int[] DefFontSnaps = [10, 12, 14, 16, 18, 24, 32, 48, 64, 72];
    private static readonly int[] DefMosBrushSnaps = [8, 16, 24, 36, 48, 64];
    private static readonly int[] DefMosBlockSnaps = [4, 8, 12, 18, 24, 32];

    private bool _syncingAnnotDef;

    private void ApplyAnnotLang()
    {
        HdrAnnot.Text = L.S("标注与工具", "Annotations & Tools");
        LblDefColor.Text = L.S("默认标注颜色", "Default Annotation Color");
        LblDefStroke.Text = L.S("默认笔画与图形粗细", "Default Stroke Thickness");
        LblDefFont.Text = L.S("默认文字字号", "Default Text Size");
        LblDefMosKind.Text = L.S("默认马赛克模式", "Default Mosaic Mode");
        ItmMosPixel.Content = L.S("像素块马赛克", "Pixelate");
        ItmMosGauss.Content = L.S("高斯模糊", "Gaussian Blur");
        ItmMosSmudge.Content = L.S("涂抹模糊", "Smudge Blur");
        LblDefMosShape.Text = L.S("默认作用方式", "Default Area Shape");
        ItmMosBrushMode.Content = L.S("画笔涂抹", "Brush Stroke");
        ItmMosRectMode.Content = L.S("矩形框选", "Rectangle Area");
        LblDefMosBrush.Text = L.S("默认马赛克笔刷粗细", "Default Brush Size");
        SyncDefMosBlockLabel();
    }

    private void SyncDefMosBlockLabel()
    {
        if (LblDefMosBlock == null || CmbDefMosKind == null) return;
        int k = Math.Clamp(CmbDefMosKind.SelectedIndex, 0, 2);
        LblDefMosBlock.Text = k switch
        {
            1 => L.S("默认高斯模糊强度", "Default Gaussian Blur Strength"),
            2 => L.S("默认涂抹混合强度", "Default Smudge Strength"),
            _ => L.S("默认马赛克粒度", "Default Mosaic Pixel Size")
        };
    }

    private void LoadAnnotDefaults(Cfg c)
    {
        _syncingAnnotDef = true;
        BuildDefColorSwatches(c.ColorHex);

        int sw = Math.Clamp(c.StrokeW, 1, 128);
        SldDefStroke.Value = Math.Clamp(sw, SldDefStroke.Minimum, SldDefStroke.Maximum);
        TxtDefStroke.Text = sw.ToString(CultureInfo.InvariantCulture);

        int fs = Math.Clamp(c.FontSz, 10, 128);
        SldDefFont.Value = Math.Clamp(fs, SldDefFont.Minimum, SldDefFont.Maximum);
        TxtDefFont.Text = fs.ToString(CultureInfo.InvariantCulture);

        int mk = Math.Clamp(c.MosaicKind, 0, 2);
        CmbDefMosKind.SelectedIndex = mk;
        CmbDefMosShape.SelectedIndex = c.MosaicRectMode ? 1 : 0;

        int mb = Math.Clamp(c.MosaicBrush, 4, 200);
        SldDefMosBrush.Value = Math.Clamp(mb, SldDefMosBrush.Minimum, SldDefMosBrush.Maximum);
        TxtDefMosBrush.Text = mb.ToString(CultureInfo.InvariantCulture);

        int mblk = Math.Clamp(c.MosaicBlock, 2, 128);
        SldDefMosBlock.Value = Math.Clamp(mblk, SldDefMosBlock.Minimum, SldDefMosBlock.Maximum);
        TxtDefMosBlock.Text = mblk.ToString(CultureInfo.InvariantCulture);
        _syncingAnnotDef = false;

        SyncDefMosBlockLabel();
        SetSectionOpen(WrapDefMosShape, mk != 2, animate: false);
    }

    private void BuildDefColorSwatches(string activeHex)
    {
        PnlDefColors.Children.Clear();
        Color activeCol = DefPalette[0];
        try { if (ColorConverter.ConvertFromString(activeHex) is Color parsed) activeCol = parsed; } catch { }

        var subtleBd = new SolidColorBrush(Color.FromArgb(110, 130, 138, 150));
        subtleBd.Freeze();

        foreach (var col in DefPalette)
        {
            var c = col;
            string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            bool sel = c == activeCol;

            var fill = new SolidColorBrush(c);
            fill.Freeze();

            var bd = new Border
            {
                Width = 22,
                Height = 22,
                Margin = new Thickness(5, 0, 0, 0),
                CornerRadius = new CornerRadius(5),
                Background = fill,
                BorderThickness = new Thickness(sel ? 2.2 : 1.0),
                Cursor = Cursors.Hand
            };
            if (sel)
                bd.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
            else
                bd.BorderBrush = subtleBd;

            bd.MouseLeftButtonDown += (_, e) =>
            {
                SaveUi(cfg => cfg.ColorHex = hex);
                BuildDefColorSwatches(hex);
                e.Handled = true;
            };
            PnlDefColors.Children.Add(bd);
        }
    }

    private void WireAnnotDefaults()
    {
        WireDefSliderPair(SldDefStroke, TxtDefStroke, DefStrokeSnaps, 0.9, 1, 128,
            c => c.StrokeW, (c, v) => c.StrokeW = v);

        WireDefSliderPair(SldDefFont, TxtDefFont, DefFontSnaps, 1.4, 10, 128,
            c => c.FontSz, (c, v) => c.FontSz = v);

        WireDefSliderPair(SldDefMosBrush, TxtDefMosBrush, DefMosBrushSnaps, 1.6, 4, 200,
            c => c.MosaicBrush, (c, v) => c.MosaicBrush = v);

        WireDefSliderPair(SldDefMosBlock, TxtDefMosBlock, DefMosBlockSnaps, 1.1, 2, 128,
            c => c.MosaicBlock, (c, v) => c.MosaicBlock = v);

        CmbDefMosKind.SelectionChanged += (_, _) =>
        {
            if (_loading || _syncingAnnotDef) return;
            int mk = Math.Clamp(CmbDefMosKind.SelectedIndex, 0, 2);
            SaveUi(c => c.MosaicKind = mk);
            SyncDefMosBlockLabel();
            SetSectionOpen(WrapDefMosShape, mk != 2, animate: true);
        };

        CmbDefMosShape.SelectionChanged += (_, _) =>
        {
            if (_loading || _syncingAnnotDef) return;
            bool isRect = CmbDefMosShape.SelectedIndex == 1;
            SaveUi(c => c.MosaicRectMode = isRect);
        };
    }

    private void WireDefSliderPair(
        Slider sld, TextBox box, int[] snaps, double tol, int minV, int maxV,
        Func<Cfg, int> getter, Action<Cfg, int> setter)
    {
        sld.ValueChanged += (_, e) =>
        {
            if (_loading || _syncingAnnotDef) return;
            double v = e.NewValue;
            foreach (int sp in snaps)
                if (Math.Abs(v - sp) <= tol) { v = sp; break; }
            int iv = Math.Clamp((int) Math.Round(v), (int) sld.Minimum, (int) sld.Maximum);

            _syncingAnnotDef = true;
            if (Math.Abs(sld.Value - iv) > 0.01) sld.Value = iv;
            box.Text = iv.ToString(CultureInfo.InvariantCulture);
            _syncingAnnotDef = false;

            SaveUi(c => setter(c, iv));
        };

        box.PreviewTextInput += (_, e) => e.Handled = string.IsNullOrEmpty(e.Text) || !e.Text.All(char.IsDigit);

        void Commit()
        {
            if (_loading || _syncingAnnotDef) return;
            var cfg = App.Inst.Config;
            int iv = int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)
                ? Math.Clamp(p, minV, maxV)
                : getter(cfg);

            _syncingAnnotDef = true;
            box.Text = iv.ToString(CultureInfo.InvariantCulture);
            sld.Value = Math.Clamp(iv, sld.Minimum, sld.Maximum);
            _syncingAnnotDef = false;

            SaveUi(c => setter(c, iv));
        }

        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Commit();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        };
    }
}
