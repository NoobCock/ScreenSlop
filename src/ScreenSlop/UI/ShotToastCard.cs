using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ScreenSlop;

internal sealed partial class ShotToastWin
{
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
        cardElem.SnapsToDevicePixels = false;
        cardElem.UseLayoutRounding = false;
        RenderOptions.SetBitmapScalingMode(cardElem, BitmapScalingMode.Linear);
        cardElem.CacheMode = new BitmapCache(cacheScale) { SnapsToDevicePixels = false, EnableClearType = false };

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
                SnapsToDevicePixels = false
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
                SnapsToDevicePixels = false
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
                SnapsToDevicePixels = false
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
                SnapsToDevicePixels = false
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
}
