using System;
using System.Windows;
using System.Windows.Media;

namespace ScreenSlop;

public sealed class LineAnn : AnnItem
{
    public bool IsArrow { get; }
    public int X1, Y1, X2, Y2;

    public LineAnn(bool isArrow, int x, int y, Color col, int sw)
    {
        IsArrow = isArrow;
        X1 = X2 = x; Y1 = Y2 = y;
        Color = col; StrokeW = sw;
    }

    public override AnnItem Clone() => new LineAnn(IsArrow, X1, Y1, Color, StrokeW) { X2 = X2, Y2 = Y2 };
    public override void DragCreate(int x, int y) { X2 = x; Y2 = y; }
    public override bool IsDegenerate() => double.Hypot(X2 - X1, Y2 - Y1) < 4;

    public override void Draw(DrawingContext dc, Shot shot, double ws)
    {
        Point p1 = new(X1 / ws, Y1 / ws), p2 = new(X2 / ws, Y2 / ws);
        var br = MakeBrush(Color);
        double sw = Math.Max(1.0, StrokeW / ws);

        if (!IsArrow)
        {
            var pen = new Pen(br, sw) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            dc.DrawLine(pen, p1, p2);
            return;
        }

        double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
        double len = double.Hypot(dx, dy);
        if (len < 1.0) return;

        double ux = dx / len, uy = dy / len;
        double nx = -uy, ny = ux;

        double hl = Math.Min(len * 0.75, Math.Max(13 / ws, sw * 4.0));
        double hw = hl * 0.46;
        double tailW = Math.Max(0.9 / ws, sw * 0.25);
        double neckW = Math.Max(1.6 / ws, sw * 0.56);

        Point neck = new(p2.X - ux * (hl * 0.80), p2.Y - uy * (hl * 0.80));
        Point wing = new(p2.X - ux * hl, p2.Y - uy * hl);

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(p1.X + nx * tailW, p1.Y + ny * tailW), true, true);
            g.LineTo(new Point(neck.X + nx * neckW, neck.Y + ny * neckW), true, false);
            g.LineTo(new Point(wing.X + nx * hw, wing.Y + ny * hw), true, false);
            g.LineTo(p2, true, false);
            g.LineTo(new Point(wing.X - nx * hw, wing.Y - ny * hw), true, false);
            g.LineTo(new Point(neck.X - nx * neckW, neck.Y - ny * neckW), true, false);
            g.LineTo(new Point(p1.X - nx * tailW, p1.Y - ny * tailW), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(br, null, geo);
    }

    public override bool HitBody(int px, int py, int tol)
        => SegDist(px, py, X1, Y1, X2, Y2) <= Math.Max(tol, StrokeW + 5);

    public override int HitHandle(int px, int py, int tol)
    {
        if (Math.Abs(px - X1) <= tol && Math.Abs(py - Y1) <= tol) return 0;
        if (Math.Abs(px - X2) <= tol && Math.Abs(py - Y2) <= tol) return 1;
        return -1;
    }

    public override void MoveHandle(int idx, int px, int py)
    {
        if (idx == 0) { X1 = px; Y1 = py; }
        else if (idx == 1) { X2 = px; Y2 = py; }
    }

    public override void MoveBy(int dx, int dy) { X1 += dx; Y1 += dy; X2 += dx; Y2 += dy; }

    public override void DrawHandles(DrawingContext dc, double ws, double u)
    {
        DrawDot(dc, X1, Y1, ws, u);
        DrawDot(dc, X2, Y2, ws, u);
    }
}
