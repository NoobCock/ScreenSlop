using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScreenSlop;

public partial class AnnotationPage : SettingsPage
{
    public AnnotationPage() => InitializeComponent();

    internal void ApplyLang()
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

    internal void Init(Cfg c)
    {
        BuildDefColorSwatches(c.ColorHex);

        AnnotUi.SyncPair(SldDefStroke, TxtDefStroke, Math.Clamp(c.StrokeW, 1, 128));
        AnnotUi.SyncPair(SldDefFont, TxtDefFont, Math.Clamp(c.FontSz, 10, 128));

        int mk = Math.Clamp(c.MosaicKind, 0, 2);
        CmbDefMosKind.SelectedIndex = mk;
        CmbDefMosShape.SelectedIndex = c.MosaicRectMode ? 1 : 0;

        AnnotUi.SyncPair(SldDefMosBrush, TxtDefMosBrush, Math.Clamp(c.MosaicBrush, 4, 200));
        AnnotUi.SyncPair(SldDefMosBlock, TxtDefMosBlock, Math.Clamp(c.MosaicBlock, 2, 128));

        SyncDefMosBlockLabel();
        Owner.SetSectionOpen(WrapDefMosShape, mk != 2, animate: false);
        WireAnnotDefaults();
    }

    internal void ApplyTheme() => BuildDefColorSwatches(App.Inst.Config.ColorHex, animate: false);

    private void BuildDefColorSwatches(string activeHex, bool animate = false)
    {
        Color activeCol = AnnotUi.Palette[0];
        try { if (ColorConverter.ConvertFromString(activeHex) is Color parsed) activeCol = parsed; } catch { }

        Color accentCol = TryFindResource("AccentFillColorDefaultBrush") is SolidColorBrush ab
            ? ab.Color
            : Color.FromRgb(76, 194, 255);

        ColorSwatches.Sync(
            PnlDefColors,
            AnnotUi.Palette,
            activeCol,
            accentCol,
            Color.FromArgb(110, 130, 138, 150),
            size: 22,
            cornerRadius: 5,
            itemMargin: new Thickness(5, 0, 0, 0),
            canAnimate: () => IsLoaded && IsVisible && App.Inst.Config.AnimUi,
            onPick: c => SaveUi(cfg => cfg.ColorHex = $"#{c.R:X2}{c.G:X2}{c.B:X2}"),
            animate: animate);
    }

    private void WireAnnotDefaults()
    {
        AnnotUi.WireSnapPair(SldDefStroke, TxtDefStroke, AnnotUi.StrokeSnaps, 0.9, 1, 128,
            () => App.Inst.Config.StrokeW, v => SaveUi(c => c.StrokeW = v), liveText: false);

        AnnotUi.WireSnapPair(SldDefFont, TxtDefFont, AnnotUi.FontSnaps, 1.4, 10, 128,
            () => App.Inst.Config.FontSz, v => SaveUi(c => c.FontSz = v), liveText: false);

        AnnotUi.WireSnapPair(SldDefMosBrush, TxtDefMosBrush, AnnotUi.MosBrushSnaps, 1.6, 4, 200,
            () => App.Inst.Config.MosaicBrush, v => SaveUi(c => c.MosaicBrush = v), liveText: false);

        AnnotUi.WireSnapPair(SldDefMosBlock, TxtDefMosBlock, AnnotUi.MosBlockSnaps, 1.1, 2, 128,
            () => App.Inst.Config.MosaicBlock, v => SaveUi(c => c.MosaicBlock = v), liveText: false);

        CmbDefMosKind.SelectionChanged += (_, _) =>
        {
            int mk = Math.Clamp(CmbDefMosKind.SelectedIndex, 0, 2);
            SaveUi(c => c.MosaicKind = mk);
            SyncDefMosBlockLabel();
            Owner.SetSectionOpen(WrapDefMosShape, mk != 2, animate: true);
        };

        CmbDefMosShape.SelectionChanged += (_, _) =>
        {
            SaveUi(c => c.MosaicRectMode = CmbDefMosShape.SelectedIndex == 1);
        };
    }
}
