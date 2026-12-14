using System;
using System.Buffers;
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
    private readonly struct FilterSpan
    {
        public readonly int Start;
        public readonly float[] Weights;

        public FilterSpan(int start, float[] weights)
        {
            Start = start;
            Weights = weights;
        }
    }

    private unsafe ToastItem SpawnItemFromRaw(
        int mode, RawBuf raw, int srcW, int srcH, int srcStride,
        PxRect globalSrc, string savedPath, bool expectSavedFile, bool keepFullBmp, Win32.MONITORINFO mi)
    {
        double monScale = 1.0;
        if (Win32.GetDpiForMonitor(_hMon, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            monScale = dpiX / 96.0;

        bool wasEmpty = _items.Count == 0 && _settlingMeshes.Count == 0;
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

        // Snap outer border + white rim padding to exact integer device pixels so 1:1 thumbnail texels never land at +0.5px!
        int borderPx = mode == 1 ? Math.Max(1, (int) Math.Round(1.0 * safeScale)) : 0;
        int rimPadPx = mode == 1 ? Math.Max(2, (int) Math.Round(3.0 * safeScale)) : 0;
        int framePx = (borderPx + rimPadPx) * 2;
        double borderDip = borderPx / safeScale;
        double rimPadDip = rimPadPx / safeScale;
        double frameDip = framePx / safeScale;

        int maxInnerLongPx = Math.Max(16, longEdgePx - framePx);
        int minFloorPx = Math.Max(6, (int) Math.Round(6.0 * safeScale));

        int safeSrcW = Math.Max(1, srcW);
        int safeSrcH = Math.Max(1, srcH);
        int fitPxW, fitPxH;
        if (safeSrcW >= safeSrcH)
        {
            fitPxW = maxInnerLongPx;
            fitPxH = Math.Max(1, (int) Math.Round(maxInnerLongPx * (safeSrcH / (double) safeSrcW)));
        }
        else
        {
            fitPxH = maxInnerLongPx;
            fitPxW = Math.Max(1, (int) Math.Round(maxInnerLongPx * (safeSrcW / (double) safeSrcH)));
        }

        bool hasFile = expectSavedFile || (!string.IsNullOrEmpty(savedPath) && File.Exists(savedPath));
        int innerPxW = Math.Max(minFloorPx, fitPxW);
        int innerPxH = Math.Max(minFloorPx, fitPxH);
        int padPx = mode == 1 ? Math.Max(22, (int) Math.Ceiling(40.0 * safeScale)) : 0;

        // Derive DIP sizes back from exact integer pixel dims so Image Stretch.Fill is 1:1 with zero rounding distortion
        double imgW = innerPxW / safeScale;
        double imgH = innerPxH / safeScale;
        double iosPad = padPx / safeScale;

        // Share ref-counted unmanaged RawBuf with zero 16-33MB WIC BitmapSource duplication; only materialize on-demand if user triggers edit/sticker/copy!
        RawBuf? retainedRaw = keepFullBmp ? raw.AddRef() : null;

        BitmapSource? immediateGpuBmp = null;
        if (mode == 2)
            immediateGpuBmp = BuildMirrorPaddedThumbFromPtr(raw.Ptr, srcW, srcH, srcStride, innerPxW, innerPxH, fitPxW, fitPxH, padPx: 0);

        var cardElem = BuildCardVisual(mode, immediateGpuBmp, imgW, imgH, iosPad, borderDip, rimPadDip, hasFile,
            out var targetA, out var targetB, out var imgVis, out var brightenHost, out var brightenFx, out var borderBr);

        double cardW = mode == 1 ? imgW + frameDip : imgW;
        double cardH = mode == 1 ? imgH + frameDip : imgH;
        cardElem.Width = cardW;
        cardElem.Height = cardH;
        cardElem.LayoutTransform = new ScaleTransform(u, u);
        cardElem.RenderTransformOrigin = new Point(0.5, 0.5);

        double cacheScale = Math.Clamp(1024.0 / Math.Max(1.0, Math.Max(cardW, cardH) * u), 1.0, 2.0);
        cardElem.SnapsToDevicePixels = false;
        cardElem.UseLayoutRounding = false;
        RenderOptions.SetBitmapScalingMode(cardElem, BitmapScalingMode.Linear);
        cardElem.CacheMode = new BitmapCache(cacheScale)
        {
            SnapsToDevicePixels = false,
            EnableClearType = false
        };

        var item = new ToastItem(this, mode, anchor, bmp: null, globalSrc, savedPath, cardElem)
        {
            RetainedRaw = retainedRaw,
            RawW = srcW,
            RawH = srcH,
            RawStride = srcStride,
            ScaleTargetA = targetA,
            ScaleTargetB = targetB,
            ImgVisual = imgVis,
            BrightenHost = brightenHost,
            BrightenFx = brightenFx,
            GpuThumb = immediateGpuBmp,
            InnerPxW = innerPxW,
            InnerPxH = innerPxH,
            PadPx = padPx,
            OuterBorderBrush = borderBr,
            CardW = cardW,
            CardH = cardH,
            EffW = cardW * u,
            EffH = cardH * u,
            UnitScale = u
        };

        if (mode == 1)
        {
            // Ref-count RawBuf so background Lanczos-3 downsampler reads straight from VirtualAlloc with ZERO 16MB BitmapSource copy
            var pinnedRaw = raw.AddRef();
            var thumbTask = Task.Run(() =>
            {
                try
                {
                    return BuildMirrorPaddedThumbFromPtr(pinnedRaw.Ptr, srcW, srcH, srcStride, innerPxW, innerPxH, fitPxW, fitPxH, padPx);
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
                Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
                {
                    if (item.Closing) return;
                    item.GpuThumb = thumb;
                    if (item.ImgVisual != null)
                        item.ImgVisual.Source = thumb;
                    if (item.FocusBlendLayer != null)
                        item.FocusBlendLayer.Source = thumb;
                }));
            }, TaskScheduler.Default);
        }

        var tg = new TransformGroup();
        tg.Children.Add(item.AnimSc);
        tg.Children.Add(item.DeckSc);
        tg.Children.Add(item.PullSc);
        tg.Children.Add(item.PullRot);
        tg.Children.Add(item.AnimTr);
        tg.Children.Add(item.DeckTr);
        cardElem.RenderTransform = tg;

        cardElem.MouseDown += (_, e) => OnItemMouseDown(item, e);
        cardElem.MouseMove += (_, e) => OnItemMouseMove(item, e);
        cardElem.MouseUp += (_, e) => OnItemMouseUp(item, e);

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

        double rawX = anchor switch
        {
            1 or 3 => wR - effW - pad,
            4 or 5 => wL + (wR - wL - effW) * 0.5,
            _ => wL + pad
        };

        double rawY = anchor switch
        {
            2 or 3 or 5 => wT + pad,
            _ => wB - effH - pad
        };

        // Snap resting anchor to exact physical device pixels so 1:1 Lanczos texels never undergo sub-pixel bilinear softening
        x = Math.Round(rawX * ws) / ws;
        y = Math.Round(rawY * ws) / ws;
    }

    private static FrameworkElement BuildCardVisual(
        int mode, BitmapSource? gpuBmp, double imgW, double imgH, double iosPad,
        double borderDip, double rimPadDip, bool hasFile,
        out DependencyObject? targetA, out DependencyObject? targetB,
        out Image? imgVis, out UIElement? brightenHost, out BrightenEffect? brightenFx, out SolidColorBrush? borderBr)
    {
        _ = hasFile;
        string tip = ResolveClickTooltip();

        imgVis = null;
        brightenHost = null;
        brightenFx = null;
        borderBr = null;

        if (mode == 1)
        {
            var img = new Image
            {
                Width = imgW + iosPad * 2.0,
                Height = imgH + iosPad * 2.0,
                Stretch = Stretch.Fill,
                Effect = new BlurEffect
                {
                    Radius = Math.Clamp(Math.Min(imgW, imgH) * 0.25, 18.0, 36.0),
                    KernelType = KernelType.Gaussian,
                    RenderingBias = RenderingBias.Performance
                },
                SnapsToDevicePixels = false
            };
            Canvas.SetLeft(img, -iosPad);
            Canvas.SetTop(img, -iosPad);
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);

            double shortInner = Math.Min(imgW, imgH);
            double innerRad = Math.Clamp(shortInner * 0.28, 2.0, 6.0);
            double outerRad = Math.Min(10.0, innerRad + borderDip + rimPadDip);

            var fx = new BrightenEffect { Amount = 1.0 };
            var innerHost = new Canvas
            {
                Width = imgW,
                Height = imgH,
                Background = Brushes.White,
                Clip = new RectangleGeometry(new Rect(0, 0, imgW, imgH), innerRad, innerRad),
                Effect = fx,
                SnapsToDevicePixels = false
            };
            innerHost.Children.Add(img);

            var bdrBrush = new SolidColorBrush(Color.FromArgb(98, 0, 0, 0)) { Opacity = 0.0 };

            targetA = img;
            targetB = null;
            imgVis = img;
            brightenHost = innerHost;
            brightenFx = fx;
            borderBr = bdrBrush;

            return new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(252, 252, 254)),
                BorderBrush = bdrBrush,
                BorderThickness = new Thickness(borderDip),
                CornerRadius = new CornerRadius(outerRad),
                Padding = new Thickness(rimPadDip),
                Cursor = Cursors.Hand,
                ToolTip = tip,
                Child = innerHost
            };
        }
        else
        {
            var ib = new ImageBrush(gpuBmp) { Stretch = Stretch.Fill };
            RenderOptions.SetBitmapScalingMode(ib, BitmapScalingMode.Linear);
            double photoRad = Math.Clamp(Math.Min(imgW, imgH) * 0.30, 2.0, 5.0);

            var imgRect = new Rectangle
            {
                RadiusX = photoRad,
                RadiusY = photoRad,
                Fill = ib,
                SnapsToDevicePixels = false
            };
            RenderOptions.SetBitmapScalingMode(imgRect, BitmapScalingMode.Linear);
            targetA = ib;
            targetB = imgRect;

            var hairline = new Border
            {
                CornerRadius = new CornerRadius(photoRad),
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

    private static double Sinc(double x)
    {
        if (Math.Abs(x) < 1e-8) return 1.0;
        double px = Math.PI * x;
        return Math.Sin(px) / px;
    }

    private static FilterSpan[] BuildLanczos3Spans(int srcLen, int dstLen)
    {
        var spans = new FilterSpan[dstLen];
        double step = srcLen / (double) dstLen;
        double scale = Math.Max(1.0, step);
        double support = 3.0 * scale;
        double invScale = 1.0 / scale;

        for (int i = 0; i < dstLen; i++)
        {
            double center = (i + 0.5) * step - 0.5;
            int left = Math.Max(0, (int) Math.Ceiling(center - support));
            int right = Math.Min(srcLen - 1, (int) Math.Floor(center + support));
            if (right < left)
                left = right = Math.Clamp((int) Math.Round(center), 0, srcLen - 1);

            int cnt = right - left + 1;
            var w = new float[cnt];
            double sum = 0.0;
            for (int k = 0; k < cnt; k++)
            {
                double d = ((left + k) - center) * invScale;
                double wk = Math.Abs(d) < 3.0 ? Sinc(d) * Sinc(d * (1.0 / 3.0)) : 0.0;
                w[k] = (float) wk;
                sum += wk;
            }

            if (Math.Abs(sum) > 1e-8)
            {
                float inv = (float) (1.0 / sum);
                for (int k = 0; k < cnt; k++)
                    w[k] *= inv;
            }
            else
            {
                w[0] = 1.0f;
            }

            spans[i] = new FilterSpan(left, w);
        }

        return spans;
    }

    // Separable 2-pass Lanczos-3 downsampler/resampler + mirror gutter baker straight from unmanaged RawBuf
    private static unsafe BitmapSource BuildMirrorPaddedThumbFromPtr(
        byte* sp, int srcW, int srcH, int srcStride, int innerW, int innerH, int fitW, int fitH, int padPx)
    {
        srcW = Math.Max(1, srcW);
        srcH = Math.Max(1, srcH);
        fitW = Math.Clamp(fitW, 1, innerW);
        fitH = Math.Clamp(fitH, 1, innerH);

        int outW = innerW + padPx * 2;
        int outH = innerH + padPx * 2;
        int outStride = outW * 4;
        int outByteLen = outH * outStride;
        byte[] dst = ArrayPool<byte>.Shared.Rent(outByteLen);

        var kx = BuildLanczos3Spans(srcW, fitW);
        var ky = BuildLanczos3Spans(srcH, fitH);

        bool horizFirst = (long) srcH * fitW <= (long) srcW * fitH;
        int tmpLen = horizFirst ? (srcH * fitW * 3) : (fitH * srcW * 3);
        float[] tmpBuf = ArrayPool<float>.Shared.Rent(tmpLen);

        try
        {
            fixed (byte* pDst = dst)
            fixed (float* pTmpBase = tmpBuf)
            {
                byte* dp = pDst;
                float* tp = pTmpBase;
                int offX = (innerW - fitW) >> 1;
                int offY = (innerH - fitH) >> 1;

                if (fitW < innerW || fitH < innerH)
                {
                    for (int y = 0; y < innerH; y++)
                    {
                        uint* dRow = (uint*) (dp + (long) (y + padPx) * outStride) + padPx;
                        for (int x = 0; x < innerW; x++)
                            dRow[x] = 0xFF1E2026u;
                    }
                }

                if (horizFirst)
                {
                    int tmpRowFloats = fitW * 3;
                    Parallel.For(0, srcH, y =>
                    {
                        byte* sRow = sp + (long) y * srcStride;
                        float* tRow = tp + (long) y * tmpRowFloats;
                        for (int x = 0; x < fitW; x++)
                        {
                            var span = kx[x];
                            int sIdx = span.Start << 2;
                            float[] w = span.Weights;
                            float sb = 0f, sg = 0f, sr = 0f;
                            for (int k = 0; k < w.Length; k++)
                            {
                                float wk = w[k];
                                sb += sRow[sIdx] * wk;
                                sg += sRow[sIdx + 1] * wk;
                                sr += sRow[sIdx + 2] * wk;
                                sIdx += 4;
                            }
                            int o = x * 3;
                            tRow[o] = Math.Clamp(sb, 0f, 255f);
                            tRow[o + 1] = Math.Clamp(sg, 0f, 255f);
                            tRow[o + 2] = Math.Clamp(sr, 0f, 255f);
                        }
                    });

                    Parallel.For(0, fitH, y =>
                    {
                        uint* dRow = (uint*) (dp + (long) (y + padPx + offY) * outStride) + padPx + offX;
                        var span = ky[y];
                        float[] w = span.Weights;
                        int yStart = span.Start;
                        for (int x = 0; x < fitW; x++)
                        {
                            int xOff = x * 3;
                            float sb = 0f, sg = 0f, sr = 0f;
                            for (int k = 0; k < w.Length; k++)
                            {
                                float wk = w[k];
                                float* tRow = tp + (long) (yStart + k) * tmpRowFloats + xOff;
                                sb += tRow[0] * wk;
                                sg += tRow[1] * wk;
                                sr += tRow[2] * wk;
                            }
                            uint ib = (uint) Math.Clamp((int) (sb + 0.5f), 0, 255);
                            uint ig = (uint) Math.Clamp((int) (sg + 0.5f), 0, 255);
                            uint ir = (uint) Math.Clamp((int) (sr + 0.5f), 0, 255);
                            dRow[x] = 0xFF000000u | (ir << 16) | (ig << 8) | ib;
                        }
                    });
                }
                else
                {
                    int tmpRowFloats = srcW * 3;
                    Parallel.For(0, fitH, y =>
                    {
                        float* tRow = tp + (long) y * tmpRowFloats;
                        var span = ky[y];
                        float[] w = span.Weights;
                        int yStart = span.Start;
                        for (int x = 0; x < srcW; x++)
                        {
                            int sIdx = x << 2;
                            float sb = 0f, sg = 0f, sr = 0f;
                            for (int k = 0; k < w.Length; k++)
                            {
                                float wk = w[k];
                                byte* sRow = sp + (long) (yStart + k) * srcStride + sIdx;
                                sb += sRow[0] * wk;
                                sg += sRow[1] * wk;
                                sr += sRow[2] * wk;
                            }
                            int o = x * 3;
                            tRow[o] = Math.Clamp(sb, 0f, 255f);
                            tRow[o + 1] = Math.Clamp(sg, 0f, 255f);
                            tRow[o + 2] = Math.Clamp(sr, 0f, 255f);
                        }
                    });

                    Parallel.For(0, fitH, y =>
                    {
                        uint* dRow = (uint*) (dp + (long) (y + padPx + offY) * outStride) + padPx + offX;
                        float* tRow = tp + (long) y * tmpRowFloats;
                        for (int x = 0; x < fitW; x++)
                        {
                            var span = kx[x];
                            int tIdx = span.Start * 3;
                            float[] w = span.Weights;
                            float sb = 0f, sg = 0f, sr = 0f;
                            for (int k = 0; k < w.Length; k++)
                            {
                                float wk = w[k];
                                sb += tRow[tIdx] * wk;
                                sg += tRow[tIdx + 1] * wk;
                                sr += tRow[tIdx + 2] * wk;
                                tIdx += 3;
                            }
                            uint ib = (uint) Math.Clamp((int) (sb + 0.5f), 0, 255);
                            uint ig = (uint) Math.Clamp((int) (sg + 0.5f), 0, 255);
                            uint ir = (uint) Math.Clamp((int) (sr + 0.5f), 0, 255);
                            dRow[x] = 0xFF000000u | (ir << 16) | (ig << 8) | ib;
                        }
                    });
                }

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

                var wb = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Pbgra32, null, (IntPtr) dp, outByteLen, outStride);
                wb.Freeze();
                return wb;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tmpBuf);
            ArrayPool<byte>.Shared.Return(dst);
        }
    }
}
