using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;

namespace ScreenSlop;

public static class Exporter
{
    private static readonly SemaphoreSlim EncodeGate = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
    private static readonly ConcurrentDictionary<long, Task> InFlight = new();
    private static readonly object ClipLock = new();

    private static long _jobId;
    private static long _latestClipSeq;
    private static long _committedClipSeq;

    public static RenderTargetBitmap RenderFinal(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items)
    {
        rc = rc.Clamp(shot.W, shot.H);
        int w = Math.Max(1, rc.W), h = Math.Max(1, rc.H);

        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.NearestNeighbor);
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-rc.X, -rc.Y));
            dc.DrawImage(shot.Bmp, new System.Windows.Rect(0, 0, shot.W, shot.H));
            foreach (var it in items)
                it.Draw(dc, shot, 1.0);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public static unsafe byte[] EncodeBuffer(byte[] raw, int w, int h, int stride, string ext, int quality)
    {
        ext = ext.ToLowerInvariant();
        int q = Math.Clamp(quality, 1, 100);
        int rawBytes = h * stride;

        switch (ext)
        {
            case ".webp":
            {
                var settings = new MagickReadSettings
                {
                    Width = (uint) w,
                    Height = (uint) h,
                    Format = MagickFormat.Bgra
                };
                using var img = new MagickImage(raw.AsSpan(0, rawBytes), settings);
                img.Settings.SetDefine(MagickFormat.WebP, "thread-level", "1");
                img.Settings.SetDefine(MagickFormat.WebP, "method", "2");
                if (q >= 100)
                {
                    img.Quality = 100;
                    img.Settings.SetDefine(MagickFormat.WebP, "lossless", "true");
                }
                else
                {
                    img.Quality = (uint) q;
                    img.Settings.SetDefine(MagickFormat.WebP, "lossless", "false");
                }
                return img.ToByteArray(MagickFormat.WebP);
            }

            case ".avif":
            {
                var settings = new MagickReadSettings
                {
                    Width = (uint) w,
                    Height = (uint) h,
                    Format = MagickFormat.Bgra
                };
                using var img = new MagickImage(raw.AsSpan(0, rawBytes), settings);
                // ImageMagick's AVIF coder lives in coders/heic.c so options MUST use "heic:*" prefix, not "avif:*"
                img.Settings.SetDefine("heic:speed", "8");
                if (q >= 100)
                {
                    img.Quality = 100;
                    img.Settings.SetDefine("heic:chroma", "444");
                    img.Settings.SetDefine("heic:lossless", "true");
                }
                else
                {
                    img.Quality = (uint) q;
                    if (q >= 90)
                        img.Settings.SetDefine("heic:chroma", "444");
                }
                return img.ToByteArray(MagickFormat.Avif);
            }

            case ".bmp":
                return EncodeBmp24(raw, w, h, stride);

            case ".jpg":
            case ".jpeg":
                fixed (byte* pRaw = raw)
                {
                    var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, (IntPtr) pRaw, rawBytes, stride);
                    using var ms = new MemoryStream();
                    var enc = new JpegBitmapEncoder { QualityLevel = q };
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    enc.Save(ms);
                    return ms.ToArray();
                }

            default:
                fixed (byte* pRaw = raw)
                {
                    var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, (IntPtr) pRaw, rawBytes, stride);
                    using var ms = new MemoryStream();
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    enc.Save(ms);
                    return ms.ToArray();
                }
        }
    }

    private static unsafe byte[] EncodeBmp24(byte[] raw, int w, int h, int srcStride)
    {
        int dstRow = (w * 3 + 3) & ~3;
        int imgSz = dstRow * h;
        const int fileHdr = 14;
        int infoHdr = sizeof(Win32.BITMAPINFOHEADER);
        byte[] dst = new byte[fileHdr + infoHdr + imgSz];

        fixed (byte* pDst = dst)
        fixed (byte* pSrc = raw)
        {
            pDst[0] = (byte) 'B';
            pDst[1] = (byte) 'M';
            *(int*) (pDst + 2) = dst.Length;
            *(int*) (pDst + 10) = fileHdr + infoHdr;

            *(Win32.BITMAPINFOHEADER*) (pDst + fileHdr) = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint) infoHdr,
                biWidth = w,
                biHeight = h,
                biPlanes = 1,
                biBitCount = 24,
                biSizeImage = (uint) imgSz
            };

            byte* pixDst = pDst + fileHdr + infoHdr;
            for (int y = 0; y < h; y++)
            {
                byte* s = pSrc + (long) (h - 1 - y) * srcStride;
                byte* d = pixDst + (long) y * dstRow;
                for (int x = 0; x < w; x++)
                {
                    d[0] = s[0];
                    d[1] = s[1];
                    d[2] = s[2];
                    s += 4;
                    d += 3;
                }
            }
        }
        return dst;
    }

    public static void CopyCapture(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items)
    {
        var rtb = RenderFinal(shot, rc, items);
        int w = rtb.PixelWidth, h = rtb.PixelHeight, stride = w * 4;
        byte[] raw = ArrayPool<byte>.Shared.Rent(h * stride);
        IntPtr hDib = IntPtr.Zero, hPng = IntPtr.Zero;
        long seq = Interlocked.Increment(ref _latestClipSeq);
        try
        {
            rtb.CopyPixels(raw, stride, 0);
            byte[] png = EncodeBuffer(raw, w, h, stride, ".png", 100);
            hDib = BuildDibGlobalMem(raw, w, h, stride);
            hPng = BuildBlobGlobalMem(png);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
        CommitClipboardHandles(seq, hDib, hPng);
    }

    public static string QuickSave(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, Cfg cfg)
    {
        var rtb = RenderFinal(shot, rc, items);
        int w = rtb.PixelWidth, h = rtb.PixelHeight, stride = w * 4;
        string ext = cfg.DefaultExt;
        var meta = shot.BuildMeta(w, h, rc);
        var (dir, fullPath) = NameFmt.AllocateSavePath(cfg, ext, meta);
        byte[] raw = ArrayPool<byte>.Shared.Rent(h * stride);
        try
        {
            rtb.CopyPixels(raw, stride, 0);
            return WriteEncodedBytes(EncodeBuffer(raw, w, h, stride, ext, cfg.ImgQuality), dir, fullPath);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    private static string WriteEncodedBytes(byte[] data, string dir, string fullPath)
    {
        string fileName = Path.GetFileName(fullPath);
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(fullPath, data);
            return fullPath;
        }
        catch
        {
            try
            {
                string fallbackDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenSlop");
                Directory.CreateDirectory(fallbackDir);
                string path = Path.Combine(fallbackDir, fileName);
                File.WriteAllBytes(path, data);
                return path;
            }
            catch
            {
                return "";
            }
        }
    }

    public static async Task SaveAsOutputAsync(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, string path, Cfg cfg)
    {
        if (rc.Empty) return;
        var rtb = RenderFinal(shot, rc, items);

        Sfx.Play(cfg.SfxDone);
        var toast = ShotToastWin.ShowToast(cfg.ShotAnim, rtb, shot, rc, "", expectSavedFile: true);

        int w = rtb.PixelWidth, h = rtb.PixelHeight, stride = w * 4;
        int quality = cfg.ImgQuality;
        byte[] raw = ArrayPool<byte>.Shared.Rent(h * stride);
        rtb.CopyPixels(raw, stride, 0);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = cfg.DefaultExt;

        var saveTask = EnqueueTrackedJob(async () =>
        {
            await EncodeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                byte[] encoded = EncodeBuffer(raw, w, h, stride, ext, quality);
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(path, encoded);
                return path;
            }
            catch
            {
                return "";
            }
            finally
            {
                EncodeGate.Release();
                ArrayPool<byte>.Shared.Return(raw);
            }
        });

        toast?.BindSaveTask(saveTask);
        await saveTask;
    }

    public static Task QuickSaveOutputAsync(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, Cfg cfg)
        => RunRegionOutputAsync(shot, rc, items, cfg, doCopy: cfg.AutoCopy, doSave: true, notifyClipWhenUnsaved: false);

    public static Task DirectOutputAsync(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, Cfg cfg)
        => RunRegionOutputAsync(shot, rc, items, cfg, doCopy: cfg.AutoCopy || !cfg.AutoSave, doSave: cfg.AutoSave, notifyClipWhenUnsaved: true);

    private static Task RunRegionOutputAsync(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, Cfg cfg, bool doCopy, bool doSave, bool notifyClipWhenUnsaved)
    {
        if (rc.Empty) return Task.CompletedTask;

        var rtb = RenderFinal(shot, rc, items);
        int w = rtb.PixelWidth, h = rtb.PixelHeight, stride = w * 4;
        byte[] raw = ArrayPool<byte>.Shared.Rent(h * stride);
        rtb.CopyPixels(raw, stride, 0);

        var globalRc = new PxRect(shot.Vx + rc.X, shot.Vy + rc.Y, rc.W, rc.H);
        var meta = shot.BuildMeta(w, h, rc);
        return DispatchRawOutput(raw, w, h, stride, globalRc, rtb, meta, cfg, doCopy, doSave, notifyClipWhenUnsaved);
    }

    // Zero-RenderTargetBitmap fast lane for rapid PrtScn / Alt+PrtScn bursts (raw pixels already grabbed in ~4ms via GDI BitBlt)
    internal static Task DispatchFastGrabOutput(Shot.DirectGrab grab, Cfg cfg)
    {
        bool doCopy = cfg.AutoCopy || !cfg.AutoSave;
        bool doSave = cfg.AutoSave;
        return DispatchRawOutput(grab.Raw, grab.W, grab.H, grab.Stride, grab.GlobalRc, grab.PreviewBmp, grab.Meta, cfg, doCopy, doSave, notifyClipWhenUnsaved: true);
    }

    private static Task DispatchRawOutput(
        byte[] raw, int w, int h, int stride,
        PxRect globalRc, BitmapSource? previewBmp, NameFmt.CaptureMeta meta,
        Cfg cfg, bool doCopy, bool doSave, bool notifyClipWhenUnsaved)
    {
        string ext = cfg.DefaultExt;
        int quality = cfg.ImgQuality;
        bool notify = cfg.NotifyOnSave;

        // Allocate sequential save path & monotonic clipboard sequence synchronously on keypress order!
        long clipSeq = doCopy ? Interlocked.Increment(ref _latestClipSeq) : 0;
        var (targetDir, targetPath) = doSave ? NameFmt.AllocateSavePath(cfg, ext, meta) : ("", "");

        Sfx.Play(cfg.SfxDone);
        ToastItem? toast = null;
        if (previewBmp != null && cfg.ShotAnim is 1 or 2)
            toast = ShotToastWin.ShowToastGlobal(cfg.ShotAnim, previewBmp, globalRc, "", expectSavedFile: doSave, meta: meta);

        var job = EnqueueTrackedJob(async () =>
        {
            await EncodeGate.WaitAsync().ConfigureAwait(false);
            IntPtr hDib = IntPtr.Zero, hPng = IntPtr.Zero;
            string saved = "";
            try
            {
                byte[]? diskBytes = null;
                if (doSave)
                {
                    diskBytes = EncodeBuffer(raw, w, h, stride, ext, quality);
                    saved = WriteEncodedBytes(diskBytes, targetDir, targetPath);
                }

                // Only build 4K clipboard HGLOBALs if a newer rapid-fire PrtScn hasn't already superseded this frame!
                if (doCopy && clipSeq >= Volatile.Read(ref _latestClipSeq))
                {
                    byte[] pngBytes = (diskBytes != null && ext == ".png")
                        ? diskBytes
                        : EncodeBuffer(raw, w, h, stride, ".png", 100);

                    if (clipSeq >= Volatile.Read(ref _latestClipSeq))
                    {
                        hDib = BuildDibGlobalMem(raw, w, h, stride);
                        hPng = BuildBlobGlobalMem(pngBytes);
                    }
                }
            }
            finally
            {
                EncodeGate.Release();
                ArrayPool<byte>.Shared.Return(raw);
            }

            if (doCopy && (hDib != IntPtr.Zero || hPng != IntPtr.Zero))
                CommitClipboardHandles(clipSeq, hDib, hPng);

            if (notify)
            {
                if (!string.IsNullOrEmpty(saved))
                    App.Inst.NotifyUser(L.S($"已保存至 {Path.GetFileName(saved)}", $"Saved to {Path.GetFileName(saved)}"));
                else if (notifyClipWhenUnsaved && clipSeq >= Volatile.Read(ref _latestClipSeq))
                    App.Inst.NotifyUser(L.S("截屏已复制到剪贴板", "Screenshot copied to clipboard"));
            }

            return saved;
        });

        if (toast != null && doSave)
            toast.BindSaveTask(job);

        return job;
    }

    private static Task<string> EnqueueTrackedJob(Func<Task<string>> body)
    {
        long id = Interlocked.Increment(ref _jobId);
        var task = Task.Run(body);
        InFlight[id] = task;
        task.ContinueWith(_ => InFlight.TryRemove(id, out Task? _), TaskScheduler.Default);
        return task;
    }

    public static void WaitPendingJobs(int timeoutMs = 4000)
    {
        var snapshot = InFlight.Values;
        if (snapshot.Count == 0) return;
        try { Task.WaitAll([.. snapshot], timeoutMs); } catch { }
    }

    public static unsafe void CopyTextToClipboard(string text)
    {
        if (!Win32.OpenClipboard(IntPtr.Zero)) return;
        try
        {
            Win32.EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr hMem = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr) bytes);
            if (hMem == IntPtr.Zero) return;
            IntPtr ptr = Win32.GlobalLock(hMem);
            if (ptr != IntPtr.Zero)
            {
                fixed (char* src = text)
                    Buffer.MemoryCopy(src, (void*) ptr, bytes, text.Length * 2);
                *((short*) ptr + text.Length) = 0;
                Win32.GlobalUnlock(hMem);
            }
            if (Win32.SetClipboardData(Win32.CF_UNICODETEXT, hMem) == IntPtr.Zero)
                Win32.GlobalFree(hMem);
        }
        finally
        {
            Win32.CloseClipboard();
        }
    }

    private static unsafe IntPtr BuildDibGlobalMem(byte[] topDown, int w, int h, int stride)
    {
        int hdrSz = sizeof(Win32.BITMAPINFOHEADER);
        long imgSz = (long) h * stride;
        long totalSz = hdrSz + imgSz;

        IntPtr hMem = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr) totalSz);
        if (hMem == IntPtr.Zero) return IntPtr.Zero;

        IntPtr p = Win32.GlobalLock(hMem);
        if (p == IntPtr.Zero)
        {
            Win32.GlobalFree(hMem);
            return IntPtr.Zero;
        }

        try
        {
            *(Win32.BITMAPINFOHEADER*) p = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint) hdrSz,
                biWidth = w,
                biHeight = h,
                biPlanes = 1,
                biBitCount = 32,
                biSizeImage = (uint) imgSz
            };

            byte* dstBase = (byte*) p + hdrSz;
            fixed (byte* pSrc = topDown)
            {
                for (int y = 0; y < h; y++)
                {
                    byte* sRow = pSrc + (long) (h - 1 - y) * stride;
                    byte* dRow = dstBase + (long) y * stride;
                    Buffer.MemoryCopy(sRow, dRow, stride, stride);
                }
            }
        }
        finally
        {
            Win32.GlobalUnlock(hMem);
        }

        return hMem;
    }

    private static IntPtr BuildBlobGlobalMem(byte[] data)
    {
        IntPtr hMem = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr) data.Length);
        if (hMem == IntPtr.Zero) return IntPtr.Zero;
        IntPtr p = Win32.GlobalLock(hMem);
        if (p == IntPtr.Zero)
        {
            Win32.GlobalFree(hMem);
            return IntPtr.Zero;
        }
        Marshal.Copy(data, 0, p, data.Length);
        Win32.GlobalUnlock(hMem);
        return hMem;
    }

    private static void CommitClipboardHandles(long clipSeq, IntPtr hDib, IntPtr hPng)
    {
        lock (ClipLock)
        {
            if (clipSeq < _committedClipSeq)
            {
                // Older slow-encoding frame finished after a newer frame; nuke stale handles so we never clobber latest shot
                if (hDib != IntPtr.Zero) Win32.GlobalFree(hDib);
                if (hPng != IntPtr.Zero) Win32.GlobalFree(hPng);
                return;
            }

            bool dibTransferred = hDib == IntPtr.Zero;
            bool pngTransferred = hPng == IntPtr.Zero;

            for (int retry = 0; retry < 5; retry++)
            {
                if (Win32.OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        Win32.EmptyClipboard();
                        if (!dibTransferred && Win32.SetClipboardData(Win32.CF_DIB, hDib) != IntPtr.Zero)
                            dibTransferred = true;

                        uint pngFmt = Win32.RegisterClipboardFormat("PNG");
                        if (!pngTransferred && pngFmt != 0 && Win32.SetClipboardData(pngFmt, hPng) != IntPtr.Zero)
                            pngTransferred = true;

                        _committedClipSeq = clipSeq;
                    }
                    finally
                    {
                        Win32.CloseClipboard();
                    }
                    break;
                }
                Thread.Sleep(10);
            }

            if (!dibTransferred && hDib != IntPtr.Zero) Win32.GlobalFree(hDib);
            if (!pngTransferred && hPng != IntPtr.Zero) Win32.GlobalFree(hPng);
        }
    }

    public static Task<string> SaveBitmapToDefaultAsync(BitmapSource bmp, Cfg cfg, NameFmt.CaptureMeta? meta = null)
    {
        int w = Math.Max(1, bmp.PixelWidth);
        int h = Math.Max(1, bmp.PixelHeight);
        int stride = w * 4;
        string ext = cfg.DefaultExt;
        int quality = cfg.ImgQuality;
        var effMeta = meta is { } m ? m with { Width = w, Height = h } : new NameFmt.CaptureMeta(w, h, "", "");
        var (dir, fullPath) = NameFmt.AllocateSavePath(cfg, ext, effMeta);

        byte[] raw = ArrayPool<byte>.Shared.Rent(h * stride);
        CopyBgraPixels(bmp, raw, stride);

        return EnqueueTrackedJob(async () =>
        {
            await EncodeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                byte[] data = EncodeBuffer(raw, w, h, stride, ext, quality);
                return WriteEncodedBytes(data, dir, fullPath);
            }
            catch
            {
                return "";
            }
            finally
            {
                EncodeGate.Release();
                ArrayPool<byte>.Shared.Return(raw);
            }
        });
    }

    public static Task<string> SaveBitmapToTempAsync(BitmapSource bmp, Cfg cfg)
    {
        int w = Math.Max(1, bmp.PixelWidth);
        int h = Math.Max(1, bmp.PixelHeight);
        int stride = w * 4;
        string ext = cfg.DefaultExt;
        int quality = cfg.ImgQuality;

        byte[] raw = ArrayPool<byte>.Shared.Rent(h * stride);
        CopyBgraPixels(bmp, raw, stride);

        return EnqueueTrackedJob(async () =>
        {
            await EncodeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "ScreenSlop", "Preview");
                Directory.CreateDirectory(dir);
                PruneOldTempPreviews(dir);

                string fileName = $"ScreenSlop_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid().ToString("N")[..4]}{ext}";
                string fullPath = Path.Combine(dir, fileName);
                byte[] data = EncodeBuffer(raw, w, h, stride, ext, quality);
                File.WriteAllBytes(fullPath, data);
                return fullPath;
            }
            catch
            {
                return "";
            }
            finally
            {
                EncodeGate.Release();
                ArrayPool<byte>.Shared.Return(raw);
            }
        });
    }

    private static void CopyBgraPixels(BitmapSource bmp, byte[] dst, int stride)
    {
        BitmapSource src = bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Pbgra32
            ? bmp
            : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        src.CopyPixels(dst, stride, 0);
    }

    private static void PruneOldTempPreviews(string dir)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddHours(-24);
            foreach (string f in Directory.EnumerateFiles(dir, "ScreenSlop_*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(f) < cutoff)
                        File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
    }
}
