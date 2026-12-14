using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenSlop;

public sealed unsafe partial class Shot
{
    private readonly Dictionary<int, WriteableBitmap> _mosCache = new();
    private readonly Dictionary<int, WriteableBitmap> _gaussCache = new();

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
}
