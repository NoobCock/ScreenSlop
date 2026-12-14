using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenSlop;

public static class Exporter
{
    private static readonly SemaphoreSlim EncodeGate = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
    private static readonly ConcurrentDictionary<long, Task> InFlight = new();
    private static readonly object ClipLock = new();

    private static long _jobId;
    private static long _latestClipSeq;
    private static long _committedClipSeq;

    public static bool HasPendingJobs => !InFlight.IsEmpty;

    public static unsafe BitmapSource RenderIndependentBitmap(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items)
    {
        if (items.Count > 0 || shot.PixelPtr == null)
            return RenderFinal(shot, rc, items);

        rc = rc.Clamp(shot.W, shot.H);
        int w = Math.Max(1, rc.W), h = Math.Max(1, rc.H);
        int dstStride = w * 4;
        byte[] pixels = new byte[h * dstStride];
        fixed (byte* pDst = pixels)
        {
            byte* srcBase = shot.PixelPtr;
            int srcStride = shot.PixelStride;
            for (int y = 0; y < h; y++)
            {
                byte* s = srcBase + (long) (rc.Y + y) * srcStride + (rc.X << 2);
                byte* d = pDst + (long) y * dstStride;
                Buffer.MemoryCopy(s, d, dstStride, dstStride);
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, dstStride);
        bmp.Freeze();
        return bmp;
    }

    public static RenderTargetBitmap RenderFinal(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items)
    {
        rc = rc.Clamp(shot.W, shot.H);
        int w = Math.Max(1, rc.W), h = Math.Max(1, rc.H);

        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.NearestNeighbor);
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-rc.X, -rc.Y));
            dc.DrawImage(shot.Bmp, new Rect(0, 0, shot.W, shot.H));
            foreach (var it in items)
                it.Draw(dc, shot, 1.0);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    // Fast path: when there are zero annotations, crop straight from Shot's shared section into VirtualAlloc RawBuf (no 16-33MB RenderTargetBitmap!)
    private static unsafe RawBuf ExtractRaw(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, out int w, out int h, out int stride)
    {
        rc = rc.Clamp(shot.W, shot.H);
        w = Math.Max(1, rc.W);
        h = Math.Max(1, rc.H);
        stride = w * 4;
        var raw = RawBuf.Rent(h * stride);

        if (items.Count == 0 && shot.PixelPtr != null)
        {
            byte* srcBase = shot.PixelPtr;
            int srcStride = shot.PixelStride;
            byte* dstBase = raw.Ptr;
            for (int y = 0; y < h; y++)
            {
                byte* s = srcBase + (long) (rc.Y + y) * srcStride + (rc.X << 2);
                byte* d = dstBase + (long) y * stride;
                Buffer.MemoryCopy(s, d, stride, stride);
            }
            return raw;
        }

        var rtb = RenderFinal(shot, rc, items);
        rtb.CopyPixels(Int32Rect.Empty, raw.Handle, raw.Length, stride);
        return raw;
    }

    public static unsafe byte[] EncodeBuffer(byte* raw, int w, int h, int stride, string ext, int quality)
        => Codec.Encode(raw, w, h, stride, ext, quality);

    public static void CopyCapture(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items)
    {
        using var raw = ExtractRaw(shot, rc, items, out int w, out int h, out int stride);
        IntPtr hDib = IntPtr.Zero, hPng = IntPtr.Zero;
        long seq = Interlocked.Increment(ref _latestClipSeq);

        byte[] png = Codec.Encode(raw, w, h, stride, ".png", 100);
        hDib = BuildDibGlobalMem(raw, w, h, stride);
        hPng = BuildBlobGlobalMem(png);
        CommitClipboardHandles(seq, hDib, hPng);
        App.TryInst?.NotifyActivity();
    }

    public static string QuickSave(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, Cfg cfg)
    {
        using var raw = ExtractRaw(shot, rc, items, out int w, out int h, out int stride);
        string ext = cfg.DefaultExt;
        var meta = shot.BuildMeta(w, h, rc);
        var (dir, fullPath) = NameFmt.AllocateSavePath(cfg, ext, meta);
        string saved = WriteEncodedBytes(Codec.Encode(raw, w, h, stride, ext, cfg.ImgQuality), dir, fullPath);
        App.TryInst?.NotifyActivity();
        return saved;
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

    private static bool NeedFullToastBmp(Cfg cfg, bool expectSavedFile, string ext)
    {
        if (!expectSavedFile) return true;
        if (cfg.AnyGestureUses(ToastAct.PinSticker) || cfg.AnyGestureUses(ToastAct.CopyImage))
            return true;
        bool lossy = ext is not (".png" or ".bmp");
        if (lossy && (cfg.AnyGestureUses(ToastAct.BuiltInEditor) || cfg.AnyGestureUses(ToastAct.QuickSave) || cfg.AnyGestureUses(ToastAct.SaveAs)))
            return true;
        return false;
    }

    public static async Task SaveAsOutputAsync(Shot shot, PxRect rc, IReadOnlyList<AnnItem> items, string path, Cfg cfg)
    {
        if (rc.Empty) return;

        var raw = ExtractRaw(shot, rc, items, out int w, out int h, out int stride);
        int quality = cfg.ImgQuality;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = cfg.DefaultExt;

        Sfx.Play(cfg.SfxDone);
        ToastItem? toast = null;
        if (cfg.ShotAnim is 1 or 2)
        {
            var globalRc = new PxRect(shot.Vx + rc.X, shot.Vy + rc.Y, rc.W, rc.H);
            var meta = shot.BuildMeta(w, h, rc);
            toast = ShotToastWin.ShowToastFromRaw(
                cfg.ShotAnim, raw, w, h, stride, globalRc, "",
                expectSavedFile: true, keepFullBmp: NeedFullToastBmp(cfg, true, ext), meta: meta);
        }

        var saveTask = EnqueueTrackedJob(async () =>
        {
            await EncodeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                byte[] encoded = Codec.Encode(raw, w, h, stride, ext, quality);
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
                raw.Dispose();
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

        var raw = ExtractRaw(shot, rc, items, out int w, out int h, out int stride);
        var globalRc = new PxRect(shot.Vx + rc.X, shot.Vy + rc.Y, rc.W, rc.H);
        var meta = shot.BuildMeta(w, h, rc);
        return DispatchRawOutput(raw, w, h, stride, globalRc, meta, cfg, doCopy, doSave, notifyClipWhenUnsaved);
    }

    internal static Task DispatchFastGrabOutput(Shot.DirectGrab grab, Cfg cfg)
    {
        bool doCopy = cfg.AutoCopy || !cfg.AutoSave;
        bool doSave = cfg.AutoSave;
        return DispatchRawOutput(grab.Raw, grab.W, grab.H, grab.Stride, grab.GlobalRc, grab.Meta, cfg, doCopy, doSave, notifyClipWhenUnsaved: true);
    }

    private static Task DispatchRawOutput(
        RawBuf raw, int w, int h, int stride,
        PxRect globalRc, NameFmt.CaptureMeta meta,
        Cfg cfg, bool doCopy, bool doSave, bool notifyClipWhenUnsaved)
    {
        string ext = cfg.DefaultExt;
        int quality = cfg.ImgQuality;
        bool notify = cfg.NotifyOnSave;

        long clipSeq = doCopy ? Interlocked.Increment(ref _latestClipSeq) : 0;
        var (targetDir, targetPath) = doSave ? NameFmt.AllocateSavePath(cfg, ext, meta) : ("", "");

        Sfx.Play(cfg.SfxDone);
        ToastItem? toast = null;
        if (cfg.ShotAnim is 1 or 2)
        {
            toast = ShotToastWin.ShowToastFromRaw(
                cfg.ShotAnim, raw, w, h, stride, globalRc, "",
                expectSavedFile: doSave, keepFullBmp: NeedFullToastBmp(cfg, doSave, ext), meta: meta);
        }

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
                    diskBytes = Codec.Encode(raw, w, h, stride, ext, quality);
                    saved = WriteEncodedBytes(diskBytes, targetDir, targetPath);
                }

                if (doCopy && clipSeq >= Volatile.Read(ref _latestClipSeq))
                {
                    byte[] pngBytes = (diskBytes != null && ext == ".png")
                        ? diskBytes
                        : Codec.Encode(raw, w, h, stride, ".png", 100);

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
                raw.Dispose();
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
        task.ContinueWith(_ =>
        {
            InFlight.TryRemove(id, out Task? _);
            App.TryInst?.NotifyActivity();
        }, TaskScheduler.Default);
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

    private static unsafe IntPtr BuildDibGlobalMem(RawBuf raw, int w, int h, int stride)
        => BuildDibGlobalMem(raw.Ptr, w, h, stride);

    private static unsafe IntPtr BuildDibGlobalMem(byte* topDown, int w, int h, int stride)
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
            for (int y = 0; y < h; y++)
            {
                byte* sRow = topDown + (long) (h - 1 - y) * stride;
                byte* dRow = dstBase + (long) y * stride;
                Buffer.MemoryCopy(sRow, dRow, stride, stride);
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

    public static void CopyBitmapToClipboard(BitmapSource bmp)
    {
        int w = Math.Max(1, bmp.PixelWidth);
        int h = Math.Max(1, bmp.PixelHeight);
        int stride = w * 4;
        using var raw = RawBuf.Rent(h * stride);
        CopyBgraPixels(bmp, raw, stride);

        long seq = Interlocked.Increment(ref _latestClipSeq);
        byte[] png = Codec.Encode(raw, w, h, stride, ".png", 100);
        IntPtr hDib = BuildDibGlobalMem(raw, w, h, stride);
        IntPtr hPng = BuildBlobGlobalMem(png);
        CommitClipboardHandles(seq, hDib, hPng);
        App.TryInst?.NotifyActivity();
    }

    public static Task<string> SaveBitmapToPathAsync(BitmapSource bmp, string fullPath, Cfg cfg)
    {
        int w = Math.Max(1, bmp.PixelWidth);
        int h = Math.Max(1, bmp.PixelHeight);
        int stride = w * 4;
        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = cfg.DefaultExt;
        int quality = cfg.ImgQuality;
        string dir = Path.GetDirectoryName(fullPath) ?? "";

        var raw = RawBuf.Rent(h * stride);
        CopyBgraPixels(bmp, raw, stride);

        return EnqueueTrackedJob(async () =>
        {
            await EncodeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                byte[] data = Codec.Encode(raw, w, h, stride, ext, quality);
                return WriteEncodedBytes(data, dir, fullPath);
            }
            catch
            {
                return "";
            }
            finally
            {
                EncodeGate.Release();
                raw.Dispose();
            }
        });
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

        var raw = RawBuf.Rent(h * stride);
        CopyBgraPixels(bmp, raw, stride);

        return EnqueueTrackedJob(async () =>
        {
            await EncodeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                byte[] data = Codec.Encode(raw, w, h, stride, ext, quality);
                return WriteEncodedBytes(data, dir, fullPath);
            }
            catch
            {
                return "";
            }
            finally
            {
                EncodeGate.Release();
                raw.Dispose();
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

        var raw = RawBuf.Rent(h * stride);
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
                byte[] data = Codec.Encode(raw, w, h, stride, ext, quality);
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
                raw.Dispose();
            }
        });
    }

    private static void CopyBgraPixels(BitmapSource bmp, RawBuf dst, int stride)
    {
        BitmapSource src = bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Pbgra32
            ? bmp
            : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        src.CopyPixels(Int32Rect.Empty, dst.Handle, dst.Length, stride);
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
