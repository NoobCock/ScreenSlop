using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    internal RawBuf? RetainedRaw;
    internal int RawW, RawH, RawStride;
    internal bool DropRawAfterSave;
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
    internal Image? FocusBlendLayer;
    internal UIElement? BrightenHost;
    internal BrightenEffect? BrightenFx;
    internal BitmapSource? GpuThumb;
    internal int InnerPxW, InnerPxH, PadPx;
    internal SolidColorBrush? OuterBorderBrush;
    internal Clock? FocusClock;

    internal readonly ScaleTransform AnimSc = new(1, 1);
    internal readonly ScaleTransform DeckSc = new(1, 1);
    internal readonly ScaleTransform PullSc = new(1, 1);
    internal readonly RotateTransform PullRot = new(0);
    internal readonly TranslateTransform AnimTr = new();
    internal readonly TranslateTransform DeckTr = new();

    internal double BaseX, BaseY, CardW, CardH, EffW, EffH, UnitScale;
    internal int PxL, PxT, PxR, PxB;
    internal DispatcherTimer? DwellTimer;
    internal bool Landed;
    internal bool Closing;
    internal bool DraggingSwipe;
    internal MouseButton PressedBtn;
    internal Point SwipeDown;

    internal StickerMesh? PullMesh;
    internal BitmapSource? PullSourceBmp;
    internal double GrabU = 0.5;
    internal double GrabV = 0.5;
    internal Rect PullOriginDip;
    internal Point PullLeadOffset;
    internal bool PullLatchedSticker;
    internal bool PullReverting;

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
            {
                SavedPath = res;
                if (DropRawAfterSave)
                    Application.Current?.Dispatcher.BeginInvoke(DropRetainedRawIfSaved);
            }
        }
        catch { }
    }

    private void DropRetainedRawIfSaved()
    {
        if (RetainedRaw != null && !string.IsNullOrEmpty(SavedPath) && File.Exists(SavedPath))
        {
            RetainedRaw.Dispose();
            RetainedRaw = null;
        }
    }

    internal BitmapSource? MaterializeRetainedBitmap()
    {
        if (Bmp != null) return Bmp;
        if (RetainedRaw == null || RetainedRaw.Handle == IntPtr.Zero || RawW < 1 || RawH < 1)
            return null;

        var created = BitmapSource.Create(RawW, RawH, 96, 96, PixelFormats.Pbgra32, null,
            RetainedRaw.Handle, RawH * RawStride, RawStride);
        created.Freeze();
        Bmp = created;
        RetainedRaw.Dispose();
        RetainedRaw = null;
        return created;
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
        PullSc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PullSc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PullRot.BeginAnimation(RotateTransform.AngleProperty, null);
        DeckTr.BeginAnimation(TranslateTransform.XProperty, null);
        DeckTr.BeginAnimation(TranslateTransform.YProperty, null);
        OuterBorderBrush?.BeginAnimation(Brush.OpacityProperty, null);
        FocusClock?.Controller?.Remove();
        FocusClock = null;

        Card.CacheMode = null;
        if (BrightenHost != null)
            BrightenHost.Effect = null;
        BrightenFx = null;
        if (FocusBlendLayer != null)
        {
            FocusBlendLayer.Effect = null;
            FocusBlendLayer.Source = null;
            FocusBlendLayer = null;
        }
        if (ImgVisual != null)
        {
            ImgVisual.Effect = null;
            ImgVisual.Source = null;
        }
        if (ScaleTargetA is ImageBrush ib)
            ib.ImageSource = null;

        PullMesh?.AbortImmediate();
        PullMesh = null;
        PullSourceBmp = null;
        PullReverting = false;
        PullLatchedSticker = false;

        RetainedRaw?.Dispose();
        RetainedRaw = null;
        Bmp = null;
        GpuThumb = null;
        ThumbTask = null;
        SaveTask = null;
    }
}
