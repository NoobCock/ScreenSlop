using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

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
