using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenSlop;

public readonly record struct SnapWin(IntPtr Hwnd, PxRect Bounds);

public sealed unsafe class Shot
{
    // Single shared FileMapping backing BOTH GDI CreateDIBSection and WPF InteropBitmap:
    // 1 physical copy (15.6MB @ 2560x1600) instead of 3 separate copies (DIB + byte[] + WriteableBitmap = 47MB)!
    private sealed class FrameBuf : IDisposable
    {
        public readonly int W;
        public readonly int H;
        public readonly int Stride;
        public IntPtr Section;
        public IntPtr Mdc;
        public IntPtr Dib;
        public IntPtr OldObj;
        public IntPtr Bits;
        public InteropBitmap? Bmp;

        public FrameBuf(int w, int h)
        {
            W = w;
            H = h;
            Stride = w * 4;
            uint byteLen = (uint) ((long) h * Stride);

            Section = Win32.CreateFileMapping(new IntPtr(-1), IntPtr.Zero, Win32.PAGE_READWRITE, 0, byteLen, null);
            if (Section == IntPtr.Zero)
                throw new OutOfMemoryException($"CreateFileMapping({byteLen}) failed");

            IntPtr sdc = Win32.GetDC(IntPtr.Zero);
            Mdc = Win32.CreateCompatibleDC(sdc);
            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint) sizeof(Win32.BITMAPINFOHEADER),
                    biWidth = w,
                    biHeight = -h, // top-down BGRA32
                    biPlanes = 1,
                    biBitCount = 32
                }
            };
            Dib = Win32.CreateDIBSection(sdc, ref bmi, 0, out Bits, Section, 0);
            OldObj = Win32.SelectObject(Mdc, Dib);
            Win32.ReleaseDC(IntPtr.Zero, sdc);
        }

        // Fresh InteropBitmap over the SAME kernel Section = 0 extra physical RAM + new WPF MIL DUCE texture (fixes stale D3D9 cache on pooled reuse!)
        public InteropBitmap RebindBitmap()
        {
            Bmp = (InteropBitmap) Imaging.CreateBitmapSourceFromMemorySection(Section, W, H, PixelFormats.Bgra32, Stride, 0);
            return Bmp;
        }

        public void Dispose()
        {
            Bmp = null;
            if (Mdc != IntPtr.Zero)
            {
                if (OldObj != IntPtr.Zero) Win32.SelectObject(Mdc, OldObj);
                if (Dib != IntPtr.Zero) Win32.DeleteObject(Dib);
                Win32.DeleteDC(Mdc);
                Mdc = Dib = OldObj = Bits = IntPtr.Zero;
            }
            if (Section != IntPtr.Zero)
            {
                Win32.CloseHandle(Section);
                Section = IntPtr.Zero;
            }
        }
    }

    // Single shared FileMapping for standalone shots (scroll capture / editor reopen): half the RAM of byte[] + WriteableBitmap
    private sealed class StandaloneMem : IDisposable
    {
        public IntPtr Section;
        public IntPtr View;
        public InteropBitmap? Bmp;

        public StandaloneMem(int w, int h, int stride)
        {
            uint byteLen = (uint) ((long) h * stride);
            Section = Win32.CreateFileMapping(new IntPtr(-1), IntPtr.Zero, Win32.PAGE_READWRITE, 0, byteLen, null);
            if (Section == IntPtr.Zero)
                throw new OutOfMemoryException($"CreateFileMapping({byteLen}) failed");

            View = Win32.MapViewOfFile(Section, Win32.FILE_MAP_ALL_ACCESS, 0, 0, (UIntPtr) byteLen);
            if (View == IntPtr.Zero)
            {
                Win32.CloseHandle(Section);
                Section = IntPtr.Zero;
                throw new OutOfMemoryException($"MapViewOfFile({byteLen}) failed");
            }

            Bmp = (InteropBitmap) Imaging.CreateBitmapSourceFromMemorySection(Section, w, h, PixelFormats.Bgra32, stride, 0);
        }

        ~StandaloneMem() => DisposeCore();

        public void Dispose()
        {
            DisposeCore();
            GC.SuppressFinalize(this);
        }

        private void DisposeCore()
        {
            Bmp = null;
            if (View != IntPtr.Zero)
            {
                Win32.UnmapViewOfFile(View);
                View = IntPtr.Zero;
            }
            if (Section != IntPtr.Zero)
            {
                Win32.CloseHandle(Section);
                Section = IntPtr.Zero;
            }
        }
    }

    private const int MaxIdlePooled = 1;
    private static readonly Stack<FrameBuf> FreeBufs = new();
    private static DirectDib? _fastDib;

    internal readonly record struct DirectGrab(RawBuf Raw, int W, int H, int Stride, PxRect GlobalRc, NameFmt.CaptureMeta Meta);

    private sealed class DirectDib : IDisposable
    {
        public readonly int W;
        public readonly int H;
        public IntPtr Mdc;
        public IntPtr Dib;
        public IntPtr OldObj;
        public IntPtr Bits;

        public DirectDib(int w, int h)
        {
            W = w;
            H = h;
            IntPtr sdc = Win32.GetDC(IntPtr.Zero);
            Mdc = Win32.CreateCompatibleDC(sdc);
            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint) Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // top-down BGRA32
                    biPlanes = 1,
                    biBitCount = 32
                }
            };
            Dib = Win32.CreateDIBSection(sdc, ref bmi, 0, out Bits, IntPtr.Zero, 0);
            OldObj = Win32.SelectObject(Mdc, Dib);
            Win32.ReleaseDC(IntPtr.Zero, sdc);
        }

        public void Dispose()
        {
            if (Mdc != IntPtr.Zero)
            {
                if (OldObj != IntPtr.Zero) Win32.SelectObject(Mdc, OldObj);
                if (Dib != IntPtr.Zero) Win32.DeleteObject(Dib);
                Win32.DeleteDC(Mdc);
                Mdc = Dib = OldObj = Bits = IntPtr.Zero;
            }
        }
    }

    private FrameBuf? _buf;
    private StandaloneMem? _standalone;
    private readonly Dictionary<int, WriteableBitmap> _mosCache = new();
    private readonly Dictionary<int, WriteableBitmap> _gaussCache = new();

    public int Vx { get; private set; }
    public int Vy { get; private set; }
    internal void SetGlobalOrigin(int vx, int vy) { Vx = vx; Vy = vy; }
    public int W { get; private set; }
    public int H { get; private set; }
    public int PixelStride { get; private set; }
    public IntPtr PixelData { get; private set; }
    public byte* PixelPtr => (byte*) PixelData;
    public BitmapSource Bmp { get; private set; } = null!;
    public IntPtr MemDc => _buf?.Mdc ?? IntPtr.Zero;
    public List<MonInfo> Mons { get; private set; } = new();
    public List<SnapWin> SnapWins { get; private set; } = new();
    public string ActiveTitle { get; private set; } = "";
    public string ActiveProcess { get; private set; } = "";

    public NameFmt.CaptureMeta BuildMeta(int width, int height, PxRect? localBox = null, IntPtr hintHwnd = default)
    {
        string title = ActiveTitle;
        string proc = ActiveProcess;
        if (localBox is { Empty: false } box)
        {
            IntPtr h = ResolveWinForBox(box, hintHwnd);
            if (h != IntPtr.Zero)
            {
                var (t, p) = Win32.ReadWindowMeta(h);
                if (!string.IsNullOrEmpty(t)) title = t;
                if (!string.IsNullOrEmpty(p)) proc = p;
            }
        }
        return new NameFmt.CaptureMeta(width, height, title, proc);
    }

    public Color PixelAt(int x, int y)
    {
        if (PixelData == IntPtr.Zero) return Colors.Black;
        x = Math.Clamp(x, 0, W - 1);
        y = Math.Clamp(y, 0, H - 1);
        byte* p = PixelPtr + (long) y * PixelStride + (x << 2);
        return Color.FromArgb(255, p[2], p[1], p[0]);
    }

    public MonInfo MonAt(int x, int y)
    {
        foreach (var m in Mons)
            if (m.Bounds.Contains(x, y)) return m;

        MonInfo best = Mons[0];
        long bestD = long.MaxValue;
        foreach (var m in Mons)
        {
            long dx = x < m.Bounds.X ? m.Bounds.X - x : (x >= m.Bounds.R ? x - m.Bounds.R + 1 : 0);
            long dy = y < m.Bounds.Y ? m.Bounds.Y - y : (y >= m.Bounds.B ? y - m.Bounds.B + 1 : 0);
            long d = dx * dx + dy * dy;
            if (d < bestD) { bestD = d; best = m; }
        }
        return best;
    }

    public SnapWin HitSnapWin(int x, int y)
    {
        foreach (var w in SnapWins)
            if (w.Bounds.Contains(x, y)) return w;
        return new SnapWin(IntPtr.Zero, MonAt(x, y).Bounds);
    }

    public PxRect HitSnap(int x, int y) => HitSnapWin(x, y).Bounds;

    public IntPtr ResolveWinForBox(PxRect box, IntPtr hintHwnd)
    {
        if (box.Empty) return IntPtr.Zero;

        if (hintHwnd != IntPtr.Zero && IsLiveCapturableWin(hintHwnd))
        {
            foreach (var w in SnapWins)
            {
                if (w.Hwnd == hintHwnd && BoxIoU(box, w.Bounds) >= 0.35)
                    return hintHwnd;
            }
        }

        IntPtr bestH = IntPtr.Zero;
        double bestIou = 0.0;
        foreach (var w in SnapWins)
        {
            if (w.Hwnd == IntPtr.Zero || !IsLiveCapturableWin(w.Hwnd)) continue;
            double iou = BoxIoU(box, w.Bounds);
            if (iou > bestIou)
            {
                bestIou = iou;
                bestH = w.Hwnd;
            }
        }
        if (bestIou >= 0.35 && bestH != IntPtr.Zero)
            return bestH;

        int cx = box.X + box.W / 2;
        int cy = box.Y + box.H / 2;
        foreach (var w in SnapWins)
        {
            if (w.Hwnd != IntPtr.Zero && w.Bounds.Contains(cx, cy) && IsLiveCapturableWin(w.Hwnd))
                return w.Hwnd;
        }
        return IntPtr.Zero;
    }

    private static bool IsLiveCapturableWin(IntPtr h)
        => h != IntPtr.Zero && Win32.IsWindow(h) && Win32.IsWindowVisible(h) && !Win32.IsIconic(h);

    private static double BoxIoU(PxRect a, PxRect b)
    {
        PxRect inter = a.Intersect(b);
        if (inter.Empty) return 0.0;
        long ia = (long) inter.W * inter.H;
        long ua = (long) a.W * a.H + (long) b.W * b.H - ia;
        return ua > 0 ? ia / (double) ua : 0.0;
    }

    public (int X, int Y) CursorPx()
    {
        Win32.GetCursorPos(out var p);
        return (Math.Clamp(p.X - Vx, 0, W - 1), Math.Clamp(p.Y - Vy, 0, H - 1));
    }

    public WriteableBitmap GetMosaicBmp(int blk)
    {
        blk = Math.Clamp(blk, 4, 64);
        if (_mosCache.TryGetValue(blk, out var hit)) return hit;

        var wb = new WriteableBitmap(W, H, 96, 96, PixelFormats.Bgra32, null);
        wb.Lock();
        try
        {
            byte* dstBase = (byte*) wb.BackBuffer;
            int stride = wb.BackBufferStride;
            byte* src = PixelPtr;
            int srcStride = PixelStride;

            if (src != null)
            {
                for (int by = 0; by < H; by += blk)
                {
                    int eh = Math.Min(H, by + blk);
                    for (int bx = 0; bx < W; bx += blk)
                    {
                        int ew = Math.Min(W, bx + blk);
                        long sr = 0, sg = 0, sb = 0;
                        int cnt = (ew - bx) * (eh - by);
                        for (int y = by; y < eh; y++)
                        {
                            byte* row = src + (long) y * srcStride + (bx << 2);
                            for (int x = bx; x < ew; x++)
                            {
                                sb += row[0]; sg += row[1]; sr += row[2];
                                row += 4;
                            }
                        }
                        uint px = 0xFF000000u | ((uint) (sr / cnt) << 16) | ((uint) (sg / cnt) << 8) | (uint) (sb / cnt);
                        for (int y = by; y < eh; y++)
                        {
                            uint* dRow = (uint*) (dstBase + (long) y * stride) + bx;
                            for (int x = bx; x < ew; x++)
                                *dRow++ = px;
                        }
                    }
                }
            }
            wb.AddDirtyRect(new Int32Rect(0, 0, W, H));
        }
        finally
        {
            wb.Unlock();
        }
        wb.Freeze();
        _mosCache[blk] = wb;
        return wb;
    }

    public WriteableBitmap GetGaussianBmp(int strength)
    {
        strength = Math.Clamp(strength, 2, 128);
        if (_gaussCache.TryGetValue(strength, out var hit)) return hit;

        // 2x anti-aliased downsample + 3-pass O(1) sliding-window separable Gaussian + parallel bilinear reconstruct
        int radFull = Math.Max(2, (int) Math.Round(strength * 1.25));
        bool halfRes = radFull >= 6 && W >= 64 && H >= 64;
        int gw = halfRes ? (W + 1) >> 1 : W;
        int gh = halfRes ? (H + 1) >> 1 : H;
        int rad = halfRes ? Math.Max(2, (radFull + 1) >> 1) : radFull;

        using var bufA = RawBuf.Rent(gw * gh * 4);
        using var bufB = RawBuf.Rent(gw * gh * 4);

        byte* srcPtr = PixelPtr;
        int srcStride = PixelStride;
        uint* aPtr = (uint*) bufA.Ptr;
        uint* bPtr = (uint*) bufB.Ptr;
        int fullW = W, fullH = H;

        if (srcPtr != null)
        {
            if (halfRes)
            {
                Parallel.For(0, gh, y =>
                {
                    int sy0 = y << 1;
                    int sy1 = Math.Min(fullH - 1, sy0 + 1);
                    byte* r0 = srcPtr + (long) sy0 * srcStride;
                    byte* r1 = srcPtr + (long) sy1 * srcStride;
                    uint* dst = aPtr + (long) y * gw;
                    for (int x = 0; x < gw; x++)
                    {
                        int sx0 = x << 1;
                        int sx1 = Math.Min(fullW - 1, sx0 + 1);
                        int o0 = sx0 << 2, o1 = sx1 << 2;
                        uint b = (uint) (r0[o0] + r0[o1] + r1[o0] + r1[o1] + 2) >> 2;
                        uint g = (uint) (r0[o0 + 1] + r0[o1 + 1] + r1[o0 + 1] + r1[o1 + 1] + 2) >> 2;
                        uint r = (uint) (r0[o0 + 2] + r0[o1 + 2] + r1[o0 + 2] + r1[o1 + 2] + 2) >> 2;
                        dst[x] = 0xFF000000u | (r << 16) | (g << 8) | b;
                    }
                });
            }
            else
            {
                Parallel.For(0, gh, y =>
                {
                    uint* sr = (uint*) (srcPtr + (long) y * srcStride);
                    uint* dr = aPtr + (long) y * gw;
                    for (int x = 0; x < gw; x++)
                        dr[x] = sr[x] | 0xFF000000u;
                });
            }

            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlurH(aPtr, bPtr, gw, gh, rad);
                BoxBlurV(bPtr, aPtr, gw, gh, rad);
            }
        }

        var wb = new WriteableBitmap(fullW, fullH, 96, 96, PixelFormats.Bgra32, null);
        wb.Lock();
        try
        {
            byte* wbBase = (byte*) wb.BackBuffer;
            int wbStride = wb.BackBufferStride;

            if (!halfRes)
            {
                Parallel.For(0, fullH, y =>
                {
                    uint* sr = aPtr + (long) y * gw;
                    uint* dr = (uint*) (wbBase + (long) y * wbStride);
                    for (int x = 0; x < fullW; x++)
                        dr[x] = sr[x];
                });
            }
            else
            {
                Parallel.For(0, fullH, y =>
                {
                    int fy256 = (y << 7) - 64;
                    int y0 = fy256 >> 8;
                    int wy = fy256 & 0xFF;
                    if (fy256 < 0) { y0 = 0; wy = 0; }
                    int y1 = Math.Min(gh - 1, y0 + 1);
                    y0 = Math.Clamp(y0, 0, gh - 1);
                    int iwy = 256 - wy;

                    uint* r0 = aPtr + (long) y0 * gw;
                    uint* r1 = aPtr + (long) y1 * gw;
                    uint* dst = (uint*) (wbBase + (long) y * wbStride);

                    for (int x = 0; x < fullW; x++)
                    {
                        int fx256 = (x << 7) - 64;
                        int x0 = fx256 >> 8;
                        int wx = fx256 & 0xFF;
                        if (fx256 < 0) { x0 = 0; wx = 0; }
                        int x1 = Math.Min(gw - 1, x0 + 1);
                        x0 = Math.Clamp(x0, 0, gw - 1);
                        int iwx = 256 - wx;

                        uint c00 = r0[x0], c10 = r0[x1], c01 = r1[x0], c11 = r1[x1];
                        int w00 = iwx * iwy, w10 = wx * iwy, w01 = iwx * wy, w11 = wx * wy;

                        uint b = (uint) (((c00 & 0xFF) * w00 + (c10 & 0xFF) * w10 + (c01 & 0xFF) * w01 + (c11 & 0xFF) * w11 + 32768) >> 16);
                        uint g = (uint) (((c00 >> 8 & 0xFF) * w00 + (c10 >> 8 & 0xFF) * w10 + (c01 >> 8 & 0xFF) * w01 + (c11 >> 8 & 0xFF) * w11 + 32768) >> 16);
                        uint r = (uint) (((c00 >> 16 & 0xFF) * w00 + (c10 >> 16 & 0xFF) * w10 + (c01 >> 16 & 0xFF) * w01 + (c11 >> 16 & 0xFF) * w11 + 32768) >> 16);
                        dst[x] = 0xFF000000u | (r << 16) | (g << 8) | b;
                    }
                });
            }

            wb.AddDirtyRect(new Int32Rect(0, 0, fullW, fullH));
        }
        finally
        {
            wb.Unlock();
        }

        wb.Freeze();
        _gaussCache[strength] = wb;
        return wb;
    }

    private static void BoxBlurH(uint* src, uint* dst, int w, int h, int r)
    {
        int diam = r * 2 + 1;
        Parallel.For(0, h, y =>
        {
            uint* sRow = src + (long) y * w;
            uint* dRow = dst + (long) y * w;

            uint first = sRow[0];
            int sr = (int) (first >> 16 & 0xFF) * (r + 1);
            int sg = (int) (first >> 8 & 0xFF) * (r + 1);
            int sb = (int) (first & 0xFF) * (r + 1);

            for (int i = 1; i <= r; i++)
            {
                uint c = sRow[Math.Min(w - 1, i)];
                sr += (int) (c >> 16 & 0xFF);
                sg += (int) (c >> 8 & 0xFF);
                sb += (int) (c & 0xFF);
            }

            for (int x = 0; x < w; x++)
            {
                dRow[x] = 0xFF000000u | ((uint) (sr / diam) << 16) | ((uint) (sg / diam) << 8) | (uint) (sb / diam);
                uint rem = sRow[Math.Max(0, x - r)];
                uint add = sRow[Math.Min(w - 1, x + r + 1)];
                sr += (int) (add >> 16 & 0xFF) - (int) (rem >> 16 & 0xFF);
                sg += (int) (add >> 8 & 0xFF) - (int) (rem >> 8 & 0xFF);
                sb += (int) (add & 0xFF) - (int) (rem & 0xFF);
            }
        });
    }

    private static void BoxBlurV(uint* src, uint* dst, int w, int h, int r)
    {
        int diam = r * 2 + 1;
        Parallel.For(0, w, x =>
        {
            uint first = src[x];
            int sr = (int) (first >> 16 & 0xFF) * (r + 1);
            int sg = (int) (first >> 8 & 0xFF) * (r + 1);
            int sb = (int) (first & 0xFF) * (r + 1);

            for (int i = 1; i <= r; i++)
            {
                uint c = src[(long) Math.Min(h - 1, i) * w + x];
                sr += (int) (c >> 16 & 0xFF);
                sg += (int) (c >> 8 & 0xFF);
                sb += (int) (c & 0xFF);
            }

            for (int y = 0; y < h; y++)
            {
                dst[(long) y * w + x] = 0xFF000000u | ((uint) (sr / diam) << 16) | ((uint) (sg / diam) << 8) | (uint) (sb / diam);
                uint rem = src[(long) Math.Max(0, y - r) * w + x];
                uint add = src[(long) Math.Min(h - 1, y + r + 1) * w + x];
                sr += (int) (add >> 16 & 0xFF) - (int) (rem >> 16 & 0xFF);
                sg += (int) (add >> 8 & 0xFF) - (int) (rem >> 8 & 0xFF);
                sb += (int) (add & 0xFF) - (int) (rem & 0xFF);
            }
        });
    }

    public void Release()
    {
        _mosCache.Clear();
        _gaussCache.Clear();
        PixelData = IntPtr.Zero;
        Bmp = null!;

        var st = _standalone;
        _standalone = null;
        st?.Dispose();

        var b = _buf;
        _buf = null;
        if (b == null) return;

        b.Bmp = null;
        if (FreeBufs.Count < MaxIdlePooled)
            FreeBufs.Push(b);
        else
            b.Dispose();
    }

    private void RebindInteropBitmap()
    {
        IntPtr sec = _buf?.Section ?? _standalone?.Section ?? IntPtr.Zero;
        if (sec == IntPtr.Zero) return;
        var bmp = (InteropBitmap) Imaging.CreateBitmapSourceFromMemorySection(sec, W, H, PixelFormats.Bgra32, PixelStride, 0);
        if (_buf != null) _buf.Bmp = bmp;
        if (_standalone != null) _standalone.Bmp = bmp;
        Bmp = bmp;
    }

    public void BlitCropped(BitmapSource cropped, PxRect dstLocal)
    {
        if (PixelData == IntPtr.Zero) return;
        _mosCache.Clear();
        _gaussCache.Clear();
        dstLocal = dstLocal.Clamp(W, H);
        int cw = Math.Min(dstLocal.W, cropped.PixelWidth);
        int ch = Math.Min(dstLocal.H, cropped.PixelHeight);
        if (cw <= 0 || ch <= 0) return;

        BitmapSource bsrc = cropped.Format == PixelFormats.Bgra32 || cropped.Format == PixelFormats.Pbgra32
            ? cropped
            : new FormatConvertedBitmap(cropped, PixelFormats.Bgra32, null, 0);

        int srcStride = cw * 4;
        using var patch = RawBuf.Rent(ch * srcStride);
        bsrc.CopyPixels(new Int32Rect(0, 0, cw, ch), patch.Handle, patch.Length, srcStride);

        byte* pDstBase = PixelPtr;
        for (int y = 0; y < ch; y++)
        {
            uint* sp = (uint*) (patch.Ptr + (long) y * srcStride);
            uint* dp = (uint*) (pDstBase + (long) (dstLocal.Y + y) * PixelStride) + dstLocal.X;
            for (int x = 0; x < cw; x++)
                dp[x] = sp[x] | 0xFF000000u;
        }
        RebindInteropBitmap();
    }

    public void BlitRaw(byte[] srcBgra, int srcW, int srcH, PxRect dstLocal)
    {
        if (PixelData == IntPtr.Zero) return;
        _mosCache.Clear();
        _gaussCache.Clear();
        dstLocal = dstLocal.Clamp(W, H);
        int cw = Math.Min(dstLocal.W, srcW);
        int ch = Math.Min(dstLocal.H, srcH);
        if (cw <= 0 || ch <= 0) return;

        int srcStride = srcW * 4;
        byte* pDstBase = PixelPtr;
        fixed (byte* pPatch = srcBgra)
        {
            for (int y = 0; y < ch; y++)
            {
                uint* sp = (uint*) (pPatch + (long) y * srcStride);
                uint* dp = (uint*) (pDstBase + (long) (dstLocal.Y + y) * PixelStride) + dstLocal.X;
                for (int x = 0; x < cw; x++)
                    dp[x] = sp[x] | 0xFF000000u;
            }
        }
        RebindInteropBitmap();
    }

    public static Shot FromStandaloneBgra(byte[] bgra, int w, int h, int globalX, int globalY, double monScale, IntPtr hMon, string activeTitle = "", string activeProcess = "")
    {
        fixed (byte* pSrc = bgra)
            return FromStandalonePtr(pSrc, w, h, w * 4, globalX, globalY, monScale, hMon, activeTitle, activeProcess);
    }

    internal static Shot FromStandalonePtr(byte* srcPtr, int w, int h, int srcStride, int globalX, int globalY, double monScale, IntPtr hMon, string activeTitle = "", string activeProcess = "")
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        int dstStride = w * 4;

        var mem = new StandaloneMem(w, h, dstStride);
        byte* dstBase = (byte*) mem.View;
        for (int y = 0; y < h; y++)
        {
            uint* sp = (uint*) (srcPtr + (long) y * srcStride);
            uint* dp = (uint*) (dstBase + (long) y * dstStride);
            for (int x = 0; x < w; x++)
                dp[x] = sp[x] | 0xFF000000u;
        }
        mem.Bmp!.Invalidate();

        if (string.IsNullOrEmpty(activeTitle) && string.IsNullOrEmpty(activeProcess))
            (activeTitle, activeProcess) = Win32.ReadWindowMeta(Win32.GetForegroundWindow());

        return new Shot
        {
            _buf = null,
            _standalone = mem,
            Vx = globalX,
            Vy = globalY,
            W = w,
            H = h,
            PixelStride = dstStride,
            PixelData = mem.View,
            Bmp = mem.Bmp,
            Mons = [new MonInfo(hMon, new PxRect(0, 0, w, h), monScale > 0 ? monScale : 1.0)],
            SnapWins = [],
            ActiveTitle = activeTitle,
            ActiveProcess = activeProcess
        };
    }

    // DWM offscreen redirect grab via PrintWindow(PW_RENDERFULLCONTENT): rips clean pixels from occluded background HWNDs without activating them
    public static bool TryGrabWindowUnoccluded(IntPtr hwnd, Shot? bgShot, out byte[] bgra, out int outW, out int outH, out PxRect globalExtRc)
    {
        bgra = Array.Empty<byte>();
        outW = outH = 0;
        globalExtRc = default;

        if (!IsLiveCapturableWin(hwnd))
            return false;
        if (!Win32.GetWindowRect(hwnd, out var winRc) || winRc.W < 8 || winRc.H < 8)
            return false;

        if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT extRc, Marshal.SizeOf<Win32.RECT>()) != 0)
            extRc = winRc;

        if (Win32.IsZoomed(hwnd))
        {
            IntPtr hm = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfo(hm, ref mi))
            {
                extRc.Left = Math.Max(extRc.Left, mi.rcMonitor.Left);
                extRc.Top = Math.Max(extRc.Top, mi.rcMonitor.Top);
                extRc.Right = Math.Min(extRc.Right, mi.rcMonitor.Right);
                extRc.Bottom = Math.Min(extRc.Bottom, mi.rcMonitor.Bottom);
            }
        }

        int winW = winRc.W, winH = winRc.H;
        int cropX = Math.Clamp(extRc.Left - winRc.Left, 0, winW - 1);
        int cropY = Math.Clamp(extRc.Top - winRc.Top, 0, winH - 1);
        int cw = Math.Clamp(extRc.W, 1, winW - cropX);
        int ch = Math.Clamp(extRc.H, 1, winH - cropY);
        if (cw < 8 || ch < 8)
            return false;

        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        IntPtr mdc = Win32.CreateCompatibleDC(sdc);
        IntPtr dib = IntPtr.Zero, oldObj = IntPtr.Zero;
        try
        {
            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint) sizeof(Win32.BITMAPINFOHEADER),
                    biWidth = winW,
                    biHeight = -winH,
                    biPlanes = 1,
                    biBitCount = 32
                }
            };
            dib = Win32.CreateDIBSection(sdc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
                return false;

            oldObj = Win32.SelectObject(mdc, dib);

            bool ok = Win32.PrintWindow(hwnd, mdc, Win32.PW_RENDERFULLCONTENT);
            if (!ok || !HasNonBlackPixels((uint*) bits, winW, cropX, cropY, cw, ch))
            {
                new Span<uint>((void*) bits, winW * winH).Clear();
                ok = Win32.PrintWindow(hwnd, mdc, 0);
                if (!ok || !HasNonBlackPixels((uint*) bits, winW, cropX, cropY, cw, ch))
                    return false;
            }

            globalExtRc = new PxRect(winRc.Left + cropX, winRc.Top + cropY, cw, ch);
            outW = cw;
            outH = ch;
            bgra = new byte[cw * ch * 4];

            const int cornerPad = 14;
            fixed (byte* pOut = bgra)
            {
                for (int y = 0; y < ch; y++)
                {
                    uint* sRow = (uint*) bits + (long) (cropY + y) * winW + cropX;
                    uint* dRow = (uint*) (pOut + (long) y * cw * 4);
                    bool nearVertCorner = y < cornerPad || y >= ch - cornerPad;

                    for (int x = 0; x < cw; x++)
                    {
                        uint rawPx = sRow[x];
                        if (rawPx == 0 && nearVertCorner && (x < cornerPad || x >= cw - cornerPad) && bgShot != null)
                        {
                            int bx = globalExtRc.X + x - bgShot.Vx;
                            int by = globalExtRc.Y + y - bgShot.Vy;
                            if ((uint) bx < (uint) bgShot.W && (uint) by < (uint) bgShot.H)
                            {
                                Color bc = bgShot.PixelAt(bx, by);
                                dRow[x] = 0xFF000000u | ((uint) bc.R << 16) | ((uint) bc.G << 8) | bc.B;
                                continue;
                            }
                        }
                        dRow[x] = rawPx | 0xFF000000u;
                    }
                }
            }
            return true;
        }
        finally
        {
            if (mdc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) Win32.SelectObject(mdc, oldObj);
                if (dib != IntPtr.Zero) Win32.DeleteObject(dib);
                Win32.DeleteDC(mdc);
            }
            if (sdc != IntPtr.Zero)
                Win32.ReleaseDC(IntPtr.Zero, sdc);
        }
    }

    private static bool HasNonBlackPixels(uint* bits, int stridePx, int cx, int cy, int cw, int ch)
    {
        int stepY = Math.Max(1, ch / 32);
        int stepX = Math.Max(1, cw / 32);
        for (int y = 0; y < ch; y += stepY)
        {
            uint* row = bits + (long) (cy + y) * stridePx + cx;
            for (int x = 0; x < cw; x += stepX)
            {
                if ((row[x] & 0x00FFFFFFu) != 0)
                    return true;
            }
        }
        return false;
    }

    private static FrameBuf RentBuf(int vw, int vh)
    {
        while (FreeBufs.Count > 0)
        {
            var top = FreeBufs.Pop();
            if (top.W == vw && top.H == vh && top.Section != IntPtr.Zero && top.Mdc != IntPtr.Zero && top.Bits != IntPtr.Zero)
                return top;
            top.Dispose();
        }
        return new FrameBuf(vw, vh);
    }

    public static void TrimIdle()
    {
        while (FreeBufs.Count > 0)
            FreeBufs.Pop().Dispose();
        _fastDib?.Dispose();
        _fastDib = null;
        RawBuf.TrimIdle();
    }

    public static void FreePool() => TrimIdle();

    // Sub-5ms direct screen grab for rapid PrtScn / Alt+PrtScn: VirtualAlloc RawBuf (0 LOH), skips EnumWindows/WriteableBitmap/RTB
    internal static DirectGrab GrabDirect(int mode, bool fullAllMonitors, IntPtr ignoreHwnd, PxRect? activeOverlayLocalBox, bool includeCursor = false)
    {
        PxRect globalRc = ResolveDirectGlobalRect(mode, fullAllMonitors, ignoreHwnd, activeOverlayLocalBox, out IntPtr activeHwnd);
        var (winTitle, winProc) = Win32.ReadWindowMeta(activeHwnd != IntPtr.Zero ? activeHwnd : ResolveActiveDesktopHwnd(ignoreHwnd));
        int w = Math.Max(1, globalRc.W);
        int h = Math.Max(1, globalRc.H);
        int stride = w * 4;
        int rawBytes = h * stride;

        if (_fastDib == null || _fastDib.W < w || _fastDib.H < h || _fastDib.Mdc == IntPtr.Zero)
        {
            int allocW = Math.Max(w, _fastDib?.W ?? 0);
            int allocH = Math.Max(h, _fastDib?.H ?? 0);
            _fastDib?.Dispose();
            _fastDib = new DirectDib(allocW, allocH);
        }

        var dib = _fastDib;
        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        Win32.BitBlt(dib.Mdc, 0, 0, w, h, sdc, globalRc.X, globalRc.Y, Win32.SRCCOPY | Win32.CAPTUREBLT);
        Win32.ReleaseDC(IntPtr.Zero, sdc);

        if (includeCursor)
            DrawCursorOnDc(dib.Mdc, globalRc.X, globalRc.Y, w, h);
        Win32.GdiFlush();

        var raw = RawBuf.Rent(rawBytes);
        uint* dibBase = (uint*) dib.Bits;
        byte* rawBase = raw.Ptr;
        int dibW = dib.W;
        int wPairs = w >> 1;
        bool oddW = (w & 1) != 0;

        if ((long) w * h >= 500_000)
        {
            Parallel.For(0, h, y =>
            {
                uint* sRow = dibBase + (long) y * dibW;
                uint* dRow = (uint*) (rawBase + (long) y * stride);
                ulong* s64 = (ulong*) sRow;
                ulong* d64 = (ulong*) dRow;
                for (int i = 0; i < wPairs; i++)
                    d64[i] = s64[i] | 0xFF000000FF000000UL;
                if (oddW)
                    dRow[w - 1] = sRow[w - 1] | 0xFF000000u;
            });
        }
        else
        {
            for (int y = 0; y < h; y++)
            {
                uint* sRow = dibBase + (long) y * dibW;
                uint* dRow = (uint*) (rawBase + (long) y * stride);
                ulong* s64 = (ulong*) sRow;
                ulong* d64 = (ulong*) dRow;
                for (int i = 0; i < wPairs; i++)
                    d64[i] = s64[i] | 0xFF000000FF000000UL;
                if (oddW)
                    dRow[w - 1] = sRow[w - 1] | 0xFF000000u;
            }
        }

        var meta = new NameFmt.CaptureMeta(w, h, winTitle, winProc);
        return new DirectGrab(raw, w, h, stride, globalRc, meta);
    }

    private static IntPtr ResolveActiveDesktopHwnd(IntPtr ignoreHwnd)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero && fg != ignoreHwnd && Win32.IsWindowVisible(fg) && !Win32.IsIconic(fg))
            return fg;

        IntPtr found = IntPtr.Zero;
        var sb = new StringBuilder(64);
        Win32.EnumWindows((hWnd, _) =>
        {
            if (hWnd == ignoreHwnd || !IsEligibleDesktopWindow(hWnd, sb))
                return true;
            found = hWnd;
            return false;
        }, IntPtr.Zero);
        return found != IntPtr.Zero ? found : fg;
    }

    private static PxRect ResolveDirectGlobalRect(int mode, bool fullAllMonitors, IntPtr ignoreHwnd, PxRect? activeOverlayLocalBox, out IntPtr resolvedHwnd)
    {
        resolvedHwnd = IntPtr.Zero;
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
        var virt = new PxRect(vx, vy, vw, vh);

        if (mode == 1)
        {
            resolvedHwnd = ResolveActiveDesktopHwnd(ignoreHwnd);
            if (fullAllMonitors) return virt;
            return CursorMonitorGlobalRect(virt);
        }

        if (activeOverlayLocalBox is { Empty: false } ob)
        {
            var ovGlobal = new PxRect(vx + ob.X, vy + ob.Y, ob.W, ob.H).Intersect(virt);
            if (!ovGlobal.Empty) return ovGlobal;
        }

        IntPtr fg = Win32.GetForegroundWindow();
        if (TryGetCaptureableWindowGlobalRect(fg, ignoreHwnd, virt, out var fgRc))
        {
            resolvedHwnd = fg;
            return fgRc;
        }

        if (ignoreHwnd != IntPtr.Zero)
        {
            PxRect fallbackWin = default;
            IntPtr fallbackH = IntPtr.Zero;
            var sb = new StringBuilder(64);
            Win32.EnumWindows((hWnd, _) =>
            {
                if (hWnd == ignoreHwnd || !IsEligibleDesktopWindow(hWnd, sb))
                    return true;
                if (TryGetCaptureableWindowGlobalRect(hWnd, ignoreHwnd, virt, out var r))
                {
                    fallbackWin = r;
                    fallbackH = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (!fallbackWin.Empty)
            {
                resolvedHwnd = fallbackH;
                return fallbackWin;
            }
        }

        return CursorMonitorGlobalRect(virt);
    }

    private static bool TryGetCaptureableWindowGlobalRect(IntPtr hWnd, IntPtr ignoreHwnd, PxRect virt, out PxRect result)
    {
        result = default;
        if (hWnd == IntPtr.Zero || hWnd == ignoreHwnd || !Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
            return false;
        if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;
        if (Win32.GetWindowDisplayAffinity(hWnd, out uint aff) && aff == Win32.WDA_EXCLUDEFROMCAPTURE)
            return false;

        if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT rc, Marshal.SizeOf<Win32.RECT>()) != 0)
            if (!Win32.GetWindowRect(hWnd, out rc))
                return false;

        var pr = new PxRect(rc.Left, rc.Top, rc.W, rc.H);
        if (Win32.IsZoomed(hWnd))
        {
            IntPtr hm = Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfo(hm, ref mi))
                pr = pr.Intersect(new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.W, mi.rcMonitor.H));
        }

        pr = pr.Intersect(virt);
        if (pr.W < 8 || pr.H < 8)
            return false;

        result = pr;
        return true;
    }

    private static bool IsEligibleDesktopWindow(IntPtr hWnd, StringBuilder sb)
    {
        if (!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd)) return false;
        long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
        if ((ex & Win32.WS_EX_TRANSPARENT) != 0 && (ex & Win32.WS_EX_LAYERED) != 0) return false;
        if ((ex & Win32.WS_EX_LAYERED) != 0 &&
            Win32.GetLayeredWindowAttributes(hWnd, out _, out byte alpha, out uint flags) &&
            (flags & Win32.LWA_ALPHA) != 0 && alpha == 0)
            return false;

        sb.Clear();
        Win32.GetClassName(hWnd, sb, sb.Capacity);
        string cls = sb.ToString();
        return cls is not ("Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd");
    }

    private static PxRect CursorMonitorGlobalRect(PxRect fallback)
    {
        Win32.GetCursorPos(out var pt);
        IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (Win32.GetMonitorInfo(hMon, ref mi))
        {
            var r = new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.W, mi.rcMonitor.H);
            if (!r.Empty) return r;
        }
        return fallback;
    }

    public static Shot Capture(
        IReadOnlySet<IntPtr>? excludeSnapHwnds = null,
        IReadOnlyList<PxRect>? prioritySnapRects = null,
        bool includeCursor = false)
    {
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

        var fb = RentBuf(vw, vh);

        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        Win32.BitBlt(fb.Mdc, 0, 0, vw, vh, sdc, vx, vy, Win32.SRCCOPY | Win32.CAPTUREBLT);
        Win32.ReleaseDC(IntPtr.Zero, sdc);

        // Draw cursor onto GDI DIB BEFORE in-place 64-bit alpha clamp so XOR cursors never punch 0x00 alpha holes
        if (includeCursor)
            DrawCursorOnDc(fb.Mdc, vx, vy, vw, vh);
        Win32.GdiFlush();

        // Stamp opaque 0xFF alpha in-place on the single shared section (zero copy!)
        int n = vw * vh;
        ulong* p64 = (ulong*) fb.Bits;
        int n64 = n >> 1;
        for (int i = 0; i < n64; i++)
            p64[i] |= 0xFF000000FF000000UL;
        if ((n & 1) != 0)
            ((uint*) fb.Bits)[n - 1] |= 0xFF000000u;

        // WPF's InteropBitmap.Invalidate() can ghost old D3D9 textures after Detach -> fresh wrapper over same Section kills it cold
        var bmp = fb.RebindBitmap();

        var mons = GrabMonitors(vx, vy, vw, vh);
        var wins = GrabWindows(vx, vy, vw, vh, mons, excludeSnapHwnds, prioritySnapRects);

        IntPtr fg = Win32.GetForegroundWindow();
        if (excludeSnapHwnds != null && excludeSnapHwnds.Contains(fg))
            fg = wins.Count > 0 ? wins[0].Hwnd : IntPtr.Zero;
        var (actTitle, actProc) = Win32.ReadWindowMeta(fg);

        return new Shot
        {
            _buf = fb,
            Vx = vx, Vy = vy, W = vw, H = vh,
            PixelStride = fb.Stride,
            PixelData = fb.Bits,
            Bmp = bmp,
            Mons = mons, SnapWins = wins,
            ActiveTitle = actTitle,
            ActiveProcess = actProc
        };
    }

    internal static void DrawCursorOnDc(IntPtr mdc, int originX, int originY, int dcW, int dcH)
    {
        if (mdc == IntPtr.Zero || dcW <= 0 || dcH <= 0) return;

        var ci = new Win32.CURSORINFO { cbSize = Marshal.SizeOf<Win32.CURSORINFO>() };
        if (!Win32.GetCursorInfo(ref ci)) return;
        if ((ci.flags & Win32.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;

        DrawSpecificCursorOnDc(mdc, ci.hCursor, ci.ptScreenPos, originX, originY, dcW, dcH);
    }

    internal static void DrawSpecificCursorOnDc(IntPtr mdc, IntPtr hCursor, Win32.POINT screenPos, int originX, int originY, int dcW, int dcH)
    {
        if (mdc == IntPtr.Zero || hCursor == IntPtr.Zero) return;

        IntPtr hIcon = Win32.CopyIcon(hCursor);
        bool ownsCopy = hIcon != IntPtr.Zero && hIcon != hCursor;
        if (hIcon == IntPtr.Zero)
            hIcon = hCursor;

        Win32.ICONINFO ii = default;
        try
        {
            if (!Win32.GetIconInfo(hIcon, out ii))
                return;

            int bmpW = 0, bmpH = 0;
            int cbBm = Marshal.SizeOf<Win32.BITMAP>();
            if (ii.hbmColor != IntPtr.Zero && Win32.GetObject(ii.hbmColor, cbBm, out var bmCol) != 0 && bmCol.bmWidth > 0 && bmCol.bmHeight != 0)
            {
                bmpW = bmCol.bmWidth;
                bmpH = Math.Abs(bmCol.bmHeight);
            }
            else if (ii.hbmMask != IntPtr.Zero && Win32.GetObject(ii.hbmMask, cbBm, out var bmMask) != 0 && bmMask.bmWidth > 0 && bmMask.bmHeight != 0)
            {
                bmpW = bmMask.bmWidth;
                int mh = Math.Abs(bmMask.bmHeight);
                bmpH = (!ii.fIcon && mh >= bmpW * 2) ? mh / 2 : mh;
            }

            if (bmpW <= 0 || bmpH <= 0)
            {
                bmpW = Math.Max(16, Win32.GetSystemMetrics(Win32.SM_CXCURSOR));
                bmpH = Math.Max(16, Win32.GetSystemMetrics(Win32.SM_CYCURSOR));
            }

            double scale = 1.0;
            IntPtr hMon = Win32.MonitorFromPoint(screenPos, Win32.MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint monDpi, out _) == 0 && monDpi > 0)
            {
                int sysCx = Win32.GetSystemMetrics(Win32.SM_CXCURSOR);
                int monCx = Win32.GetSystemMetricsForDpi(Win32.SM_CXCURSOR, monDpi);
                if (sysCx > 0 && monCx > 0 && monCx != sysCx && bmpW != monCx)
                    scale = (double) monCx / sysCx;
            }

            int drawW = Math.Max(1, (int) Math.Round(bmpW * scale));
            int drawH = Math.Max(1, (int) Math.Round(bmpH * scale));
            int hotX = ii.fIcon ? 0 : (int) Math.Round(ii.xHotspot * scale);
            int hotY = ii.fIcon ? 0 : (int) Math.Round(ii.yHotspot * scale);

            int drawX = screenPos.X - originX - hotX;
            int drawY = screenPos.Y - originY - hotY;

            if (drawX + drawW <= 0 || drawY + drawH <= 0 || drawX >= dcW || drawY >= dcH)
                return;

            Win32.DrawIconEx(mdc, drawX, drawY, hIcon, drawW, drawH, 0, IntPtr.Zero, Win32.DI_NORMAL);
        }
        finally
        {
            if (ii.hbmColor != IntPtr.Zero) Win32.DeleteObject(ii.hbmColor);
            if (ii.hbmMask != IntPtr.Zero) Win32.DeleteObject(ii.hbmMask);
            if (ownsCopy) Win32.DestroyIcon(hIcon);
        }
    }

    private static List<MonInfo> GrabMonitors(int vx, int vy, int vw, int vh)
    {
        var list = new List<MonInfo>(4);
        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Win32.RECT _, IntPtr _) =>
        {
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfo(hMon, ref mi))
            {
                double sc = 1.0;
                if (Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                    sc = dx / 96.0;
                var r = new PxRect(mi.rcMonitor.Left - vx, mi.rcMonitor.Top - vy, mi.rcMonitor.W, mi.rcMonitor.H).Clamp(vw, vh);
                if (!r.Empty) list.Add(new MonInfo(hMon, r, sc));
            }
            return true;
        }, IntPtr.Zero);

        if (list.Count == 0)
            list.Add(new MonInfo(IntPtr.Zero, new PxRect(0, 0, vw, vh), 1.0));
        return list;
    }

    private static List<SnapWin> GrabWindows(
        int vx, int vy, int vw, int vh,
        List<MonInfo> mons,
        IReadOnlySet<IntPtr>? excludeHwnds,
        IReadOnlyList<PxRect>? priorityRects)
    {
        var list = new List<SnapWin>(36);

        if (priorityRects != null)
        {
            foreach (var pr in priorityRects)
            {
                var c = pr.Clamp(vw, vh);
                if (c.W >= 8 && c.H >= 8)
                    list.Add(new SnapWin(IntPtr.Zero, c));
            }
        }

        var sb = new StringBuilder(64);

        Win32.EnumWindows((hWnd, _) =>
        {
            if ((excludeHwnds != null && excludeHwnds.Contains(hWnd)) ||
                !Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
                return true;

            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (Win32.GetWindowDisplayAffinity(hWnd, out uint aff) && aff == Win32.WDA_EXCLUDEFROMCAPTURE)
                return true;

            long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & Win32.WS_EX_TRANSPARENT) != 0 && (ex & Win32.WS_EX_LAYERED) != 0)
                return true;

            if ((ex & Win32.WS_EX_LAYERED) != 0 &&
                Win32.GetLayeredWindowAttributes(hWnd, out uint _, out byte alpha, out uint flags) &&
                (flags & Win32.LWA_ALPHA) != 0 && alpha == 0)
                return true;

            sb.Clear();
            Win32.GetClassName(hWnd, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow")
                return true;

            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT rc, Marshal.SizeOf<Win32.RECT>()) != 0)
                if (!Win32.GetWindowRect(hWnd, out rc))
                    return true;

            var pr = new PxRect(rc.Left - vx, rc.Top - vy, rc.W, rc.H).Clamp(vw, vh);
            if (pr.W < 8 || pr.H < 8) return true;

            if (Win32.IsZoomed(hWnd))
            {
                IntPtr hm = Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST);
                foreach (var m in mons)
                    if (m.Handle == hm) { pr = pr.Intersect(m.Bounds); break; }
            }

            if (!pr.Empty) list.Add(new SnapWin(hWnd, pr));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public static PxRect ActiveWindowRect(Shot s, IntPtr ignoreHwnd)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero && fg != ignoreHwnd && Win32.IsWindowVisible(fg) && !Win32.IsIconic(fg))
        {
            if (Win32.DwmGetWindowAttribute(fg, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT rc, Marshal.SizeOf<Win32.RECT>()) != 0)
                Win32.GetWindowRect(fg, out rc);
            var pr = new PxRect(rc.Left - s.Vx, rc.Top - s.Vy, rc.W, rc.H).Clamp(s.W, s.H);
            if (Win32.IsZoomed(fg))
            {
                IntPtr hm = Win32.MonitorFromWindow(fg, Win32.MONITOR_DEFAULTTONEAREST);
                foreach (var m in s.Mons)
                    if (m.Handle == hm) { pr = pr.Intersect(m.Bounds); break; }
            }
            if (!pr.Empty) return pr;
        }
        var (cx, cy) = s.CursorPx();
        return s.MonAt(cx, cy).Bounds;
    }
}
