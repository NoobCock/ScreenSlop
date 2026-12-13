using System;
using System.Windows;
using System.Windows.Media;

namespace ScreenSlop;

public abstract class AnnItem
{
    public Color Color { get; set; }
    public int StrokeW { get; set; } = 3;
    public virtual bool HasColor => true;
    public virtual bool HasStroke => true;

    public abstract AnnItem Clone();
    public abstract void DragCreate(int x, int y);
    public abstract bool IsDegenerate();
    public abstract void Draw(DrawingContext dc, Shot shot, double ws);
    public abstract bool HitBody(int px, int py, int tol);
    public virtual int HitHandle(int px, int py, int tol) => -1;
    public virtual void MoveHandle(int idx, int px, int py) { }
    public abstract void MoveBy(int dx, int dy);
    public virtual void DrawHandles(DrawingContext dc, double ws, double u) { }

    protected static readonly SolidColorBrush HandleFill = MakeBrush(Colors.White);
    protected static readonly SolidColorBrush HandleBorder = MakeBrush(Color.FromRgb(0, 120, 212));

    protected static SolidColorBrush MakeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    protected static void DrawDot(DrawingContext dc, int px, int py, double ws, double u)
    {
        double r = 4.0 * u;
        var pen = new Pen(HandleBorder, 1.4 * u);
        pen.Freeze();
        dc.DrawEllipse(HandleFill, pen, new Point(px / ws, py / ws), r, r);
    }

    protected static void DrawDashRect(DrawingContext dc, Rect dipRect, double u)
    {
        var pen = new Pen(HandleBorder, 1.1 * u) { DashStyle = DashStyles.Dash };
        pen.Freeze();
        dc.DrawRectangle(null, pen, dipRect);
    }

    protected static double SegDist(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1, dy = y2 - y1;
        double l2 = dx * dx + dy * dy;
        if (l2 < 1e-6) return double.Hypot(px - x1, py - y1);
        double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / l2, 0.0, 1.0);
        return double.Hypot(px - (x1 + t * dx), py - (y1 + t * dy));
    }
}
