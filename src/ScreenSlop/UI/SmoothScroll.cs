using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ScreenSlop;

internal static class SmoothScroll
{
    private const double Lambda = 20.0; // frame-rate-independent exponential decay rate (1/s)

    private sealed class Track
    {
        public ScrollViewer? View;
        public FrameworkElement? SubTarget;
        public readonly TranslateTransform SubTrans = new();
        public double CurY;
        public double TargetY;
        public double LastAppliedY;
        public bool Active;
        public bool SubActive;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, Track> Map = new();
    private static readonly List<Track> Active = new();
    private static bool _inited;
    private static bool _rendering;
    private static long _lastTicks;

    public static void Init()
    {
        if (_inited) return;
        _inited = true;

        // Class handler keeps .NET 10 Fluent's thin Win11 ScrollBar style 100% intact instead of clobbering implicit Style
        EventManager.RegisterClassHandler(
            typeof(ScrollViewer),
            UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnPreviewMouseWheel));
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || sender is not ScrollViewer sv) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0) return;

        var inner = FindTargetScroller(e.OriginalSource as DependencyObject, sv);
        if (!ReferenceEquals(inner, sv)) return;

        if (sv.CanContentScroll || sv.ScrollableHeight <= 0) return;

        double max = sv.ScrollableHeight;
        double stepPer120 = sv.ActualHeight < 260 ? 52.0 : 78.0;
        double deltaY = -e.Delta * (stepPer120 / 120.0);

        if (!App.Inst.Config.AnimUi)
        {
            StopTrack(sv);
            sv.ScrollToVerticalOffset(Math.Clamp(sv.VerticalOffset + deltaY, 0.0, max));
            e.Handled = true;
            return;
        }

        var tr = Map.GetOrCreateValue(sv);
        tr.View = sv;

        if (!tr.Active)
        {
            tr.CurY = sv.VerticalOffset;
            tr.TargetY = sv.VerticalOffset;
            tr.LastAppliedY = tr.CurY;
        }
        else if (Math.Abs(sv.VerticalOffset - tr.LastAppliedY) > 1.5)
        {
            // User dragged scrollbar thumb or layout jumped mid-glide; re-sync instead of fighting them
            tr.CurY = sv.VerticalOffset;
            tr.TargetY = sv.VerticalOffset;
        }

        // Clamp & snap resting target to an exact physical pixel so sub-pixel glide settles with 0.00px end-snap
        double dpiY = SafeDpiY(sv);
        double rawTarget = Math.Clamp(tr.TargetY + deltaY, 0.0, max);
        tr.TargetY = rawTarget <= 0.0 || rawTarget >= max
            ? rawTarget
            : Math.Clamp(Math.Round(rawTarget * dpiY) / dpiY, 0.0, max);
        e.Handled = true;

        if (Math.Abs(tr.TargetY - tr.CurY) < 0.025)
            return;

        if (!tr.Active)
        {
            tr.Active = true;
            Active.Add(tr);
            EnsureLoop();
        }
    }

    private static ScrollViewer? FindTargetScroller(DependencyObject? src, ScrollViewer fallback)
    {
        var cur = src;
        while (cur != null)
        {
            if (cur is ScrollViewer cand && !cand.CanContentScroll && cand.ScrollableHeight > 0)
                return cand;
            if (ReferenceEquals(cur, fallback))
                break;
            cur = GetParentSafe(cur);
        }
        return fallback;
    }

    private static DependencyObject? GetParentSafe(DependencyObject d)
    {
        if (d is Visual or System.Windows.Media.Media3D.Visual3D)
            return VisualTreeHelper.GetParent(d);
        return LogicalTreeHelper.GetParent(d);
    }

    public static void Stop(ScrollViewer sv) => StopTrack(sv);

    public static void ScrollTo(ScrollViewer sv, double targetY, bool animate)
    {
        sv.UpdateLayout();
        double clamped = Math.Clamp(targetY, 0.0, Math.Max(0.0, sv.ScrollableHeight));
        if (!animate || sv.ScrollableHeight <= 0)
        {
            StopTrack(sv);
            sv.ScrollToVerticalOffset(clamped);
            return;
        }

        double dpiY = SafeDpiY(sv);
        double snapped = clamped <= 0.0 || clamped >= sv.ScrollableHeight
            ? clamped
            : Math.Clamp(Math.Round(clamped * dpiY) / dpiY, 0.0, sv.ScrollableHeight);

        var tr = Map.GetOrCreateValue(sv);
        tr.View = sv;
        tr.CurY = sv.VerticalOffset;
        tr.LastAppliedY = tr.CurY;
        tr.TargetY = snapped;
        if (Math.Abs(tr.TargetY - tr.CurY) < 0.05)
        {
            DetachSubpixel(tr);
            sv.ScrollToVerticalOffset(snapped);
            return;
        }
        if (!tr.Active)
        {
            tr.Active = true;
            Active.Add(tr);
            EnsureLoop();
        }
    }

    private static double SafeDpiY(Visual v)
    {
        double dy = VisualTreeHelper.GetDpi(v).DpiScaleY;
        return dy > 0 ? dy : 1.0;
    }

    private static void AttachSubpixel(Track tr, ScrollViewer sv)
    {
        if (tr.SubActive) return;
        if (sv.Content is not FrameworkElement fe || fe.ActualHeight > 3200.0) return;
        if (fe.RenderTransform != null &&
            !ReferenceEquals(fe.RenderTransform, Transform.Identity) &&
            !ReferenceEquals(fe.RenderTransform, tr.SubTrans))
            return;

        tr.SubTarget = fe;
        fe.RenderTransform = tr.SubTrans;
        Subpx.Begin(fe);
        tr.SubActive = true;
    }

    private static void DetachSubpixel(Track tr)
    {
        if (!tr.SubActive) return;
        tr.SubActive = false;
        tr.SubTrans.Y = 0.0;
        if (tr.SubTarget is { } fe)
        {
            if (ReferenceEquals(fe.RenderTransform, tr.SubTrans))
                fe.RenderTransform = Transform.Identity;
            Subpx.End(fe);
            tr.SubTarget = null;
        }
    }

    private static void StopTrack(ScrollViewer sv)
    {
        if (!Map.TryGetValue(sv, out var tr)) return;
        DetachSubpixel(tr);
        if (!tr.Active) return;
        tr.Active = false;
        Active.Remove(tr);
        if (Active.Count == 0) StopLoop();
    }

    private static void EnsureLoop()
    {
        if (_rendering) return;
        _rendering = true;
        _lastTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRenderFrame;
    }

    private static void StopLoop()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    private static void OnRenderFrame(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastTicks) / (double) Stopwatch.Frequency;
        _lastTicks = now;

        // Guard against first-frame zero dt or debugger pause spike
        if (dt <= 0.0) dt = 1.0 / 160.0;
        else if (dt > 0.05) dt = 0.05;

        double k = 1.0 - Math.Exp(-Lambda * dt);

        for (int i = Active.Count - 1; i >= 0; i--)
        {
            var tr = Active[i];
            var sv = tr.View;

            if (sv == null || !sv.IsLoaded || !sv.IsVisible || sv.ScrollableHeight <= 0)
            {
                DetachSubpixel(tr);
                tr.Active = false;
                Active.RemoveAt(i);
                continue;
            }

            // Detect external scrollbar thumb drag or Home/End jump
            if (Math.Abs(sv.VerticalOffset - tr.LastAppliedY) > 1.5)
            {
                DetachSubpixel(tr);
                tr.CurY = sv.VerticalOffset;
                tr.TargetY = sv.VerticalOffset;
                tr.Active = false;
                Active.RemoveAt(i);
                continue;
            }

            double max = sv.ScrollableHeight;
            tr.TargetY = Math.Clamp(tr.TargetY, 0.0, max);
            double diff = tr.TargetY - tr.CurY;

            if (Math.Abs(diff) <= 0.025)
            {
                tr.CurY = tr.TargetY;
                tr.LastAppliedY = tr.CurY;
                DetachSubpixel(tr);
                sv.ScrollToVerticalOffset(tr.CurY);
                tr.Active = false;
                Active.RemoveAt(i);
                continue;
            }

            tr.CurY += diff * k;
            AttachSubpixel(tr, sv);
            if (tr.SubActive)
            {
                // Split CurY into integer-pixel ScrollOffset + fractional GPU TranslateTransform remainder: exact sub-pixel glide!
                double dpiY = SafeDpiY(sv);
                double intY = Math.Clamp(Math.Floor(tr.CurY * dpiY) / dpiY, 0.0, max);
                if (Math.Abs(intY - tr.LastAppliedY) > 1e-6)
                {
                    tr.LastAppliedY = intY;
                    sv.ScrollToVerticalOffset(intY);
                }
                tr.SubTrans.Y = intY - tr.CurY;
            }
            else
            {
                tr.LastAppliedY = tr.CurY;
                sv.ScrollToVerticalOffset(tr.CurY);
            }
        }

        if (Active.Count == 0)
            StopLoop();
    }
}
