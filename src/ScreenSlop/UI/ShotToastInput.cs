using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenSlop;

internal sealed partial class ShotToastWin
{
    public static void RefreshActiveTooltips()
    {
        string tip = ResolveClickTooltip();
        foreach (var h in Hosts.Values)
        {
            foreach (var it in h._items)
                it.Card.ToolTip = tip;
        }
    }

    internal static string ActionShortName(ToastAct act) => act switch
    {
        ToastAct.Dismiss => L.S("关闭", "Dismiss"),
        ToastAct.PinSticker => L.S("磁贴", "Sticker"),
        ToastAct.BuiltInEditor => L.S("内置编辑", "Built-in Editor"),
        ToastAct.DefaultViewer => L.S("查看器", "Viewer"),
        ToastAct.ShowInFolder => L.S("定位目录", "Folder"),
        ToastAct.ExternalProgram => L.S("外置程序", "External App"),
        ToastAct.CopyImage => L.S("复制", "Copy"),
        ToastAct.QuickSave => L.S("快速保存", "Quick Save"),
        ToastAct.SaveAs => L.S("另存为", "Save As"),
        _ => ""
    };

    private static string ResolveClickTooltip()
    {
        var cfg = App.TryInst?.Config;
        if (cfg == null) return "";

        string[] gNames =
        [
            L.S("左键", "L-Click"),
            L.S("右键", "R-Click"),
            L.S("中键", "M-Click"),
            L.S("上拉", "Pull Up"),
            L.S("下拉", "Pull Down"),
            L.S("左拉", "Pull Left"),
            L.S("右拉", "Pull Right")
        ];

        var parts = new List<string>(7);
        for (int i = 0; i < 7; i++)
        {
            var act = cfg.GetGestureAct(i);
            if (act == ToastAct.None) continue;
            parts.Add($"{gNames[i]}: {ActionShortName(act)}");
        }
        return parts.Count > 0 ? string.Join("  |  ", parts) : L.S("预览卡片", "Preview Card");
    }

    private void EnsureHitTimerRunning()
    {
        if (_hitTimer == null)
        {
            _hitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _hitTimer.Tick += (_, _) => PollCursorHit();
        }
        if (!_hitTimer.IsEnabled)
            _hitTimer.Start();
    }

    private void UpdateItemScreenBounds(ToastItem item)
    {
        if (PresentationSource.FromVisual(item.Card) == null) return;
        double w = item.Card.ActualWidth > 0 ? item.Card.ActualWidth : item.CardW;
        double h = item.Card.ActualHeight > 0 ? item.Card.ActualHeight : item.CardH;

        Point p0 = item.Card.PointToScreen(new Point(0, 0));
        Point p1 = item.Card.PointToScreen(new Point(w, 0));
        Point p2 = item.Card.PointToScreen(new Point(w, h));
        Point p3 = item.Card.PointToScreen(new Point(0, h));

        item.PxL = (int) Math.Floor(Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X)));
        item.PxT = (int) Math.Floor(Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y)));
        item.PxR = (int) Math.Ceiling(Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X)));
        item.PxB = (int) Math.Ceiling(Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y)));
    }

    private void PollCursorHit()
    {
        if (_hwnd == IntPtr.Zero || _items.Count == 0 || App.TryInst?.TopOverlay != null)
        {
            SetPassThrough(true);
            return;
        }

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].DraggingSwipe && !_items[i].Closing)
            {
                SetPassThrough(false);
                return;
            }
        }

        if (!Win32.GetCursorPos(out var pt)) return;

        ToastItem? hitItem = null;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            if (!it.Landed || it.Closing) continue;
            if (pt.X >= it.PxL && pt.X <= it.PxR && pt.Y >= it.PxT && pt.Y <= it.PxB)
            {
                hitItem = it;
                break;
            }
        }

        SetPassThrough(hitItem == null);

        int newHovAnchor = hitItem?.Anchor ?? -1;
        if (newHovAnchor != _hoveredAnchor)
        {
            int prevAnchor = _hoveredAnchor;
            _hoveredAnchor = newHovAnchor;

            if (newHovAnchor >= 0)
            {
                foreach (var it in _items)
                {
                    if (!it.Closing && it.Anchor == newHovAnchor)
                        it.DwellTimer?.Stop();
                }
            }

            if (prevAnchor >= 0)
            {
                int stagger = 0;
                for (int i = _items.Count - 1; i >= 0; i--)
                {
                    var it = _items[i];
                    if (it.Landed && !it.Closing && it.Anchor == prevAnchor)
                    {
                        ArmItemDwell(it, 1400 + stagger * 320);
                        stagger++;
                    }
                }
            }
        }
    }

    private void ArmItemDwell(ToastItem item, int ms)
    {
        item.DwellTimer?.Stop();
        item.DwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        item.DwellTimer.Tick += (_, _) =>
        {
            item.DwellTimer?.Stop();
            if (_hoveredAnchor != item.Anchor && !item.DraggingSwipe && !item.Closing)
                BeginDismissItem(item, fast: false);
        };
        if (_hoveredAnchor != item.Anchor)
            item.DwellTimer.Start();
    }

    private static int ClassifyPullDirection(double dx, double dy)
    {
        // 3=PullUp, 4=PullDown, 5=PullLeft, 6=PullRight
        if (Math.Abs(dy) >= Math.Abs(dx))
            return dy < 0 ? 3 : 4;
        return dx < 0 ? 5 : 6;
    }

    private static double RubberDamp(double val, double knee, double tailSlope)
    {
        double a = Math.Abs(val);
        if (a <= knee) return val;
        return Math.Sign(val) * (knee + (a - knee) * tailSlope);
    }

    private void OnItemMouseDown(ToastItem item, MouseButtonEventArgs e)
    {
        if (item.Closing || !item.Landed || item.PullReverting) return;
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right or MouseButton.Middle))
            return;

        item.DwellTimer?.Stop();
        item.PressedBtn = e.ChangedButton;
        item.SwipeDown = e.GetPosition(_root);

        Point localPt = e.GetPosition(item.Card);
        double cw = item.Card.ActualWidth > 0 ? item.Card.ActualWidth : item.CardW;
        double ch = item.Card.ActualHeight > 0 ? item.Card.ActualHeight : item.CardH;
        item.GrabU = Math.Clamp(localPt.X / Math.Max(1.0, cw), 0.05, 0.95);
        item.GrabV = Math.Clamp(localPt.Y / Math.Max(1.0, ch), 0.05, 0.95);
        item.PullLeadOffset = default;
        item.PullLatchedSticker = false;

        item.DraggingSwipe = true;
        item.Card.CaptureMouse();
        e.Handled = true;
    }

    private void GetMonitorMetrics(out Win32.MONITORINFO mi, out double monScale, out double ws)
    {
        mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (_hMon == IntPtr.Zero || !Win32.GetMonitorInfo(_hMon, ref mi))
        {
            mi.rcMonitor = new Win32.RECT { Left = _winL, Top = _winT, Right = _winL + Math.Max(1, _winW), Bottom = _winT + Math.Max(1, _winH) };
            mi.rcWork = mi.rcMonitor;
        }
        monScale = 1.0;
        if (_hMon != IntPtr.Zero && Win32.GetDpiForMonitor(_hMon, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            monScale = dpiX / 96.0;
        ws = HostScale(monScale);
    }

    private static BitmapSource? TryResolvePullBitmapSync(ToastItem item)
    {
        var mat = item.MaterializeRetainedBitmap();
        if (mat != null)
            return mat;

        if (!string.IsNullOrEmpty(item.SavedPath) && File.Exists(item.SavedPath))
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(item.SavedPath, UriKind.Absolute);
                bi.EndInit();
                bi.Freeze();
                item.Bmp = bi;
                return bi;
            }
            catch { }
        }

        if (item.GpuThumb != null)
        {
            if (item.PadPx > 0 &&
                item.GpuThumb.PixelWidth >= item.PadPx * 2 + item.InnerPxW &&
                item.GpuThumb.PixelHeight >= item.PadPx * 2 + item.InnerPxH)
            {
                var cropped = new CroppedBitmap(item.GpuThumb, new Int32Rect(item.PadPx, item.PadPx, item.InnerPxW, item.InnerPxH));
                cropped.Freeze();
                return cropped;
            }
            return item.GpuThumb;
        }

        return null;
    }

    private bool EngageStickerPullMesh(ToastItem item, BitmapSource? explicitBmp = null, bool startDragLoop = true)
    {
        if (item.PullMesh != null) return true;
        var srcBmp = explicitBmp ?? TryResolvePullBitmapSync(item);
        if (srcBmp == null) return false;

        item.AnimTr.BeginAnimation(TranslateTransform.XProperty, null);
        item.AnimTr.BeginAnimation(TranslateTransform.YProperty, null);
        item.PullSc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        item.PullSc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        item.PullRot.BeginAnimation(RotateTransform.AngleProperty, null);
        item.AnimTr.X = 0;
        item.AnimTr.Y = 0;
        item.PullSc.ScaleX = 1.0;
        item.PullSc.ScaleY = 1.0;
        item.PullRot.Angle = 0.0;

        double cw = item.Card.ActualWidth > 0 ? item.Card.ActualWidth : item.CardW;
        double ch = item.Card.ActualHeight > 0 ? item.Card.ActualHeight : item.CardH;
        Rect cardOnRoot;
        try
        {
            cardOnRoot = item.Card.TransformToVisual(_root).TransformBounds(new Rect(0, 0, cw, ch));
        }
        catch
        {
            cardOnRoot = new Rect(item.BaseX + item.DeckTr.X, item.BaseY + item.DeckTr.Y, item.EffW, item.EffH);
        }

        GetMonitorMetrics(out var mi, out double monScale, out double ws);
        int borderDip = Math.Clamp(App.Inst.Config.StickerBorderSize, 0, 16);
        StickerWin.ComputeToastStickerPlacement(
            srcBmp.PixelWidth, srcBmp.PixelHeight, borderDip,
            new Win32.POINT { X = _winL + _winW / 2, Y = _winT + _winH / 2 },
            mi, monScale, out _, out PxRect sampleRc);

        double bakeDipW = Math.Max(cardOnRoot.Width, sampleRc.W / ws);
        double bakeDipH = Math.Max(cardOnRoot.Height, sampleRc.H / ws);
        var tex = StickerMesh.BakeCardTexture(srcBmp, bakeDipW, bakeDipH, borderDip, ws);

        var mesh = new StickerMesh(_root, tex, cardOnRoot, item.GrabU, item.GrabV);
        item.PullMesh = mesh;
        item.PullSourceBmp = srcBmp;
        item.PullOriginDip = cardOnRoot;
        item.PullLeadOffset = default;

        // Keep IsVisible == true via Opacity = 0 so WPF never drops mouse capture during full-screen drag!
        item.Card.BeginAnimation(UIElement.OpacityProperty, null);
        item.Card.Opacity = 0.0;

        if (startDragLoop)
            mesh.StartDrag();
        return true;
    }

    private void CommitMeshToSticker(ToastItem item, Vector clickImpulse, bool isClick)
    {
        var mesh = item.PullMesh;
        var srcBmp = item.PullSourceBmp;
        if (mesh == null || srcBmp == null) return;

        GetMonitorMetrics(out var mi, out double monScale, out double ws);
        int borderDip = Math.Clamp(App.Inst.Config.StickerBorderSize, 0, 16);

        double gU = isClick ? 0.5 : item.GrabU;
        double gV = isClick ? 0.5 : item.GrabV;
        double anchorRootX = isClick
            ? (item.PullOriginDip.X + 0.5 * item.PullOriginDip.Width)
            : (item.PullOriginDip.X + gU * item.PullOriginDip.Width + item.PullLeadOffset.X);
        double anchorRootY = isClick
            ? (item.PullOriginDip.Y + 0.5 * item.PullOriginDip.Height - 16.0 * Math.Max(0.5, item.UnitScale))
            : (item.PullOriginDip.Y + gV * item.PullOriginDip.Height + item.PullLeadOffset.Y);

        var releaseGlobalPt = new Win32.POINT
        {
            X = _winL + (int) Math.Round(anchorRootX * ws),
            Y = _winT + (int) Math.Round(anchorRootY * ws)
        };

        StickerWin.ComputeToastStickerPlacement(
            srcBmp.PixelWidth, srcBmp.PixelHeight, borderDip,
            releaseGlobalPt, mi, monScale,
            out double fitScale, out PxRect targetGlobalPx,
            gU, gV);

        Rect targetLocalDip = new(
            (targetGlobalPx.X - _winL) / ws,
            (targetGlobalPx.Y - _winT) / ws,
            targetGlobalPx.W / ws,
            targetGlobalPx.H / ws);

        // Detach mesh from ToastItem before RemoveItemImmediate so ReleaseVisualRefs leaves the live mesh untouched
        item.PullMesh = null;
        item.PullSourceBmp = null;

        var cloaked = StickerWin.SpawnCloakedAtTarget(srcBmp, fitScale, targetGlobalPx, monScale, item.Meta);
        _settlingMeshes.Add(mesh);

        int anchor = item.Anchor;
        RemoveItemImmediate(item);
        RestackAnchor(anchor);

        mesh.ReleaseToSticker(targetLocalDip, cloaked, clickImpulse, () =>
        {
            _settlingMeshes.Remove(mesh);
            ParkHostIfEmpty();
        });
    }

    private static void ComputePeelLead(double dx, double dy, double effDist, double tau, out double leadDx, out double leadDy)
    {
        // Smooth C-infinity adhesive peel: tacky 0.48 slope near 0 -> organic peel release -> exact 1:1 full-screen tracking
        double r = effDist / Math.Max(1.0, tau);
        double gain = 1.0 - 0.52 * Math.Exp(-r * r);
        leadDx = dx * gain;
        leadDy = dy * gain;
    }

    private void OnItemMouseMove(ToastItem item, MouseEventArgs e)
    {
        if (!item.DraggingSwipe || item.Closing || item.PullReverting || item.PressedBtn != MouseButton.Left)
            return;

        Point cur = e.GetPosition(_root);
        double rawDx = cur.X - item.SwipeDown.X;
        double rawDy = cur.Y - item.SwipeDown.Y;
        double rawDist = Math.Sqrt(rawDx * rawDx + rawDy * rawDy);
        double u = Math.Max(0.5, item.UnitScale);
        double dead = 5.0 * u;
        double thresh = 36.0 * u;

        if (rawDist <= dead)
        {
            if (item.PullMesh != null)
            {
                item.PullLeadOffset = default;
                item.PullMesh.UpdateDrag(0, 0, thresh);
            }
            return;
        }

        double effDist = rawDist - dead;
        double invRaw = effDist / rawDist;
        double dx = rawDx * invRaw;
        double dy = rawDy * invRaw;

        int dirIdx = ClassifyPullDirection(dx, dy);
        ToastAct act = App.Inst.Config.GetGestureAct(dirIdx);

        if (item.PullMesh != null)
        {
            if (!item.PullLatchedSticker)
            {
                if (act == ToastAct.PinSticker && effDist >= 26.0 * u)
                {
                    item.PullLatchedSticker = true;
                }
                else if (act != ToastAct.PinSticker && effDist >= 10.0 * u)
                {
                    // Switched direction before peeling free: hand back cleanly to non-sticker gesture
                    item.PullMesh.AbortImmediate();
                    item.PullMesh = null;
                    item.PullSourceBmp = null;
                    item.Card.Opacity = 1.0;
                }
            }

            if (item.PullMesh != null)
            {
                ComputePeelLead(dx, dy, effDist, 38.0 * u, out double leadDx, out double leadDy);
                item.PullLeadOffset = new Point(leadDx, leadDy);
                item.PullMesh.UpdateDrag(leadDx, leadDy, 38.0 * u);
                return;
            }
        }

        if (act == ToastAct.PinSticker && EngageStickerPullMesh(item))
        {
            if (effDist >= 26.0 * u)
                item.PullLatchedSticker = true;
            ComputePeelLead(dx, dy, effDist, 38.0 * u, out double leadDx, out double leadDy);
            item.PullLeadOffset = new Point(leadDx, leadDy);
            item.PullMesh!.UpdateDrag(leadDx, leadDy, 38.0 * u);
            return;
        }

        bool vertical = dirIdx is 3 or 4;

        item.AnimTr.BeginAnimation(TranslateTransform.XProperty, null);
        item.AnimTr.BeginAnimation(TranslateTransform.YProperty, null);
        item.PullSc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        item.PullSc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        item.PullRot.BeginAnimation(RotateTransform.AngleProperty, null);

        if (act == ToastAct.None)
        {
            item.AnimTr.X = RubberDamp(dx * 0.22, 12.0 * u, 0.12);
            item.AnimTr.Y = RubberDamp(dy * 0.22, 12.0 * u, 0.12);
            item.PullSc.ScaleX = 1.0;
            item.PullSc.ScaleY = 1.0;
            item.PullRot.Angle = 0.0;
            return;
        }

        if (act == ToastAct.Dismiss)
        {
            item.AnimTr.X = vertical ? dx * 0.20 : dx;
            item.AnimTr.Y = vertical ? dy : dy * 0.20;
            item.PullSc.ScaleX = 1.0;
            item.PullSc.ScaleY = 1.0;
            item.PullRot.Angle = 0.0;
            return;
        }

        double mainRaw = vertical ? dy : dx;
        double crossRaw = vertical ? dx : dy;
        double mainDisp = RubberDamp(mainRaw * 0.76, thresh * 0.85, 0.34);
        double crossDisp = RubberDamp(crossRaw * 0.22, 14.0 * u, 0.15);

        item.AnimTr.X = vertical ? crossDisp : mainDisp;
        item.AnimTr.Y = vertical ? mainDisp : crossDisp;

        double prog = Math.Clamp(Math.Abs(mainRaw) / (thresh * 1.35), 0.0, 1.25);
        double lift = 1.0 + 0.035 * Math.Min(1.0, prog);
        item.PullSc.ScaleX = lift;
        item.PullSc.ScaleY = lift;
        item.PullRot.Angle = 0.0;
    }

    private async void OnItemMouseUp(ToastItem item, MouseButtonEventArgs e)
    {
        if (!item.DraggingSwipe || e.ChangedButton != item.PressedBtn)
            return;

        item.DraggingSwipe = false;
        if (item.Card.IsMouseCaptured)
            item.Card.ReleaseMouseCapture();

        if (item.Closing || item.PullReverting)
            return;

        Point cur = e.GetPosition(_root);
        double rawDx = cur.X - item.SwipeDown.X;
        double rawDy = cur.Y - item.SwipeDown.Y;
        double rawDist = Math.Sqrt(rawDx * rawDx + rawDy * rawDy);
        double u = Math.Max(0.5, item.UnitScale);
        e.Handled = true;

        if (e.ChangedButton == MouseButton.Right)
        {
            if (Math.Abs(rawDx) < 24 * u && Math.Abs(rawDy) < 24 * u)
                await ExecuteGestureAsync(item, gestureIdx: 1, 0, 0);
            return;
        }

        if (e.ChangedButton == MouseButton.Middle)
        {
            if (Math.Abs(rawDx) < 24 * u && Math.Abs(rawDy) < 24 * u)
                await ExecuteGestureAsync(item, gestureIdx: 2, 0, 0);
            return;
        }

        double clickTol = 8.0 * u;
        double dead = 5.0 * u;
        double effDist = Math.Max(0.0, rawDist - dead);

        if (item.PullMesh != null)
        {
            if (rawDist < clickTol && !item.PullLatchedSticker)
            {
                item.PullMesh.AbortImmediate();
                item.PullMesh = null;
                item.PullSourceBmp = null;
                item.Card.Opacity = 1.0;
                await ExecuteGestureAsync(item, gestureIdx: 0, 0, 0);
                return;
            }

            bool commit = (item.PullLatchedSticker && effDist >= 16.0 * u) || (!item.PullLatchedSticker && effDist >= 32.0 * u);
            if (commit)
            {
                CommitMeshToSticker(item, clickImpulse: default, isClick: false);
                return;
            }

            item.PullReverting = true;
            item.PullMesh.RevertToOrigin(() =>
            {
                item.PullMesh = null;
                item.PullSourceBmp = null;
                item.PullReverting = false;
                if (!item.Closing)
                {
                    item.Card.Opacity = 1.0;
                    UpdateItemScreenBounds(item);
                    ArmItemDwell(item, 1800);
                }
            });
            return;
        }

        // Left button: distinguish click vs 4-way directional pull
        if (rawDist < clickTol)
        {
            SnapBackPullTransforms(item, fast: true);
            await ExecuteGestureAsync(item, gestureIdx: 0, 0, 0);
            return;
        }

        double invRaw = rawDist > 1e-6 ? effDist / rawDist : 0.0;
        double dx = rawDx * invRaw;
        double dy = rawDy * invRaw;

        int dirIdx = ClassifyPullDirection(dx, dy);
        double mainDist = dirIdx is 3 or 4 ? Math.Abs(dy) : Math.Abs(dx);
        ToastAct act = App.Inst.Config.GetGestureAct(dirIdx);

        if (mainDist >= 32.0 * u && act != ToastAct.None)
        {
            await ExecuteGestureAsync(item, dirIdx, dx, dy);
            return;
        }

        SnapBackPullTransforms(item, fast: false);
    }

    private static void SnapBackPullTransforms(ToastItem item, bool fast)
    {
        if (item.Closing) return;
        bool tempCache = item.Card.CacheMode == null && item.ImgVisual?.Effect == null && item.BrightenHost?.Effect == null;
        if (tempCache) item.Card.CacheMode = Subpx.LayerCache;

        var dur = TimeSpan.FromMilliseconds(fast ? 90 : 210);
        var ease = Md3DecelEase.Shared;

        item.AnimTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
        var backY = new DoubleAnimation(0.0, dur) { EasingFunction = ease };
        backY.Completed += (_, _) =>
        {
            if (tempCache && !item.Closing && ReferenceEquals(item.Card.CacheMode, Subpx.LayerCache))
                item.Card.CacheMode = null;
            if (item.Landed && !item.Closing)
                item.Host.UpdateItemScreenBounds(item);
        };
        item.AnimTr.BeginAnimation(TranslateTransform.YProperty, backY);
        item.PullSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        item.PullSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        item.PullRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
    }

    private async Task<BitmapSource?> ResolveItemBitmapAsync(ToastItem item)
    {
        var mat = item.MaterializeRetainedBitmap();
        if (mat != null)
            return mat;

        string savedFile = await ResolveSavedPathAsync(item);
        if (!string.IsNullOrEmpty(savedFile) && File.Exists(savedFile))
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(savedFile, UriKind.Absolute);
                bi.EndInit();
                bi.Freeze();
                item.Bmp = bi;
                return bi;
            }
            catch { }
        }

        return item.GpuThumb;
    }

    private static async Task<string> ResolveSavedPathAsync(ToastItem item)
    {
        string path = item.SavedPath;
        if (string.IsNullOrEmpty(path) && item.SaveTask != null)
        {
            try { path = await item.SaveTask; } catch { }
            if (!string.IsNullOrEmpty(path)) item.SavedPath = path;
        }
        return path;
    }

    private async Task ExecuteGestureAsync(ToastItem item, int gestureIdx, double pullDx, double pullDy)
    {
        if (item.Closing) return;
        var cfg = App.Inst.Config;
        ToastAct act = cfg.GetGestureAct(gestureIdx);

        int dirX = gestureIdx == 5 ? -1 : (gestureIdx == 6 ? 1 : 0);
        int dirY = gestureIdx == 3 ? -1 : (gestureIdx == 4 ? 1 : 0);

        switch (act)
        {
            case ToastAct.None:
                SnapBackPullTransforms(item, fast: false);
                return;

            case ToastAct.Dismiss:
                BeginDismissItem(item, fast: true, swipeDirX: dirX, swipeDirY: dirY);
                return;

            case ToastAct.PinSticker:
            {
                var bmp = await ResolveItemBitmapAsync(item);
                if (item.Closing) return;
                if (bmp == null)
                {
                    SnapBackPullTransforms(item, fast: false);
                    return;
                }

                Vector pullVec = (Math.Abs(pullDx) > 1 || Math.Abs(pullDy) > 1)
                    ? new Vector(pullDx, pullDy)
                    : new Vector(0, -1);
                if (pullVec.Length > 0.001)
                    pullVec.Normalize();

                item.GrabU = 0.5;
                item.GrabV = 0.5;
                if (EngageStickerPullMesh(item, explicitBmp: bmp, startDragLoop: false))
                {
                    CommitMeshToSticker(item, clickImpulse: pullVec, isClick: true);
                    return;
                }

                UpdateItemScreenBounds(item);
                var startRc = new PxRect(item.PxL, item.PxT, Math.Max(16, item.PxR - item.PxL), Math.Max(16, item.PxB - item.PxT));
                int anchor = item.Anchor;
                var meta = item.Meta;
                RemoveItemImmediate(item);
                RestackAnchor(anchor);

                StickerWin.Spawn(bmp, startRc, pullVec, fromToast: true, meta: meta);
                return;
            }

            case ToastAct.BuiltInEditor:
            {
                var bmp = await ResolveItemBitmapAsync(item);
                var globalRc = item.GlobalSrc;
                BeginDismissItem(item, fast: true, swipeDirX: dirX, swipeDirY: dirY);
                if (bmp != null)
                    ScrollEditWin.OpenFromBitmap(bmp, globalRc);
                return;
            }

            case ToastAct.CopyImage:
            {
                var bmp = await ResolveItemBitmapAsync(item);
                if (bmp != null)
                    Exporter.CopyBitmapToClipboard(bmp);
                BeginDismissItem(item, fast: true, swipeDirX: dirX, swipeDirY: dirY);
                return;
            }

            case ToastAct.QuickSave:
            {
                string path = await ResolveSavedPathAsync(item);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    var bmp = await ResolveItemBitmapAsync(item);
                    if (bmp != null)
                    {
                        path = await Exporter.SaveBitmapToDefaultAsync(bmp, cfg, item.Meta);
                        if (!string.IsNullOrEmpty(path))
                            item.SavedPath = path;
                    }
                }
                if (cfg.NotifyOnSave && !string.IsNullOrEmpty(path))
                    App.Inst.NotifyUser(L.S($"已保存至 {Path.GetFileName(path)}", $"Saved to {Path.GetFileName(path)}"));
                BeginDismissItem(item, fast: true, swipeDirX: dirX, swipeDirY: dirY);
                return;
            }

            case ToastAct.SaveAs:
            {
                var bmp = await ResolveItemBitmapAsync(item);
                if (bmp == null)
                {
                    SnapBackPullTransforms(item, fast: false);
                    return;
                }
                SnapBackPullTransforms(item, fast: true);

                string defExt = cfg.DefaultExt;
                DateTime now = DateTime.Now;
                var meta = item.Meta ?? new NameFmt.CaptureMeta(bmp.PixelWidth, bmp.PixelHeight, "", "");
                string initDir = NameFmt.ResolveDirectory(cfg, now, isPreview: true, out _, meta);
                string initName = NameFmt.ResolveFileName(cfg, now, cfg.AutoIncrement + 1, isPreview: true, out _, meta);
                if (!initName.EndsWith(defExt, StringComparison.OrdinalIgnoreCase))
                    initName += defExt;

                var dlg = new SaveFileDialog
                {
                    Title = L.S("另存截屏", "Save Screenshot As"),
                    InitialDirectory = Directory.Exists(initDir) ? initDir : (Directory.Exists(cfg.SaveDir) ? cfg.SaveDir : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
                    FileName = initName,
                    DefaultExt = defExt,
                    FilterIndex = Math.Clamp(cfg.ImgFormat, 0, 4) + 1,
                    Filter = L.S(
                        "PNG 无损图像 (*.png)|*.png|JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP 图像 (*.webp)|*.webp|AVIF 图像 (*.avif)|*.avif|BMP 位图 (*.bmp)|*.bmp",
                        "PNG Image (*.png)|*.png|JPEG Image (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP Image (*.webp)|*.webp|AVIF Image (*.avif)|*.avif|BMP Bitmap (*.bmp)|*.bmp")
                };

                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    ArmItemDwell(item, 2200);
                    return;
                }

                string chosen = dlg.FileName;
                BeginDismissItem(item, fast: true);
                string saved = await Exporter.SaveBitmapToPathAsync(bmp, chosen, cfg);
                if (!string.IsNullOrEmpty(saved))
                    item.SavedPath = saved;
                return;
            }

            case ToastAct.ShowInFolder:
            {
                string path = await ResolveSavedPathAsync(item);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    var bmp = await ResolveItemBitmapAsync(item);
                    if (bmp != null)
                    {
                        path = await Exporter.SaveBitmapToDefaultAsync(bmp, cfg, item.Meta);
                        if (!string.IsNullOrEmpty(path))
                            item.SavedPath = path;
                    }
                }
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
                    catch { }
                }
                BeginDismissItem(item, fast: true, swipeDirX: dirX, swipeDirY: dirY);
                return;
            }

            case ToastAct.DefaultViewer:
            case ToastAct.ExternalProgram:
            {
                string extExe = "";
                if (act == ToastAct.ExternalProgram)
                {
                    extExe = cfg.GetGestureExt(gestureIdx);
                    if (string.IsNullOrEmpty(extExe) || !File.Exists(extExe))
                        extExe = (cfg.ExternalEditorPath ?? "").Trim().Trim('"');

                    if (string.IsNullOrEmpty(extExe) || !File.Exists(extExe))
                    {
                        SnapBackPullTransforms(item, fast: true);
                        var dlg = new OpenFileDialog
                        {
                            Title = L.S("选择外置程序", "Select External Program"),
                            Filter = L.S(
                                "可执行程序 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
                                "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All Files (*.*)|*.*")
                        };
                        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                        {
                            ArmItemDwell(item, 2200);
                            return;
                        }
                        extExe = dlg.FileName;
                        cfg.SetGestureExt(gestureIdx, extExe);
                        cfg.Save();
                        App.TryInst?.MainWin?.SyncGestureExternalText(gestureIdx, extExe);
                    }
                }

                string path = await ResolveSavedPathAsync(item);
                string targetFile = (!string.IsNullOrEmpty(path) && File.Exists(path)) ? path : item.TempPath;
                if (string.IsNullOrEmpty(targetFile) || !File.Exists(targetFile))
                {
                    var bmp = await ResolveItemBitmapAsync(item);
                    if (bmp != null)
                    {
                        targetFile = await Exporter.SaveBitmapToTempAsync(bmp, cfg);
                        if (!string.IsNullOrEmpty(targetFile))
                            item.TempPath = targetFile;
                    }
                }

                if (!string.IsNullOrEmpty(targetFile) && File.Exists(targetFile))
                {
                    try
                    {
                        if (act == ToastAct.ExternalProgram)
                            Process.Start(new ProcessStartInfo { FileName = extExe, Arguments = $"\"{targetFile}\"", UseShellExecute = true });
                        else
                            Process.Start(new ProcessStartInfo(targetFile) { UseShellExecute = true });
                    }
                    catch { }
                }

                BeginDismissItem(item, fast: true, swipeDirX: dirX, swipeDirY: dirY);
                return;
            }
        }
    }
}
