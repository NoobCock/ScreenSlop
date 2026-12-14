using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace ScreenSlop;

internal sealed partial class ShotToastWin
{
    private void StartIosAnim(ToastItem item, Win32.MONITORINFO mi, double ws, bool wasEmpty)
    {
        double monW = Math.Max(16, mi.rcMonitor.W / ws);
        double monH = Math.Max(16, mi.rcMonitor.H / ws);
        double srcX = (item.GlobalSrc.X - mi.rcMonitor.Left) / ws;
        double srcY = (item.GlobalSrc.Y - mi.rcMonitor.Top) / ws;
        double srcW = Math.Clamp(item.GlobalSrc.W / ws, 16, monW);
        double srcH = Math.Clamp(item.GlobalSrc.H / ws, 16, monH);

        double startCx = Math.Clamp(srcX + srcW * 0.5, 0, monW);
        double startCy = Math.Clamp(srcY + srcH * 0.5, 0, monH);
        double endCx = item.BaseX + item.EffW * 0.5;
        double endCy = item.BaseY + item.EffH * 0.5;

        double startSx = srcW / Math.Max(1, item.EffW);
        double startSy = srcH / Math.Max(1, item.EffH);

        item.AnimSc.ScaleX = startSx;
        item.AnimSc.ScaleY = startSy;
        item.AnimTr.X = startCx - endCx;
        item.AnimTr.Y = startCy - endCy;

        if (wasEmpty)
        {
            _root.UpdateLayout();
            Win32.SetCloak(_hwnd, false);
        }

        var flyDelay = TimeSpan.FromMilliseconds(16);
        var flyDur = TimeSpan.FromMilliseconds(600);
        var flashLead = TimeSpan.FromMilliseconds(120);
        var emphDecel = Md3DecelEase.Shared;

        item.AnimSc.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startSx, 1.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel });
        item.AnimSc.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(startSy, 1.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel });
        item.AnimTr.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(startCx - endCx, 0.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel });
        var flyY = new DoubleAnimation(startCy - endCy, 0.0, flyDur) { BeginTime = flyDelay, EasingFunction = emphDecel };
        flyY.Completed += (_, _) => OnItemLanded(item, 2900, promoteHighQualityNow: false);
        item.AnimTr.BeginAnimation(TranslateTransform.YProperty, flyY);

        item.OuterBorderBrush?.BeginAnimation(Brush.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(420))
            {
                BeginTime = TimeSpan.FromMilliseconds(140),
                EasingFunction = emphDecel
            });

        // Reveal the blurred thumbnail just before landing, then bring it into focus.
        if (item.WhiteVeil != null)
        {
            var holdWhite = new DoubleAnimation(1.0, 0.96, flyDelay + flyDur - flashLead);
            holdWhite.Completed += (_, _) =>
            {
                if (item.Closing) return;

                item.Card.CacheMode = null;

                if (item.ImgVisual != null)
                {
                    if (item.ImgVisual.Source == null && item.ThumbTask != null)
                    {
                        try
                        {
                            item.GpuThumb ??= item.ThumbTask.GetAwaiter().GetResult();
                            item.ImgVisual.Source = item.GpuThumb;
                        }
                        catch { }
                    }
                    item.ImgVisual.Visibility = Visibility.Visible;
                }

                StartFocus(item, TimeSpan.FromMilliseconds(100));

                var fadeWhite = new DoubleAnimation(0.96, 0.0, TimeSpan.FromMilliseconds(630))
                {
                    EasingFunction = emphDecel
                };
                fadeWhite.Completed += (_, _) =>
                {
                    if (item.WhiteVeil != null)
                        item.WhiteVeil.Visibility = Visibility.Collapsed;
                };
                item.WhiteVeil.BeginAnimation(UIElement.OpacityProperty, fadeWhite);
            };
            item.WhiteVeil.BeginAnimation(UIElement.OpacityProperty, holdWhite);
        }
    }

    private static void StartFocus(ToastItem item, TimeSpan delay)
    {
        if (item.ImgVisual is not { Parent: Canvas host, Effect: BlurEffect blur } img) return;

        // WPF truncates Gaussian radii to integers. Blend adjacent kernels on the same thumbnail.
        double start = Math.Floor(blur.Radius);
        var next = blur.Clone();
        var layer = new Image
        {
            Source = img.Source,
            Width = img.Width,
            Height = img.Height,
            Stretch = img.Stretch,
            Effect = next,
            Opacity = 0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(layer, Canvas.GetLeft(img));
        Canvas.SetTop(layer, Canvas.GetTop(img));
        host.Children.Insert(host.Children.IndexOf(img) + 1, layer);

        var focus = new ParallelTimeline(delay, TimeSpan.FromMilliseconds(660))
        {
            AccelerationRatio = 0.70,
            DecelerationRatio = 0.20
        };
        focus.CurrentTimeInvalidated += (sender, _) =>
        {
            if (sender is not Clock { CurrentProgress: double t } || item.Closing) return;
            // Spend more time on small radii, where a single step brings text into focus.
            double radius = start * (1.0 - t) / (1.0 + start * t / 1.65);
            if (radius > 2.0)
            {
                double lo = Math.Floor(radius);
                if (blur.Radius != lo)
                {
                    blur.Radius = lo;
                    next.Radius = lo + 1;
                }
                layer.Opacity = radius - lo;
            }
            else
            {
                // Finish on the unfiltered thumbnail so removing the effect cannot change sharpness.
                if (layer.Effect != null)
                {
                    blur.Radius = 2.0;
                    layer.Effect = null;
                    RenderOptions.SetBitmapScalingMode(layer, BitmapScalingMode.HighQuality);
                }
                layer.Opacity = 1.0 - radius / 2.0;
            }
        };
        focus.RemoveRequested += (_, _) => host.Children.Remove(layer);
        focus.Completed += (_, _) =>
        {
            if (item.Closing) return;
            host.Children.Remove(layer);
            img.Effect = null;
            item.FocusClock = null;
            PromoteHighQualityScaling(item);
        };
        item.FocusClock = focus.CreateClock();
    }

    private void StartPhotoAnim(ToastItem item, double u, bool wasEmpty)
    {
        bool fromTop = item.Anchor is 2 or 3 or 5;
        double startY = (fromTop ? -22.0 : 22.0) * u;

        item.Card.Opacity = 0.0;
        item.AnimSc.ScaleX = 0.93;
        item.AnimSc.ScaleY = 0.93;
        item.AnimTr.Y = startY;

        if (wasEmpty)
        {
            _root.UpdateLayout();
            Win32.SetCloak(_hwnd, false);
        }

        var dur = TimeSpan.FromMilliseconds(320);
        var ease = Md3DecelEase.Shared;

        item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        item.AnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
        item.AnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
        var popY = new DoubleAnimation(startY, 0.0, dur) { EasingFunction = ease };
        popY.Completed += (_, _) => OnItemLanded(item, 2500);
        item.AnimTr.BeginAnimation(TranslateTransform.YProperty, popY);
    }

    private void RestackAnchor(int anchor)
    {
        // Order alive cards at this anchor from newest (depth 0) to oldest (depth 1, 2, ...)
        int depth = 0;
        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(210);

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            if (it.Closing || it.Anchor != anchor) continue;

            int vis = Math.Min(depth, 3);
            double u = it.UnitScale;

            double dx = anchor switch
            {
                0 or 2 => 6.0 * vis * u,
                1 or 3 => -6.0 * vis * u,
                _ => 0.0
            };
            double dy = anchor switch
            {
                2 or 3 or 5 => 6.0 * vis * u,
                _ => -6.0 * vis * u
            };
            double sc = 1.0 - 0.025 * vis;

            if (vis == 0 && !it.Landed)
            {
                it.DeckTr.X = 0;
                it.DeckTr.Y = 0;
                it.DeckSc.ScaleX = 1.0;
                it.DeckSc.ScaleY = 1.0;
            }
            else
            {
                bool tempCache = it.Landed && !it.Closing && it.Card.CacheMode == null && it.ImgVisual?.Effect == null;
                if (tempCache) it.Card.CacheMode = Subpx.LayerCache;
                it.DeckSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(sc, dur) { EasingFunction = ease });
                it.DeckSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(sc, dur) { EasingFunction = ease });
                it.DeckTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, dur) { EasingFunction = ease });
                var animDy = new DoubleAnimation(dy, dur) { EasingFunction = ease };
                var captured = it;
                animDy.Completed += (_, _) =>
                {
                    if (tempCache && !captured.Closing && ReferenceEquals(captured.Card.CacheMode, Subpx.LayerCache))
                        captured.Card.CacheMode = null;
                    if (captured.Landed && !captured.Closing) UpdateItemScreenBounds(captured);
                };
                it.DeckTr.BeginAnimation(TranslateTransform.YProperty, animDy);
            }

            depth++;
        }
    }

    private static void PromoteHighQualityScaling(ToastItem item)
    {
        if (item.ScaleTargetA != null)
            RenderOptions.SetBitmapScalingMode(item.ScaleTargetA, BitmapScalingMode.HighQuality);
        if (item.ScaleTargetB != null)
            RenderOptions.SetBitmapScalingMode(item.ScaleTargetB, BitmapScalingMode.HighQuality);
    }

    private void OnItemLanded(ToastItem item, int dwellMs, bool promoteHighQualityNow = true)
    {
        if (item.Closing) return;
        item.Landed = true;

        if (item.Mode != 1)
            item.Card.CacheMode = null;

        if (promoteHighQualityNow)
            PromoteHighQualityScaling(item);

        UpdateItemScreenBounds(item);
        EnsureHitTimerRunning();
        PollCursorHit();
        ArmItemDwell(item, dwellMs);
    }

    private void BeginDismissItem(ToastItem item, bool fast, int swipeDirX = 0)
    {
        if (item.Closing) return;
        item.Closing = true;
        item.DwellTimer?.Stop();
        item.Card.IsHitTestVisible = false;

        RestackAnchor(item.Anchor);
        PollCursorHit();

        var dur = TimeSpan.FromMilliseconds(fast ? 170 : 260);
        double u = item.UnitScale;
        if (item.ImgVisual?.Effect == null)
            item.Card.CacheMode = Subpx.LayerCache;

        if (item.Mode == 1)
        {
            // Official MD3 Emphasized Accelerate for iOS card exit
            var ease = Md3AccelEase.Shared;
            if (item.Anchor is 4 or 5 && swipeDirX == 0)
            {
                double outY = item.Anchor == 5 ? -(item.BaseY + item.EffH + 36 * u) : (_root.Height - item.BaseY + 36 * u);
                var slideY = new DoubleAnimation(outY, dur) { EasingFunction = ease };
                slideY.Completed += (_, _) => RemoveItemImmediate(item);
                item.AnimTr.BeginAnimation(TranslateTransform.YProperty, slideY);
            }
            else
            {
                bool goRight = swipeDirX > 0 || (swipeDirX == 0 && item.Anchor is 1 or 3);
                double outX = goRight
                    ? (_root.Width - item.BaseX + 40 * u)
                    : -(item.BaseX + item.EffW + 40 * u);
                var slideX = new DoubleAnimation(outX, dur) { EasingFunction = ease };
                slideX.Completed += (_, _) => RemoveItemImmediate(item);
                item.AnimTr.BeginAnimation(TranslateTransform.XProperty, slideX);
            }
            item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
        }
        else
        {
            var ease = Md3EmphasizedEase.Shared;
            bool toTop = item.Anchor is 2 or 3 or 5;
            var sink = new DoubleAnimation((toTop ? -20.0 : 20.0) * u, dur) { EasingFunction = ease };
            sink.Completed += (_, _) => RemoveItemImmediate(item);
            item.AnimTr.BeginAnimation(TranslateTransform.YProperty, sink);
            item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
        }
    }
}
