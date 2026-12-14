using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ScreenSlop;

public sealed class BackdropCanvas : FrameworkElement
{
    public OverlayWin? Owner { get; set; }

    public BackdropCanvas()
    {
        SnapsToDevicePixels = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
    }

    protected override void OnRender(DrawingContext dc) => Owner?.DrawSurface(dc);
}

public partial class OverlayWin
{
    private static readonly SolidColorBrush DimBrush = Frozen(Color.FromArgb(124, 0, 0, 0));
    private static readonly SolidColorBrush AccentBrush = Frozen(Color.FromRgb(0, 120, 212));
    private static readonly SolidColorBrush BadgeBg = Frozen(Color.FromArgb(224, 22, 24, 29));
    private static readonly SolidColorBrush MagBg = Frozen(Color.FromArgb(238, 20, 22, 27));
    private static readonly SolidColorBrush MagBd = Frozen(Color.FromRgb(60, 68, 82));
    private static readonly SolidColorBrush MagSubFg = Frozen(Color.FromRgb(156, 166, 180));
    private static readonly Typeface HudFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    private int HandleTolPx()
    {
        if (_shot == null) return 7;
        var mon = _shot.MonAt(_curX, _curY);
        return Math.Max(6, (int) Math.Round(7 * mon.Scale));
    }

    private bool NearCropEdge(int px, int py)
    {
        int t = HandleTolPx();
        bool nearH = Math.Abs(px - _sel.X) <= t || Math.Abs(px - _sel.R) <= t;
        bool nearV = Math.Abs(py - _sel.Y) <= t || Math.Abs(py - _sel.B) <= t;
        return (nearH && py >= _sel.Y - t && py <= _sel.B + t) || (nearV && px >= _sel.X - t && px <= _sel.R + t);
    }

    private int HitCropHandle(int px, int py)
    {
        int t = HandleTolPx();
        var pts = CropHandlePts(_sel);
        for (int i = 0; i < 8; i++)
            if (Math.Abs(px - pts[i].X) <= t && Math.Abs(py - pts[i].Y) <= t)
                return i;
        return -1;
    }

    private static (int X, int Y)[] CropHandlePts(PxRect r)
    {
        int mx = r.X + r.W / 2, my = r.Y + r.H / 2;
        return new[]
        {
            (r.X, r.Y), (mx, r.Y), (r.R, r.Y), (r.R, my),
            (r.R, r.B), (mx, r.B), (r.X, r.B), (r.X, my)
        };
    }

    private static PxRect ApplyCropResize(PxRect o, int dir, int px, int py)
    {
        int l = o.X, t = o.Y, r = o.R, b = o.B;
        switch (dir)
        {
            case 0: l = px; t = py; break;
            case 1: t = py; break;
            case 2: r = px; t = py; break;
            case 3: r = px; break;
            case 4: r = px; b = py; break;
            case 5: b = py; break;
            case 6: l = px; b = py; break;
            case 7: l = px; break;
        }
        return PxRect.FromPts(l, t, r, b);
    }

    private void UpdateHoverCursor(int px, int py)
    {
        if (_active != null && _active.HitHandle(px, py, HandleTolPx()) >= 0)
        {
            Cursor = Cursors.Hand;
            return;
        }

        int ch = HitCropHandle(px, py);
        if (ch >= 0 && (_tool == ToolKind.None || !_sel.Contains(px, py) || NearCropEdge(px, py)))
        {
            Cursor = ch switch
            {
                0 or 4 => Cursors.SizeNWSE,
                2 or 6 => Cursors.SizeNESW,
                1 or 5 => Cursors.SizeNS,
                _ => Cursors.SizeWE
            };
            return;
        }

        if (_sel.Contains(px, py))
        {
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].HitBody(px, py, HandleTolPx()))
                {
                    Cursor = Cursors.SizeAll;
                    return;
                }
            }
            Cursor = _tool == ToolKind.None ? Cursors.SizeAll :
                     _tool == ToolKind.Text ? Cursors.IBeam : Cursors.Cross;
        }
        else
        {
            Cursor = Cursors.Cross;
        }
    }

    internal void DrawSurface(DrawingContext dc)
    {
        if (_shot == null) return;

        double ws = WinScale();
        Rect full = new(0, 0, _shot.W / ws, _shot.H / ws);

        // 1:1 frozen desktop
        dc.DrawImage(_shot.Bmp, full);

        bool manualBox = _hasSel || (_dragMode == 1 && !_sel.Empty);
        PxRect box = manualBox ? _sel : _hover;

        if (!box.Empty)
        {
            Rect b = manualBox || !_snapReady
                ? box.ToDip(ws)
                : new Rect(_snapX / ws, _snapY / ws, Math.Max(0, _snapW / ws), Math.Max(0, _snapH / ws));

            if (b.Top > 0) dc.DrawRectangle(DimBrush, null, new Rect(0, 0, full.Width, b.Top));
            if (b.Bottom < full.Height) dc.DrawRectangle(DimBrush, null, new Rect(0, b.Bottom, full.Width, full.Height - b.Bottom));
            if (b.Left > 0) dc.DrawRectangle(DimBrush, null, new Rect(0, b.Top, b.Left, b.Height));
            if (b.Right < full.Width) dc.DrawRectangle(DimBrush, null, new Rect(b.Right, b.Top, full.Width - b.Right, b.Height));

            if (_items.Count > 0)
            {
                dc.PushClip(new RectangleGeometry(b));
                foreach (var it in _items)
                    it.Draw(dc, _shot, ws);
                dc.Pop();
            }

            var boxMon = _shot.MonAt(box.X, box.Y);
            double u = boxMon.Scale / ws;
            var bdPen = new Pen(AccentBrush, (_hasSel ? 1.5 : 2.0) * u);
            bdPen.Freeze();
            dc.DrawRectangle(null, bdPen, b);

            if (_hasSel && !_pickingScrollPt)
            {
                double hs = 3.8 * u;
                var hPen = new Pen(AccentBrush, 1.3 * u);
                hPen.Freeze();
                foreach (var (hx, hy) in CropHandlePts(box))
                {
                    var hr = new Rect(hx / ws - hs, hy / ws - hs, hs * 2, hs * 2);
                    dc.DrawRectangle(Brushes.White, hPen, hr);
                }

                _active?.DrawHandles(dc, ws, u);
            }

            DrawSizeBadge(dc, box, b, ws);

            if (_pickingScrollPt)
                DrawScrollPickHud(dc, b, ws);
        }
        else
        {
            dc.DrawRectangle(DimBrush, null, full);
        }

        if ((!_hasSel || _dragMode is 1 or 3) && !_pickingScrollPt)
            DrawMagnifier(dc, _curX, _curY, ws);
    }

    private void DrawScrollPickHud(DrawingContext dc, Rect bDip, double ws)
    {
        if (_shot == null) return;
        var mon = _shot.MonAt(_curX, _curY);
        double u = mon.Scale / ws;
        Rect mDip = mon.Bounds.ToDip(ws);

        string tip = L.S("点击要滚动的位置开始自动向下拼接（右键 / Esc 取消）", "Click where to scroll to start stitching (Right-click / Esc to cancel)");
        var ft = new FormattedText(tip, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, HudFont, 12.5 * u, Brushes.White, ws);

        double padX = 12 * u, padY = 6 * u;
        double bw = ft.Width + padX * 2, bh = ft.Height + padY * 2;
        double bx = Math.Clamp(bDip.Left + (bDip.Width - bw) * 0.5, mDip.Left + 8 * u, Math.Max(mDip.Left + 8 * u, mDip.Right - bw - 8 * u));
        double by = Math.Clamp(bDip.Top + 12 * u, mDip.Top + 12 * u, Math.Max(mDip.Top + 12 * u, mDip.Bottom - bh - 12 * u));

        var borderPen = new Pen(AccentBrush, 1.2 * u);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(BadgeBg, borderPen, new Rect(bx, by, bw, bh), 6 * u, 6 * u);
        dc.DrawText(ft, new Point(bx + padX, by + padY));

        double cx = _curX / ws;
        double cy = _curY / ws;
        var retPen = new Pen(AccentBrush, 1.8 * u);
        retPen.Freeze();
        dc.DrawEllipse(null, retPen, new Point(cx, cy), 10 * u, 10 * u);
        dc.DrawEllipse(AccentBrush, null, new Point(cx, cy), 2.5 * u, 2.5 * u);
    }

    private void DrawSizeBadge(DrawingContext dc, PxRect box, Rect bDip, double ws)
    {
        if (_shot == null) return;
        var mon = _shot.MonAt(box.X, box.Y);
        double u = mon.Scale / ws;
        Rect mDip = mon.Bounds.ToDip(ws);

        var ft = new FormattedText(
            $"{box.W} × {box.H}",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            HudFont,
            12 * u,
            Brushes.White,
            ws);

        double padX = 7.5 * u, padY = 4 * u;
        double bw = ft.Width + padX * 2, bh = ft.Height + padY * 2;
        double x = Math.Clamp(bDip.Left, mDip.Left + 4 * u, Math.Max(mDip.Left + 4 * u, mDip.Right - bw - 4 * u));
        double y = bDip.Top - bh - 6 * u;
        if (y < mDip.Top + 4 * u) y = bDip.Top + 6 * u;

        dc.DrawRoundedRectangle(BadgeBg, null, new Rect(x, y, bw, bh), 4 * u, 4 * u);
        dc.DrawText(ft, new Point(x + padX, y + padY));
    }

    private void DrawMagnifier(DrawingContext dc, int px, int py, double ws)
    {
        if (_shot == null) return;
        var mon = _shot.MonAt(px, py);
        double u = mon.Scale / ws;
        Rect mDip = mon.Bounds.ToDip(ws);

        const int cells = 11;
        const int half = cells / 2;
        double cellSz = 10 * u;
        double gridSz = cells * cellSz;
        double infoH = 44 * u;
        double totalW = gridSz;
        double totalH = gridSz + infoH;

        double cx = px / ws, cy = py / ws;
        double x = cx + 18 * u;
        double y = cy + 22 * u;
        if (x + totalW > mDip.Right - 6 * u) x = cx - totalW - 18 * u;
        if (y + totalH > mDip.Bottom - 6 * u) y = cy - totalH - 18 * u;
        x = Math.Clamp(x, mDip.Left + 4 * u, Math.Max(mDip.Left + 4 * u, mDip.Right - totalW - 4 * u));
        y = Math.Clamp(y, mDip.Top + 4 * u, Math.Max(mDip.Top + 4 * u, mDip.Bottom - totalH - 4 * u));

        Rect outer = new(x, y, totalW, totalH);
        dc.DrawRectangle(MagBg, null, outer);

        for (int gy = 0; gy < cells; gy++)
        {
            for (int gx = 0; gx < cells; gx++)
            {
                int sx = px + gx - half;
                int sy = py + gy - half;
                Color c = (sx >= 0 && sx < _shot.W && sy >= 0 && sy < _shot.H)
                    ? _shot.PixelAt(sx, sy)
                    : Color.FromRgb(18, 18, 18);
                dc.DrawRectangle(Frozen(c), null, new Rect(x + gx * cellSz, y + gy * cellSz, cellSz + 0.3, cellSz + 0.3));
            }
        }

        var gridPen = new Pen(Frozen(Color.FromArgb(36, 255, 255, 255)), 0.8 * u);
        gridPen.Freeze();
        for (int i = 1; i < cells; i++)
        {
            dc.DrawLine(gridPen, new Point(x + i * cellSz, y), new Point(x + i * cellSz, y + gridSz));
            dc.DrawLine(gridPen, new Point(x, y + i * cellSz), new Point(x + gridSz, y + i * cellSz));
        }

        double chPos = half * cellSz;
        var crossPen = new Pen(AccentBrush, 1.5 * u);
        crossPen.Freeze();
        dc.DrawRectangle(null, crossPen, new Rect(x + chPos, y + chPos, cellSz, cellSz));

        Color mid = _shot.PixelAt(px, py);
        string hex = $"#{mid.R:X2}{mid.G:X2}{mid.B:X2} [C]";
        string coord = $"({_shot.Vx + px}, {_shot.Vy + py})";

        double iy = y + gridSz + 5 * u;
        Rect sw = new(x + 6 * u, iy + 2 * u, 11 * u, 11 * u);
        var swPen = new Pen(Brushes.White, 0.8 * u);
        swPen.Freeze();
        dc.DrawRectangle(Frozen(mid), swPen, sw);

        var ftHex = new FormattedText(hex, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, HudFont, 11 * u, Brushes.White, ws);
        dc.DrawText(ftHex, new Point(x + 22 * u, iy));

        var ftPos = new FormattedText(coord, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, HudFont, 10.5 * u, MagSubFg, ws);
        dc.DrawText(ftPos, new Point(x + 6 * u, iy + 18 * u));

        var bdPen = new Pen(MagBd, 1.0 * u);
        bdPen.Freeze();
        dc.DrawRectangle(null, bdPen, outer);
    }
}
