using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media.Animation;

namespace ScreenSlop;

public partial class MainWindow
{
    private readonly Dictionary<FrameworkElement, int> _foldToks = new();
    private readonly Dictionary<FrameworkElement, bool> _foldOpen = new();

    internal void SetNestedSections(FrameworkElement outer, bool show, FrameworkElement inner, bool showInner)
    {
        bool open = _foldOpen.GetValueOrDefault(outer, outer.Visibility == Visibility.Visible);
        if (show && !open)
            SetSectionOpen(inner, showInner, animate: false);
        SetSectionOpen(outer, show, animate: true);
        if (show && open)
            SetSectionOpen(inner, showInner, animate: true);
    }

    internal void SetSectionOpen(FrameworkElement panel, bool open, bool animate)
    {
        bool hadState = _foldOpen.TryGetValue(panel, out bool prevOpen);
        _foldOpen[panel] = open;

        animate = animate && IsLoaded && IsVisible && App.Inst.Config.AnimUi;
        if (!animate || (!hadState && open == (panel.Visibility == Visibility.Visible)))
        {
            _foldToks[panel] = (_foldToks.GetValueOrDefault(panel) + 1);
            panel.BeginAnimation(HeightProperty, null);
            panel.BeginAnimation(OpacityProperty, null);
            panel.Height = double.NaN;
            panel.Opacity = open ? 1.0 : 0.0;
            panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (hadState && prevOpen == open)
            return;

        int tok = _foldToks.GetValueOrDefault(panel) + 1;
        _foldToks[panel] = tok;

        var ease = Md3DecelEase.Shared;
        double curH = panel.Visibility == Visibility.Visible ? Math.Max(0.0, panel.ActualHeight) : 0.0;
        double curOp = panel.Visibility == Visibility.Visible ? panel.Opacity : 0.0;

        if (open)
        {
            panel.BeginAnimation(HeightProperty, null);
            panel.Height = double.NaN;
            panel.Visibility = Visibility.Visible;

            double availW = (panel.Parent as FrameworkElement)?.ActualWidth ?? 0.0;
            if (availW <= 1.0)
                availW = Math.Max(200.0, ActualWidth - (_navCollapsed ? NavCollapsedW : NavExpandedW) - 92.0);
            availW = Math.Max(40.0, availW - panel.Margin.Left - panel.Margin.Right);

            panel.Measure(new Size(availW, double.PositiveInfinity));
            double targetH = Math.Max(1.0, panel.DesiredSize.Height);

            panel.Height = curH;
            panel.Opacity = curOp;

            var hAnim = new DoubleAnimation(curH, targetH, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
            hAnim.Completed += (_, _) =>
            {
                if (_foldToks.GetValueOrDefault(panel) != tok || !_foldOpen.GetValueOrDefault(panel)) return;
                panel.BeginAnimation(HeightProperty, null);
                panel.Height = double.NaN;
            };
            panel.BeginAnimation(HeightProperty, hAnim);
            panel.BeginAnimation(OpacityProperty, new DoubleAnimation(curOp, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        }
        else
        {
            if (panel.Visibility != Visibility.Visible || curH <= 0.5)
            {
                panel.BeginAnimation(HeightProperty, null);
                panel.BeginAnimation(OpacityProperty, null);
                panel.Visibility = Visibility.Collapsed;
                panel.Height = double.NaN;
                panel.Opacity = 0.0;
                return;
            }

            var hAnim = new DoubleAnimation(curH, 0.0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease };
            hAnim.Completed += (_, _) =>
            {
                if (_foldToks.GetValueOrDefault(panel) != tok || _foldOpen.GetValueOrDefault(panel)) return;
                panel.BeginAnimation(HeightProperty, null);
                panel.BeginAnimation(OpacityProperty, null);
                panel.Visibility = Visibility.Collapsed;
                panel.Height = double.NaN;
                panel.Opacity = 0.0;
            };
            panel.BeginAnimation(HeightProperty, hAnim);
            panel.BeginAnimation(OpacityProperty, new DoubleAnimation(curOp, 0.0, TimeSpan.FromMilliseconds(175)) { EasingFunction = ease });
        }
    }
}
