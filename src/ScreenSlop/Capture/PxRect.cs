using System;
using System.Windows;

namespace ScreenSlop;

public readonly record struct PxRect(int X, int Y, int W, int H)
{
    public int R => X + W;
    public int B => Y + H;
    public bool Empty => W <= 0 || H <= 0;
    public bool Contains(int px, int py) => px >= X && px < R && py >= Y && py < B;

    public static PxRect FromPts(int x1, int y1, int x2, int y2)
    {
        int l = Math.Min(x1, x2), t = Math.Min(y1, y2);
        return new PxRect(l, t, Math.Abs(x2 - x1), Math.Abs(y2 - y1));
    }

    public PxRect Clamp(int mw, int mh)
    {
        int l = Math.Clamp(X, 0, mw), t = Math.Clamp(Y, 0, mh);
        int r = Math.Clamp(R, l, mw), b = Math.Clamp(B, t, mh);
        return new PxRect(l, t, r - l, b - t);
    }

    public PxRect Intersect(PxRect o)
    {
        int l = Math.Max(X, o.X), t = Math.Max(Y, o.Y);
        int r = Math.Min(R, o.R), b = Math.Min(B, o.B);
        return r > l && b > t ? new PxRect(l, t, r - l, b - t) : default;
    }

    public Rect ToDip(double s) => new(X / s, Y / s, W / s, H / s);
}

public sealed record MonInfo(IntPtr Handle, PxRect Bounds, double Scale);
