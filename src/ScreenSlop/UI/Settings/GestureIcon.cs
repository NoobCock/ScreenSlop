using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace ScreenSlop;

// Self-pausing 20x20 SVG-path animated gesture icon:
//   0 = Left Click   (top-down mouse with flashing left button)
//   1 = Right Click  (top-down mouse with flashing right button)
//   2 = Middle Click (top-down mouse with flashing scroll wheel)
//   3 = Pull Up      (cursor pointer gliding upward)
//   4 = Pull Down    (cursor pointer gliding downward)
//   5 = Pull Left    (cursor pointer gliding leftward)
//   6 = Pull Right   (cursor pointer gliding rightward)
internal sealed class GestureIcon : Canvas
{
    private static readonly Geometry GeoMouseShell = ParseFrozen(
        "M 10,1.6 C 13.31,1.6 16.0,4.29 16.0,7.6 V 12.6 C 16.0,15.91 13.31,18.4 10,18.4 " +
        "C 6.69,18.4 4.0,15.91 4.0,12.6 V 7.6 C 4.0,4.29 6.69,1.6 10,1.6 Z " +
        "M 4.2,9.3 H 15.8 M 10,1.7 V 4.3 M 10,7.7 V 9.3 " +
        "M 10,4.3 C 10.55,4.3 11.0,4.75 11.0,5.3 V 6.7 C 11.0,7.25 10.55,7.7 10,7.7 " +
        "C 9.45,7.7 9.0,7.25 9.0,6.7 V 5.3 C 9.0,4.75 9.45,4.3 10,4.3 Z");

    private static readonly Geometry GeoLeftBtn = ParseFrozen(
        "M 10,1.7 C 6.75,1.7 4.1,4.35 4.1,7.6 V 9.3 H 10 V 7.7 " +
        "C 9.45,7.7 9.0,7.25 9.0,6.7 V 5.3 C 9.0,4.75 9.45,4.3 10,4.3 Z");

    private static readonly Geometry GeoRightBtn = ParseFrozen(
        "M 10,1.7 C 13.25,1.7 15.9,4.35 15.9,7.6 V 9.3 H 10 V 7.7 " +
        "C 10.55,7.7 11.0,7.25 11.0,6.7 V 5.3 C 11.0,4.75 10.55,4.3 10,4.3 Z");

    private static readonly Geometry GeoMiddleWheel = ParseFrozen(
        "M 10,3.85 C 10.85,3.85 11.55,4.55 11.55,5.4 V 6.6 C 11.55,7.45 10.85,8.15 10,8.15 " +
        "C 9.15,8.15 8.45,7.45 8.45,6.6 V 5.4 C 8.45,4.55 9.15,3.85 10,3.85 Z");

    private static readonly Geometry GeoCursorArrow = ParseFrozen(
        "M 6.6,4.5 L 6.6,13.7 L 8.95,11.55 L 10.55,14.9 L 11.95,14.2 L 10.35,10.95 L 13.5,10.95 Z");

    private readonly int _kind;
    private readonly Path? _btnFillPath;
    private readonly Path? _cursorPath;
    private readonly TranslateTransform? _cursorTr;
    private Storyboard? _sb;
    private bool _running;
    private Window? _hookedWin;

    public GestureIcon(int kind)
    {
        _kind = Math.Clamp(kind, 0, 6);
        Width = 20;
        Height = 20;
        Background = null;
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;

        if (_kind <= 2)
        {
            _btnFillPath = new Path
            {
                Data = _kind switch
                {
                    0 => GeoLeftBtn,
                    1 => GeoRightBtn,
                    _ => GeoMiddleWheel
                },
                Opacity = 0.92,
                SnapsToDevicePixels = false
            };
            _btnFillPath.SetResourceReference(Shape.FillProperty, "AccentFillColorDefaultBrush");

            var shell = new Path
            {
                Data = GeoMouseShell,
                StrokeThickness = 1.25,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                SnapsToDevicePixels = false
            };
            shell.SetResourceReference(Shape.StrokeProperty, "TextFillColorSecondaryBrush");

            if (_kind == 2)
            {
                Children.Add(shell);
                Children.Add(_btnFillPath);
            }
            else
            {
                Children.Add(_btnFillPath);
                Children.Add(shell);
            }
        }
        else
        {
            _cursorTr = new TranslateTransform(0, 0);
            _cursorPath = new Path
            {
                Data = GeoCursorArrow,
                StrokeThickness = 1.25,
                StrokeLineJoin = PenLineJoin.Round,
                RenderTransform = _cursorTr,
                SnapsToDevicePixels = false
            };
            _cursorPath.SetResourceReference(Shape.StrokeProperty, "TextFillColorPrimaryBrush");
            _cursorPath.SetResourceReference(Shape.FillProperty, "SubtleFillColorTertiaryBrush");

            Children.Add(_cursorPath);
        }

        Loaded += OnLifecycleChanged;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => SyncAnimationState();
    }

    private static Geometry ParseFrozen(string svg)
    {
        var g = Geometry.Parse(svg);
        g.Freeze();
        return g;
    }

    private static (double Dx, double Dy) PullDelta(int kind) => kind switch
    {
        3 => (0.0, -3.5), // Up
        4 => (0.0, 3.5),  // Down
        5 => (-3.7, 0.0), // Left
        _ => (3.7, 0.0)   // Right
    };

    private void OnLifecycleChanged(object sender, RoutedEventArgs e)
    {
        if (DesignerProperties.GetIsInDesignMode(this)) return;
        AnimGate.Shared.PropertyChanged -= OnAnimGateChanged;
        AnimGate.Shared.PropertyChanged += OnAnimGateChanged;

        var win = Window.GetWindow(this);
        if (!ReferenceEquals(win, _hookedWin))
        {
            if (_hookedWin != null)
                _hookedWin.StateChanged -= OnWindowStateChanged;
            _hookedWin = win;
            if (_hookedWin != null)
                _hookedWin.StateChanged += OnWindowStateChanged;
        }
        SyncAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AnimGate.Shared.PropertyChanged -= OnAnimGateChanged;
        if (_hookedWin != null)
        {
            _hookedWin.StateChanged -= OnWindowStateChanged;
            _hookedWin = null;
        }
        StopAnim(applyStaticPose: true);
    }

    private void OnAnimGateChanged(object? sender, PropertyChangedEventArgs e) => SyncAnimationState();
    private void OnWindowStateChanged(object? sender, EventArgs e) => SyncAnimationState();

    private void SyncAnimationState()
    {
        bool winMinimized = _hookedWin != null && _hookedWin.WindowState == WindowState.Minimized;
        bool shouldRun = IsLoaded && IsVisible && !winMinimized && AnimGate.Shared.Enabled;

        if (shouldRun)
            StartAnim();
        else
            StopAnim(applyStaticPose: true);
    }

    private void StartAnim()
    {
        if (_running) return;
        _running = true;
        _sb ??= BuildStoryboard();
        _sb.Begin();
    }

    private void StopAnim(bool applyStaticPose)
    {
        if (_running)
        {
            _running = false;
            _sb?.Stop();
        }
        if (!applyStaticPose) return;

        if (_btnFillPath != null)
        {
            _btnFillPath.Opacity = 0.92;
        }
        else if (_cursorPath != null && _cursorTr != null)
        {
            var (dx, dy) = PullDelta(_kind);
            _cursorPath.Opacity = 1.0;
            _cursorTr.X = dx * 0.45;
            _cursorTr.Y = dy * 0.45;
        }
    }

    private Storyboard BuildStoryboard()
    {
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };

        if (_kind <= 2 && _btnFillPath != null)
        {
            // Clear 1.15s mouse button blink: crisp press flash -> bright hold -> smooth release
            var blink = new DoubleAnimationUsingKeyFrames
            {
                Duration = new Duration(TimeSpan.FromMilliseconds(1150))
            };
            var decel = Md3DecelEase.Shared;
            blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.12, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            blink.KeyFrames.Add(new EasingDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), decel));
            blink.KeyFrames.Add(new LinearDoubleKeyFrame(1.00, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520))));
            blink.KeyFrames.Add(new EasingDoubleKeyFrame(0.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(920)), decel));
            blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1150))));

            Storyboard.SetTarget(blink, _btnFillPath);
            Storyboard.SetTargetProperty(blink, new PropertyPath(OpacityProperty));
            sb.Children.Add(blink);
        }
        else if (_cursorPath != null && _cursorTr != null)
        {
            // Cursor pointer gliding in target direction with quick cross-reset (never vanishes into an empty gap)
            var (dx, dy) = PullDelta(_kind);
            var decel = Md3DecelEase.Shared;
            var dur = new Duration(TimeSpan.FromMilliseconds(1300));

            var moveX = new DoubleAnimationUsingKeyFrames { Duration = dur };
            moveX.KeyFrames.Add(new DiscreteDoubleKeyFrame(-dx * 0.85, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            moveX.KeyFrames.Add(new LinearDoubleKeyFrame(-dx * 0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
            moveX.KeyFrames.Add(new EasingDoubleKeyFrame(dx, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(880)), decel));
            moveX.KeyFrames.Add(new LinearDoubleKeyFrame(dx, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1180))));
            moveX.KeyFrames.Add(new DiscreteDoubleKeyFrame(-dx * 0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1185))));
            moveX.KeyFrames.Add(new LinearDoubleKeyFrame(-dx * 0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300))));
            Storyboard.SetTarget(moveX, _cursorPath);
            Storyboard.SetTargetProperty(moveX, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.X)"));
            sb.Children.Add(moveX);

            var moveY = new DoubleAnimationUsingKeyFrames { Duration = dur };
            moveY.KeyFrames.Add(new DiscreteDoubleKeyFrame(-dy * 0.85, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            moveY.KeyFrames.Add(new LinearDoubleKeyFrame(-dy * 0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
            moveY.KeyFrames.Add(new EasingDoubleKeyFrame(dy, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(880)), decel));
            moveY.KeyFrames.Add(new LinearDoubleKeyFrame(dy, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1180))));
            moveY.KeyFrames.Add(new DiscreteDoubleKeyFrame(-dy * 0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1185))));
            moveY.KeyFrames.Add(new LinearDoubleKeyFrame(-dy * 0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300))));
            Storyboard.SetTarget(moveY, _cursorPath);
            Storyboard.SetTargetProperty(moveY, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));
            sb.Children.Add(moveY);

            var curOp = new DoubleAnimationUsingKeyFrames { Duration = dur };
            curOp.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.35, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            curOp.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), decel));
            curOp.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(980))));
            curOp.KeyFrames.Add(new EasingDoubleKeyFrame(0.18, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1180)), decel));
            curOp.KeyFrames.Add(new EasingDoubleKeyFrame(0.35, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300)), decel));
            Storyboard.SetTarget(curOp, _cursorPath);
            Storyboard.SetTargetProperty(curOp, new PropertyPath(OpacityProperty));
            sb.Children.Add(curOp);
        }

        return sb;
    }
}
