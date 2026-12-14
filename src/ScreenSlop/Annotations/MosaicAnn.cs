using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenSlop;

public enum MosKind
{
    Pixel = 0,
    Gaussian = 1,
    Smudge = 2
}

public sealed class MosaicAnn : AnnItem
{
    public static readonly Geometry GeoIconPixel = FrozenGeo("M 1.4,1.4 H 5.8 V 5.8 H 1.4 Z M 8.2,1.4 H 12.6 V 5.8 H 8.2 Z M 1.4,8.2 H 5.8 V 12.6 H 1.4 Z M 8.2,8.2 H 12.6 V 12.6 H 8.2 Z");
    public static readonly Geometry GeoIconGauss = FrozenGeo("M 7,1.4 A 5.6,5.6 0 1 1 6.99,1.4 Z M 7,4.4 A 2.6,2.6 0 1 1 6.99,4.4 Z");
    public static readonly Geometry GeoIconSmudge = FrozenGeo("M 7,1.5 C 7,1.5 2.7,6.5 2.7,9.5 A 4.3,4.3 0 0 0 11.3,9.5 C 11.3,6.5 7,1.5 7,1.5 Z");

    private static Geometry FrozenGeo(string s)
    {
        var g = Geometry.Parse(s);
        g.Freeze();
        return g;
    }

    private readonly record struct StampTap(int Dx, int Dy, int PIdx, float Mask);

    private MosKind _kind;
    private bool _isRect;
    private int _brushSz;
    private int _blockSz;

    public MosKind Kind
    {
        get => _kind;
        set { if (_kind == value) return; _kind = value; InvalidateSmudge(); }
    }

    public bool IsRect => _kind != MosKind.Smudge && _isRect;

    public int BrushSz
    {
        get => _brushSz;
        set { if (_brushSz == value) return; _brushSz = value; InvalidateSmudge(); }
    }

    public int BlockSz
    {
        get => _blockSz;
        set { if (_blockSz == value) return; _blockSz = value; InvalidateSmudge(); }
    }

    public int X1, Y1, X2, Y2;
    public List<(int X, int Y)> Pts { get; } = new();

    public override bool HasColor => false;
    public override bool HasStroke => false;

    // Incremental localized Photoshop finger-smudge state (allocates only the stroke's bounding patch, never 33MB 4K buffers)
    private Shot? _smudgeShot;
    private PxRect _patchRc;
    private byte[]? _patchBgra;
    private WriteableBitmap? _smudgeWb;
    private float[]? _pickB, _pickG, _pickR;
    private float[]? _tmpB, _tmpG, _tmpR;
    private StampTap[]? _taps;
    private int _tapRad;
    private int _simCount;

    public MosaicAnn(MosKind kind, bool isRect, int x, int y, int brushSz, int blockSz)
    {
        _kind = kind;
        _isRect = isRect;
        _brushSz = brushSz;
        _blockSz = blockSz;
        X1 = X2 = x;
        Y1 = Y2 = y;
        Pts.Add((x, y));
    }

    private void InvalidateSmudge()
    {
        _smudgeShot = null;
        _simCount = 0;
    }

    public override AnnItem Clone()
    {
        var c = new MosaicAnn(_kind, _isRect, X1, Y1, _brushSz, _blockSz) { X2 = X2, Y2 = Y2 };
        c.Pts.Clear();
        c.Pts.AddRange(Pts);
        return c;
    }

    public override void DragCreate(int x, int y)
    {
        if (IsRect) { X2 = x; Y2 = y; return; }
        var last = Pts[^1];
        if (Math.Abs(x - last.X) >= 2 || Math.Abs(y - last.Y) >= 2)
            Pts.Add((x, y));
    }

    public override bool IsDegenerate()
        => IsRect ? (Math.Abs(X2 - X1) < 3 && Math.Abs(Y2 - Y1) < 3) : (_kind == MosKind.Smudge ? Pts.Count < 2 : Pts.Count == 0);

    public override void Draw(DrawingContext dc, Shot shot, double ws)
    {
        if (_kind == MosKind.Smudge)
        {
            DrawSmudge(dc, shot, ws);
            return;
        }

        BitmapSource fxBmp = _kind == MosKind.Gaussian
            ? shot.GetGaussianBmp(_blockSz)
            : shot.GetMosaicBmp(_blockSz);
        Rect full = new(0, 0, shot.W / ws, shot.H / ws);

        if (IsRect)
        {
            var r = PxRect.FromPts(X1, Y1, X2, Y2).ToDip(ws);
            if (r.Width <= 0 || r.Height <= 0) return;
            dc.PushClip(new RectangleGeometry(r));
            dc.DrawImage(fxBmp, full);
            dc.Pop();
            return;
        }

        if (Pts.Count == 0) return;
        double rDip = Math.Max(2.0, _brushSz / ws);
        Geometry clipGeo;

        if (Pts.Count == 1)
        {
            clipGeo = new EllipseGeometry(new Point(Pts[0].X / ws, Pts[0].Y / ws), rDip / 2, rDip / 2);
            clipGeo.Freeze();
        }
        else
        {
            var sg = new StreamGeometry();
            using (var g = sg.Open())
            {
                g.BeginFigure(new Point(Pts[0].X / ws, Pts[0].Y / ws), false, false);
                for (int i = 1; i < Pts.Count; i++)
                    g.LineTo(new Point(Pts[i].X / ws, Pts[i].Y / ws), true, true);
            }
            sg.Freeze();
            var widenPen = new Pen(Brushes.Black, rDip)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            widenPen.Freeze();
            clipGeo = sg.GetWidenedPathGeometry(widenPen);
            clipGeo.Freeze();
        }

        dc.PushClip(clipGeo);
        dc.DrawImage(fxBmp, full);
        dc.Pop();
    }

    private unsafe void DrawSmudge(DrawingContext dc, Shot shot, double ws)
    {
        if (Pts.Count == 0) return;
        int r = Math.Clamp(_brushSz / 2, 2, 120);
        EnsureStampKernel(r);

        int minX = Pts[0].X, maxX = minX, minY = Pts[0].Y, maxY = minY;
        for (int i = 1; i < Pts.Count; i++)
        {
            var p = Pts[i];
            if (p.X < minX) minX = p.X; else if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y; else if (p.Y > maxY) maxY = p.Y;
        }

        var needed = PxRect.FromPts(minX - r - 2, minY - r - 2, maxX + r + 3, maxY + r + 3).Clamp(shot.W, shot.H);
        if (needed.Empty) return;

        bool needReset = !ReferenceEquals(_smudgeShot, shot) || _patchBgra == null || _smudgeWb == null ||
                         _simCount == 0 || _simCount > Pts.Count ||
                         needed.X < _patchRc.X || needed.Y < _patchRc.Y || needed.R > _patchRc.R || needed.B > _patchRc.B;

        if (needReset)
        {
            // Pad patch generously by 160px so active live painting rarely reallocates mid-drag.
            // Keep un-premultiplied RGB in _patchBgra for wet-paint simulation, but start A=0 so untouched slack never nukes prior annotations!
            const int slack = 160;
            _patchRc = PxRect.FromPts(needed.X - slack, needed.Y - slack, needed.R + slack, needed.B + slack).Clamp(shot.W, shot.H);
            int pw = _patchRc.W, ph = _patchRc.H;
            _patchBgra = new byte[pw * ph * 4];

            byte* pSrc = shot.PixelPtr;
            int srcStride = shot.PixelStride;
            if (pSrc != null)
            {
                fixed (byte* pDst = _patchBgra)
                {
                    for (int y = 0; y < ph; y++)
                    {
                        uint* sr = (uint*) (pSrc + (long) (_patchRc.Y + y) * srcStride + (_patchRc.X << 2));
                        uint* dr = (uint*) (pDst + ((long) y * pw << 2));
                        for (int x = 0; x < pw; x++)
                            dr[x] = sr[x] & 0x00FFFFFFu; // A=0 until finger actually smears here, nice try opaque bbox bug
                    }
                }
            }

            _smudgeWb = new WriteableBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32, null);
            _smudgeShot = shot;

            int d = r * 2 + 1;
            int n = d * d;
            if (_pickB == null || _pickB.Length < n)
            {
                _pickB = new float[n]; _pickG = new float[n]; _pickR = new float[n];
                _tmpB = new float[n]; _tmpG = new float[n]; _tmpR = new float[n];
            }

            // Load initial wet-paint pickup under finger at Pts[0]
            int x0 = Pts[0].X, y0 = Pts[0].Y;
            for (int dy = -r; dy <= r; dy++)
            {
                int sy = Math.Clamp(y0 + dy - _patchRc.Y, 0, ph - 1);
                for (int dx = -r; dx <= r; dx++)
                {
                    int sx = Math.Clamp(x0 + dx - _patchRc.X, 0, pw - 1);
                    int pi = (dy + r) * d + (dx + r);
                    int bi = (sy * pw + sx) << 2;
                    _pickB![pi] = _patchBgra[bi];
                    _pickG![pi] = _patchBgra[bi + 1];
                    _pickR![pi] = _patchBgra[bi + 2];
                }
            }
            _simCount = 1;
        }

        if (_simCount < Pts.Count)
        {
            int pw = _patchRc.W, ph = _patchRc.H;
            int d = r * 2 + 1;
            double stepDist = Math.Clamp(r * 0.065, 1.0, 1.5);
            float dt = (float) (stepDist / Math.Max(3.0, r));
            float tStr = Math.Clamp((_blockSz - 2) / 30.0f, 0.05f, 1.15f);
            float keepPerRad = Math.Clamp(0.28f + 0.62f * MathF.Sqrt(Math.Min(1.0f, tStr)), 0.28f, 0.93f);
            float pickKeep = MathF.Pow(keepPerRad, dt);
            float carry = 1.0f - MathF.Pow(0.012f, dt * (0.65f + 0.55f * Math.Min(1.0f, tStr)));
            float diffMix = 1.0f - MathF.Pow(0.18f, dt);

            int dirtyX0 = pw, dirtyY0 = ph, dirtyX1 = 0, dirtyY1 = 0;
            var taps = _taps!;

            fixed (byte* pPatch = _patchBgra!)
            fixed (float* pPB = _pickB!, pPG = _pickG!, pPR = _pickR!)
            fixed (float* pTB = _tmpB!, pTG = _tmpG!, pTR = _tmpR!)
            {
                for (int i = _simCount; i < Pts.Count; i++)
                {
                    var a = Pts[i - 1];
                    var b = Pts[i];
                    double dist = double.Hypot(b.X - a.X, b.Y - a.Y);
                    int steps = Math.Max(1, (int) Math.Ceiling(dist / stepDist));

                    for (int s = 1; s <= steps; s++)
                    {
                        double t = s / (double) steps;
                        int cx = (int) Math.Round(a.X + (b.X - a.X) * t) - _patchRc.X;
                        int cy = (int) Math.Round(a.Y + (b.Y - a.Y) * t) - _patchRc.Y;

                        // Step-invariant lateral diffusion melts sharp 1px stems so dragging borders never leaves comb stripes
                        DiffusePickup(pPB, pPG, pPR, pTB, pTG, pTR, d, taps, diffMix);

                        if (cx - r < dirtyX0) dirtyX0 = cx - r;
                        if (cy - r < dirtyY0) dirtyY0 = cy - r;
                        if (cx + r + 1 > dirtyX1) dirtyX1 = cx + r + 1;
                        if (cy + r + 1 > dirtyY1) dirtyY1 = cy + r + 1;

                        for (int k = 0; k < taps.Length; k++)
                        {
                            var tap = taps[k];
                            int px = cx + tap.Dx;
                            int py = cy + tap.Dy;
                            if ((uint) px >= (uint) pw || (uint) py >= (uint) ph) continue;

                            int bi = (py * pw + px) << 2;
                            float cb = pPatch[bi];
                            float cg = pPatch[bi + 1];
                            float cr = pPatch[bi + 2];

                            int pi = tap.PIdx;
                            float alpha = carry * tap.Mask;
                            float nb = cb + (pPB[pi] - cb) * alpha;
                            float ng = cg + (pPG[pi] - cg) * alpha;
                            float nr = cr + (pPR[pi] - cr) * alpha;

                            pPatch[bi] = (byte) Math.Clamp((int) (nb + 0.5f), 0, 255);
                            pPatch[bi + 1] = (byte) Math.Clamp((int) (ng + 0.5f), 0, 255);
                            pPatch[bi + 2] = (byte) Math.Clamp((int) (nr + 0.5f), 0, 255);

                            float cov = Math.Min(1.0f, tap.Mask * 1.85f);
                            float ca = pPatch[bi + 3];
                            pPatch[bi + 3] = (byte) Math.Clamp((int) (ca + (255.0f - ca) * cov + 0.5f), 0, 255);

                            pPB[pi] = cb + (pPB[pi] - cb) * pickKeep;
                            pPG[pi] = cg + (pPG[pi] - cg) * pickKeep;
                            pPR[pi] = cr + (pPR[pi] - cr) * pickKeep;
                        }
                    }
                }

                _simCount = Pts.Count;
                FlushPatchToBitmap(pPatch, pw, ph, dirtyX0, dirtyY0, dirtyX1, dirtyY1);
            }
        }

        dc.DrawImage(_smudgeWb, _patchRc.ToDip(ws));
    }

    private static unsafe void DiffusePickup(float* pb, float* pg, float* pr, float* tb, float* tg, float* tr, int d, StampTap[] taps, float mix)
    {
        for (int k = 0; k < taps.Length; k++)
        {
            int idx = taps[k].PIdx;
            tb[idx] = pb[idx];
            tg[idx] = pg[idx];
            tr[idx] = pr[idx];
        }

        float keep = 1.0f - mix;
        for (int k = 0; k < taps.Length; k++)
        {
            var tap = taps[k];
            int r = d >> 1;
            int gx = tap.Dx + r, gy = tap.Dy + r;
            if (gx <= 0 || gx >= d - 1 || gy <= 0 || gy >= d - 1) continue;

            int idx = tap.PIdx;
            float avgB = 0.25f * (tb[idx - 1] + tb[idx + 1] + tb[idx - d] + tb[idx + d]);
            float avgG = 0.25f * (tg[idx - 1] + tg[idx + 1] + tg[idx - d] + tg[idx + d]);
            float avgR = 0.25f * (tr[idx - 1] + tr[idx + 1] + tr[idx - d] + tr[idx + d]);

            pb[idx] = tb[idx] * keep + avgB * mix;
            pg[idx] = tg[idx] * keep + avgG * mix;
            pr[idx] = tr[idx] * keep + avgR * mix;
        }
    }

    private unsafe void FlushPatchToBitmap(byte* pPatch, int pw, int ph, int x0, int y0, int x1, int y1)
    {
        if (_smudgeWb == null) return;
        x0 = Math.Clamp(x0, 0, pw);
        y0 = Math.Clamp(y0, 0, ph);
        x1 = Math.Clamp(x1, x0, pw);
        y1 = Math.Clamp(y1, y0, ph);
        int cw = x1 - x0, ch = y1 - y0;
        if (cw <= 0 || ch <= 0) return;

        _smudgeWb.Lock();
        try
        {
            byte* wbBase = (byte*) _smudgeWb.BackBuffer;
            int wbStride = _smudgeWb.BackBufferStride;
            for (int y = y0; y < y1; y++)
            {
                byte* s = pPatch + (((long) y * pw + x0) << 2);
                uint* d = (uint*) (wbBase + (long) y * wbStride) + x0;
                for (int x = 0; x < cw; x++, s += 4, d++)
                {
                    uint a = s[3];
                    if (a == 0) { *d = 0; continue; }
                    if (a == 255) { *d = *(uint*) s; continue; }
                    uint pb = ((uint) s[0] * a + 128) * 257 >> 16;
                    uint pg = ((uint) s[1] * a + 128) * 257 >> 16;
                    uint pr = ((uint) s[2] * a + 128) * 257 >> 16;
                    *d = (a << 24) | (pr << 16) | (pg << 8) | pb;
                }
            }
            _smudgeWb.AddDirtyRect(new Int32Rect(x0, y0, cw, ch));
        }
        finally
        {
            _smudgeWb.Unlock();
        }
    }

    private void EnsureStampKernel(int r)
    {
        if (_taps != null && _tapRad == r) return;
        _tapRad = r;
        int d = r * 2 + 1;
        double rSq = r * r;
        var list = new List<StampTap>(d * d);

        for (int dy = -r; dy <= r; dy++)
        {
            for (int dx = -r; dx <= r; dx++)
            {
                int d2 = dx * dx + dy * dy;
                if (d2 > r * r) continue;
                double u = 1.0 - (d2 / Math.Max(1.0, rSq));
                float mask = (float) (u * Math.Sqrt(u)); // smooth C1 bell falloff -> zero stamp rings
                list.Add(new StampTap(dx, dy, (dy + r) * d + (dx + r), mask));
            }
        }
        _taps = list.ToArray();
    }

    public override bool HitBody(int px, int py, int tol)
    {
        if (IsRect)
            return PxRect.FromPts(X1, Y1, X2, Y2).Contains(px, py);

        double thr = Math.Max(tol, _brushSz / 2.0 + 3);
        if (Pts.Count == 1) return double.Hypot(px - Pts[0].X, py - Pts[0].Y) <= thr;
        for (int i = 1; i < Pts.Count; i++)
            if (SegDist(px, py, Pts[i - 1].X, Pts[i - 1].Y, Pts[i].X, Pts[i].Y) <= thr)
                return true;
        return false;
    }

    public override int HitHandle(int px, int py, int tol)
    {
        if (!IsRect) return -1;
        var b = PxRect.FromPts(X1, Y1, X2, Y2);
        var c = new (int X, int Y)[] { (b.X, b.Y), (b.R, b.Y), (b.R, b.B), (b.X, b.B) };
        for (int i = 0; i < 4; i++)
            if (Math.Abs(px - c[i].X) <= tol && Math.Abs(py - c[i].Y) <= tol)
                return i;
        return -1;
    }

    public override void MoveHandle(int idx, int px, int py)
    {
        if (!IsRect) return;
        var b = PxRect.FromPts(X1, Y1, X2, Y2);
        switch (idx)
        {
            case 0: X1 = b.R; Y1 = b.B; X2 = px; Y2 = py; break;
            case 1: X1 = b.X; Y1 = b.B; X2 = px; Y2 = py; break;
            case 2: X1 = b.X; Y1 = b.Y; X2 = px; Y2 = py; break;
            case 3: X1 = b.R; Y1 = b.Y; X2 = px; Y2 = py; break;
        }
    }

    public override void MoveBy(int dx, int dy)
    {
        if (IsRect) { X1 += dx; Y1 += dy; X2 += dx; Y2 += dy; return; }
        for (int i = 0; i < Pts.Count; i++)
            Pts[i] = (Pts[i].X + dx, Pts[i].Y + dy);
        InvalidateSmudge();
    }

    public override void DrawHandles(DrawingContext dc, double ws, double u)
    {
        if (IsRect)
        {
            var b = PxRect.FromPts(X1, Y1, X2, Y2);
            DrawDashRect(dc, b.ToDip(ws), u);
            DrawDot(dc, b.X, b.Y, ws, u);
            DrawDot(dc, b.R, b.Y, ws, u);
            DrawDot(dc, b.R, b.B, ws, u);
            DrawDot(dc, b.X, b.B, ws, u);
        }
        else if (Pts.Count > 0)
        {
            int minX = Pts.Min(p => p.X), maxX = Pts.Max(p => p.X);
            int minY = Pts.Min(p => p.Y), maxY = Pts.Max(p => p.Y);
            int pad = _brushSz / 2 + 4;
            DrawDashRect(dc, new PxRect(minX - pad, minY - pad, maxX - minX + pad * 2, maxY - minY + pad * 2).ToDip(ws), u);
        }
    }
}
