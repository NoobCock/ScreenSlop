using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace ScreenSlop;

public sealed class StrokeAnn : AnnItem
{
    public bool IsMarker { get; }
    public List<(int X, int Y)> Pts { get; } = new();

    public StrokeAnn(bool isMarker, int x, int y, Color col, int sw)
    {
        IsMarker = isMarker;
        Color = col;
        StrokeW = sw;
        Pts.Add((x, y));
    }

    public override AnnItem Clone()
    {
        var c = new StrokeAnn(IsMarker, Pts[0].X, Pts[0].Y, Color, StrokeW);
        c.Pts.Clear();
        c.Pts.AddRange(Pts);
        return c;
    }

    public override void DragCreate(int x, int y)
    {
        var last = Pts[^1];
        if (Math.Abs(x - last.X) >= 2 || Math.Abs(y - last.Y) >= 2)
            Pts.Add((x, y));
    }

    public override bool IsDegenerate() => Pts.Count < 2;

    private double EffWidthPx => IsMarker ? StrokeW * 3.8 : StrokeW;

    public override void Draw(DrawingContext dc, Shot shot, double ws)
    {
        if (Pts.Count == 0) return;
        Color c = IsMarker ? Color.FromArgb(112, Color.R, Color.G, Color.B) : Color;
        var br = MakeBrush(c);
        double w = Math.Max(1.0, EffWidthPx / ws);

        if (Pts.Count == 1)
        {
            dc.DrawEllipse(br, null, new Point(Pts[0].X / ws, Pts[0].Y / ws), w / 2, w / 2);
            return;
        }

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(Pts[0].X / ws, Pts[0].Y / ws), false, false);
            for (int i = 1; i < Pts.Count; i++)
                g.LineTo(new Point(Pts[i].X / ws, Pts[i].Y / ws), true, true);
        }
        geo.Freeze();

        var cap = IsMarker ? PenLineCap.Square : PenLineCap.Round;
        var pen = new Pen(br, w) { StartLineCap = cap, EndLineCap = cap, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    public override bool HitBody(int px, int py, int tol)
    {
        double thr = Math.Max(tol, EffWidthPx / 2 + 4);
        for (int i = 1; i < Pts.Count; i++)
            if (SegDist(px, py, Pts[i - 1].X, Pts[i - 1].Y, Pts[i].X, Pts[i].Y) <= thr)
                return true;
        return false;
    }

    public override void MoveBy(int dx, int dy)
    {
        for (int i = 0; i < Pts.Count; i++)
            Pts[i] = (Pts[i].X + dx, Pts[i].Y + dy);
    }

    public override void DrawHandles(DrawingContext dc, double ws, double u)
    {
        int minX = Pts.Min(p => p.X), maxX = Pts.Max(p => p.X);
        int minY = Pts.Min(p => p.Y), maxY = Pts.Max(p => p.Y);
        int pad = (int) Math.Ceiling(EffWidthPx / 2) + 4;
        DrawDashRect(dc, new PxRect(minX - pad, minY - pad, maxX - minX + pad * 2, maxY - minY + pad * 2).ToDip(ws), u);
    }
}
