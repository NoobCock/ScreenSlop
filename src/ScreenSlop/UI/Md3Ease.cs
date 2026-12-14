using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ScreenSlop;

public sealed class Md3EmphasizedEase : EasingFunctionBase
{
    public static readonly Md3EmphasizedEase Shared = CreateFrozen();

    public Md3EmphasizedEase()
    {
        // EasingFunctionBase defaults to EaseOut (1 - f(1 - t)), which flips asymmetric splines upside down.
        // EaseIn forces WPF to pass normalizedTime straight into EaseInCore(t) untouched.
        EasingMode = EasingMode.EaseIn;
    }

    private static Md3EmphasizedEase CreateFrozen()
    {
        var e = new Md3EmphasizedEase();
        e.Freeze();
        return e;
    }

    protected override Freezable CreateInstanceCore() => new Md3EmphasizedEase();

    protected override double EaseInCore(double t) => EvalEmphasized(t);

    // Official MD3 Emphasized 2-segment path:
    // [0, 1/6] -> [0, 0.4] via EmphasizedAccelerate cubic-bezier(0.3, 0.0, 0.8, 0.15)
    // [1/6, 1] -> [0.4, 1] via EmphasizedDecelerate cubic-bezier(0.05, 0.7, 0.1, 1.0)
    public static double EvalEmphasized(double t)
    {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;

        const double splitX = 1.0 / 6.0;
        if (t <= splitX)
            return 0.4 * EvalBezier(t * 6.0, 0.3, 0.0, 0.8, 0.15);

        return 0.4 + 0.6 * EvalBezier((t - splitX) * 1.2, 0.05, 0.7, 0.1, 1.0);
    }

    // Official MD3 Emphasized Accelerate: cubic-bezier(0.3, 0.0, 0.8, 0.15)
    public static double EvalAccel(double t)
    {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;
        return EvalBezier(t, 0.3, 0.0, 0.8, 0.15);
    }

    // Official MD3 Emphasized Decelerate: cubic-bezier(0.05, 0.7, 0.1, 1.0)
    public static double EvalDecel(double t)
    {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;
        return EvalBezier(t, 0.05, 0.7, 0.1, 1.0);
    }

    // Official MD3 Standard Decelerate: cubic-bezier(0.0, 0.0, 0.0, 1.0)
    // Analytic exact solution: X(u) = u^3 => u = cbrt(t), Y(u) = 3u^2 - 2u^3
    public static double EvalStdDecel(double t)
    {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;
        double u = Math.Cbrt(t);
        return u * u * (3.0 - 2.0 * u);
    }

    public static double EvalBezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;

        double ax = 1.0 - 3.0 * x2 + 3.0 * x1;
        double bx = 3.0 * x2 - 6.0 * x1;
        double cx = 3.0 * x1;

        double lo = 0.0, hi = 1.0, u = x;
        for (int i = 0; i < 8; i++)
        {
            double err = ((ax * u + bx) * u + cx) * u - x;
            if (Math.Abs(err) < 1e-7) break;

            if (err < 0.0) lo = u;
            else hi = u;

            double d = (3.0 * ax * u + 2.0 * bx) * u + cx;
            if (Math.Abs(d) > 1e-6)
            {
                double next = u - err / d;
                u = (next > lo && next < hi) ? next : 0.5 * (lo + hi);
            }
            else
            {
                u = 0.5 * (lo + hi);
            }
        }

        for (int i = 0; i < 8; i++)
        {
            double err = ((ax * u + bx) * u + cx) * u - x;
            if (Math.Abs(err) < 1e-7) break;
            if (err < 0.0) lo = u; else hi = u;
            u = 0.5 * (lo + hi);
        }

        double ay = 1.0 - 3.0 * y2 + 3.0 * y1;
        double by = 3.0 * y2 - 6.0 * y1;
        double cy = 3.0 * y1;
        return ((ay * u + by) * u + cy) * u;
    }
}

public sealed class Md3AccelEase : EasingFunctionBase
{
    public static readonly Md3AccelEase Shared = CreateFrozen();

    public Md3AccelEase()
    {
        EasingMode = EasingMode.EaseIn;
    }

    private static Md3AccelEase CreateFrozen()
    {
        var e = new Md3AccelEase();
        e.Freeze();
        return e;
    }

    protected override Freezable CreateInstanceCore() => new Md3AccelEase();

    protected override double EaseInCore(double t) => Md3EmphasizedEase.EvalAccel(t);
}

public sealed class Md3DecelEase : EasingFunctionBase
{
    public static readonly Md3DecelEase Shared = CreateFrozen();

    public Md3DecelEase()
    {
        EasingMode = EasingMode.EaseIn;
    }

    private static Md3DecelEase CreateFrozen()
    {
        var e = new Md3DecelEase();
        e.Freeze();
        return e;
    }

    protected override Freezable CreateInstanceCore() => new Md3DecelEase();

    protected override double EaseInCore(double t) => Md3EmphasizedEase.EvalDecel(t);
}

public sealed class Md3StdDecelEase : EasingFunctionBase
{
    public static readonly Md3StdDecelEase Shared = CreateFrozen();

    public Md3StdDecelEase()
    {
        EasingMode = EasingMode.EaseIn;
    }

    private static Md3StdDecelEase CreateFrozen()
    {
        var e = new Md3StdDecelEase();
        e.Freeze();
        return e;
    }

    protected override Freezable CreateInstanceCore() => new Md3StdDecelEase();

    protected override double EaseInCore(double t) => Md3EmphasizedEase.EvalStdDecel(t);
}

internal static class Subpx
{
    public static readonly BitmapCache LayerCache = CreateFrozenCache();

    private static BitmapCache CreateFrozenCache()
    {
        var bc = new BitmapCache
        {
            RenderAtScale = 1.0,
            SnapsToDevicePixels = false,
            EnableClearType = false
        };
        bc.Freeze();
        return bc;
    }

    public static void Begin(FrameworkElement el)
    {
        RenderOptions.SetBitmapScalingMode(el, BitmapScalingMode.Linear);
        el.CacheMode = LayerCache;
    }

    public static void End(FrameworkElement el)
    {
        if (!ReferenceEquals(el.CacheMode, LayerCache)) return;
        el.ClearValue(UIElement.CacheModeProperty);
        el.ClearValue(RenderOptions.BitmapScalingModeProperty);
    }
}
