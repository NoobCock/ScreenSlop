using System;
using System.Windows;
using System.Windows.Media;

namespace ScreenSlop;

public sealed class BoxAnn : AnnItem
{
    public bool IsEllipse { get; }
    public int X1, Y1, X2, Y2;

    public BoxAnn(bool isEllipse, int x, int y, Color col, int sw)
    {
        IsEllipse = isEllipse;
        X1 = X2 = x; Y1 = Y2 = y;
        Color = col; StrokeW = sw;
    }

    public PxRect Box => PxRect.FromPts(X1, Y1, X2, Y2);

    public override AnnItem Clone() => new BoxAnn(IsEllipse, X1, Y1, Color, StrokeW) { X2 = X2, Y2 = Y2 };
    public override void DragCreate(int x, int y) { X2 = x; Y2 = y; }
    public override bool IsDegenerate() => Math.Abs(X2 - X1) < 3 && Math.Abs(Y2 - Y1) < 3;

    public override void Draw(DrawingContext dc, Shot shot, double ws)
    {
        var r = Box.ToDip(ws);
        if (r.Width <= 0 || r.Height <= 0) return;
        var pen = new Pen(MakeBrush(Color), Math.Max(1.0, StrokeW / ws));
        pen.Freeze();
        if (IsEllipse)
            dc.DrawEllipse(null, pen, new Point(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
        else
            dc.DrawRectangle(null, pen, r);
    }

    public override bool HitBody(int px, int py, int tol)
    {
        var b = Box;
        int t = Math.Max(tol, StrokeW / 2 + 5);
        if (!IsEllipse)
        {
            if (px < b.X - t || px > b.R + t || py < b.Y - t || py > b.B + t) return false;
            return Math.Abs(px - b.X) <= t || Math.Abs(px - b.R) <= t ||
                   Math.Abs(py - b.Y) <= t || Math.Abs(py - b.B) <= t;
        }

        double a = b.W / 2.0, hb = b.H / 2.0;
        if (a < 2 || hb < 2) return false;
        double cx = b.X + a, cy = b.Y + hb;
        double norm = Math.Sqrt((px - cx) * (px - cx) / (a * a) + (py - cy) * (py - cy) / (hb * hb));
        return Math.Abs(norm - 1.0) * Math.Min(a, hb) <= t;
    }

    private (int X, int Y)[] Corners()
    {
        var b = Box;
        return new[] { (b.X, b.Y), (b.R, b.Y), (b.R, b.B), (b.X, b.B) };
    }

    public override int HitHandle(int px, int py, int tol)
    {
        var c = Corners();
        for (int i = 0; i < 4; i++)
            if (Math.Abs(px - c[i].X) <= tol && Math.Abs(py - c[i].Y) <= tol)
                return i;
        return -1;
    }

    public override void MoveHandle(int idx, int px, int py)
    {
        var b = Box;
        switch (idx)
        {
            case 0: X1 = b.R; Y1 = b.B; X2 = px; Y2 = py; break;
            case 1: X1 = b.X; Y1 = b.B; X2 = px; Y2 = py; break;
            case 2: X1 = b.X; Y1 = b.Y; X2 = px; Y2 = py; break;
            case 3: X1 = b.R; Y1 = b.Y; X2 = px; Y2 = py; break;
        }
    }

    public override void MoveBy(int dx, int dy) { X1 += dx; Y1 += dy; X2 += dx; Y2 += dy; }

    public override void DrawHandles(DrawingContext dc, double ws, double u)
    {
        if (IsEllipse) DrawDashRect(dc, Box.ToDip(ws), u);
        foreach (var (cx, cy) in Corners())
            DrawDot(dc, cx, cy, ws, u);
    }
}
