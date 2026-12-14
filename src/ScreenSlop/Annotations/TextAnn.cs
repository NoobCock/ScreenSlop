using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ScreenSlop;

public sealed class TextAnn : AnnItem
{
    private static readonly Typeface Tf = new(
        new FontFamily("Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);
    public int X, Y;
    public string Text { get; set; }
    public int FontSz { get; set; }
    private int _lastW = 40, _lastH = 22;

    public override bool HasStroke => false;

    public TextAnn(int x, int y, string text, Color col, int fontSz)
    {
        X = x; Y = y;
        Text = text;
        Color = col;
        FontSz = fontSz;
    }

    public override AnnItem Clone() => new TextAnn(X, Y, Text, Color, FontSz) { _lastW = _lastW, _lastH = _lastH };
    public override void DragCreate(int x, int y) { }
    public override bool IsDegenerate() => string.IsNullOrWhiteSpace(Text);

    public override void Draw(DrawingContext dc, Shot shot, double ws)
    {
        if (string.IsNullOrWhiteSpace(Text)) return;
        var ft = new FormattedText(
            Text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            Tf,
            Math.Max(8.0, FontSz / ws),
            MakeBrush(Color),
            ws);

        _lastW = Math.Max(12, (int) Math.Ceiling(ft.Width * ws));
        _lastH = Math.Max(12, (int) Math.Ceiling(ft.Height * ws));
        dc.DrawText(ft, new Point(X / ws, Y / ws));
    }

    public override bool HitBody(int px, int py, int tol)
        => px >= X - 4 && px <= X + _lastW + 4 && py >= Y - 4 && py <= Y + _lastH + 4;

    public override void MoveBy(int dx, int dy) { X += dx; Y += dy; }

    public override void DrawHandles(DrawingContext dc, double ws, double u)
        => DrawDashRect(dc, new PxRect(X - 4, Y - 3, _lastW + 8, _lastH + 6).ToDip(ws), u);
}
