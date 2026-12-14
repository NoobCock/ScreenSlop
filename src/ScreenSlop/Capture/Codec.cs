using System;
using System.Runtime.InteropServices;

namespace ScreenSlop;

// Zero-copy image encoders: WIC COM for PNG/JPEG, libwebp.dll (364KB) for WebP, avif.dll (4.5MB libavif+aom) for AVIF, raw C# for BMP.
// Native codec DLLs are lazy-loaded only on first WebP/AVIF save, so PNG/JPG/BMP users pay 0 KB native codec RAM.
internal static unsafe class Codec
{
    public static byte[] Encode(RawBuf raw, int w, int h, int stride, string ext, int quality)
        => Encode(raw.Ptr, w, h, stride, ext, quality);

    public static byte[] Encode(byte* bgra, int w, int h, int stride, string ext, int quality)
    {
        ext = ext.ToLowerInvariant();
        int q = Math.Clamp(quality, 1, 100);

        return ext switch
        {
            ".webp" => EncodeWebp(bgra, w, h, stride, q),
            ".avif" => EncodeAvif(bgra, w, h, stride, q),
            ".bmp" => EncodeBmp24(bgra, w, h, stride),
            ".jpg" or ".jpeg" => EncodeWic(bgra, w, h, stride, isJpeg: true, q),
            _ => EncodeWic(bgra, w, h, stride, isJpeg: false, 100)
        };
    }

    private static byte[] EncodeBmp24(byte* raw, int w, int h, int srcStride)
    {
        int dstRow = (w * 3 + 3) & ~3;
        int imgSz = dstRow * h;
        const int fileHdr = 14;
        int infoHdr = sizeof(Win32.BITMAPINFOHEADER);
        byte[] dst = new byte[fileHdr + infoHdr + imgSz];

        fixed (byte* pDst = dst)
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
                byte* s = raw + (long) (h - 1 - y) * srcStride;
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

    // --- Direct Windows WIC COM (PNG & JPEG): zero 16MB CachedBitmap copy, deterministic COM Release() ---
    private static readonly Guid CLSID_WICImagingFactory = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
    private static readonly Guid IID_IWICImagingFactory = new("EC5EC8A9-C395-4314-9C77-54D7A935FF70");
    private static readonly Guid GUID_ContainerFormatPng = new("1B7CFAF4-713F-473C-BBCD-6137425FAEAF");
    private static readonly Guid GUID_ContainerFormatJpeg = new("19E4A5AA-5662-4FC5-A0C0-1758028E1057");
    private static readonly Guid GUID_WICPixelFormat24bppBGR = new("6FDDC324-4E03-4BFE-B185-3D77768DC90C");

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPBAG2
    {
        public uint dwType;
        public ushort vt, cfType;
        public uint dwHint;
        public IntPtr pstrName;
        public Guid clsid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VARIANT_R4
    {
        public ushort vt, r1, r2, r3;
        public float fltVal;
        public uint pad;
        public ulong pad2;
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, in Guid riid, out IntPtr ppv);
    [DllImport("ole32.dll")] private static extern int CreateStreamOnHGlobal(IntPtr hGlobal, bool fDeleteOnRelease, out IntPtr ppstm);
    [DllImport("ole32.dll")] private static extern int GetHGlobalFromStream(IntPtr pstm, out IntPtr phglobal);

    private static void ComRelease(ref IntPtr p)
    {
        if (p != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>) (*(IntPtr**) p)[2])(p);
            p = IntPtr.Zero;
        }
    }

    private static byte[] EncodeWic(byte* bgra, int w, int h, int stride, bool isJpeg, int quality)
    {
        // ThreadPool threads may not have COM initialized yet; ignore RPC_E_CHANGED_MODE if already STA
        _ = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);

        IntPtr factory = IntPtr.Zero, stream = IntPtr.Zero, encoder = IntPtr.Zero, frame = IntPtr.Zero, props = IntPtr.Zero;
        try
        {
            int hr = CoCreateInstance(CLSID_WICImagingFactory, IntPtr.Zero, 1, IID_IWICImagingFactory, out factory);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = CreateStreamOnHGlobal(IntPtr.Zero, true, out stream);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            Guid container = isJpeg ? GUID_ContainerFormatJpeg : GUID_ContainerFormatPng;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, IntPtr*, int>) (*(IntPtr**) factory)[8])(factory, &container, null, &encoder);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>) (*(IntPtr**) encoder)[3])(encoder, stream, 2 /* NoCache */);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, IntPtr*, int>) (*(IntPtr**) encoder)[10])(encoder, &frame, &props);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            if (isJpeg && props != IntPtr.Zero)
            {
                fixed (char* pName = "ImageQuality")
                {
                    var pb = new PROPBAG2 { pstrName = (IntPtr) pName };
                    var v = new VARIANT_R4 { vt = 4 /* VT_R4 */, fltVal = quality / 100f };
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint, PROPBAG2*, VARIANT_R4*, int>) (*(IntPtr**) props)[4])(props, 1, &pb, &v);
                }
            }

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>) (*(IntPtr**) frame)[3])(frame, props);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>) (*(IntPtr**) frame)[4])(frame, (uint) w, (uint) h);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            Guid fmt = GUID_WICPixelFormat24bppBGR;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>) (*(IntPtr**) frame)[6])(frame, &fmt);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            if (fmt == GUID_WICPixelFormat24bppBGR)
            {
                // Strip-convert BGRA32 -> opaque BGR24 in a tiny ~480KB scratch buffer (smaller PNGs + zero 16MB alloc)
                int bgrStride = (w * 3 + 3) & ~3;
                const int stripH = 64;
                byte* strip = (byte*) NativeMemory.Alloc((nuint) (stripH * bgrStride));
                try
                {
                    for (int y0 = 0; y0 < h; y0 += stripH)
                    {
                        int rows = Math.Min(stripH, h - y0);
                        for (int r = 0; r < rows; r++)
                        {
                            byte* s = bgra + (long) (y0 + r) * stride;
                            byte* d = strip + (long) r * bgrStride;
                            for (int x = 0; x < w; x++)
                            {
                                d[0] = s[0];
                                d[1] = s[1];
                                d[2] = s[2];
                                s += 4;
                                d += 3;
                            }
                        }
                        hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, byte*, int>) (*(IntPtr**) frame)[10])(
                            frame, (uint) rows, (uint) bgrStride, (uint) (rows * bgrStride), strip);
                        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                    }
                }
                finally
                {
                    NativeMemory.Free(strip);
                }
            }
            else
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, byte*, int>) (*(IntPtr**) frame)[10])(
                    frame, (uint) h, (uint) stride, (uint) ((long) h * stride), bgra);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            }

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int>) (*(IntPtr**) frame)[12])(frame);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int>) (*(IntPtr**) encoder)[11])(encoder);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            ulong written = 0;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>) (*(IntPtr**) stream)[5])(stream, 0, 1, &written);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = GetHGlobalFromStream(stream, out IntPtr hGlob);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            IntPtr pData = Win32.GlobalLock(hGlob);
            if (pData == IntPtr.Zero) throw new InvalidOperationException("WIC GlobalLock failed");
            try
            {
                byte[] res = new byte[(int) written];
                Marshal.Copy(pData, res, 0, res.Length);
                return res;
            }
            finally
            {
                Win32.GlobalUnlock(hGlob);
            }
        }
        finally
        {
            ComRelease(ref props);
            ComRelease(ref frame);
            ComRelease(ref encoder);
            ComRelease(ref stream);
            ComRelease(ref factory);
        }
    }

    // --- Direct libwebp.dll (Imazen.WebP.NativeRuntime.win-x64, 364 KB) ---
    private const int WebpEncoderAbi = 0x0210;
    private static IntPtr _webpWriteFn;

    private static IntPtr GetWebpWriteFn()
    {
        if (_webpWriteFn == IntPtr.Zero)
        {
            IntPtr lib = NativeLibrary.Load("libwebp", typeof(Codec).Assembly, null);
            _webpWriteFn = NativeLibrary.GetExport(lib, "WebPMemoryWrite");
        }
        return _webpWriteFn;
    }

    private static byte[] EncodeWebp(byte* bgra, int w, int h, int stride, int quality)
    {
        WebPConfig cfg = default;
        if (WebPConfigInitInternal(&cfg, 0, quality >= 100 ? 75f : quality, WebpEncoderAbi) == 0)
            return EncodeWebpFallback(bgra, w, h, stride, quality);

        if (quality >= 100)
        {
            WebPConfigLosslessPreset(&cfg, 2); // fast true lossless
            cfg.thread_level = 1;
        }
        else
        {
            cfg.lossless = 0;
            cfg.quality = quality;
            cfg.method = 2;
            cfg.thread_level = 1;
        }

        WebPPicture pic = default;
        if (WebPPictureInitInternal(&pic, WebpEncoderAbi) == 0)
            return EncodeWebpFallback(bgra, w, h, stride, quality);

        pic.width = w;
        pic.height = h;
        pic.use_argb = quality >= 100 ? 1 : 0;

        WebPMemoryWriter wrt = default;
        WebPMemoryWriterInit(&wrt);
        try
        {
            if (WebPPictureImportBGRX(&pic, bgra, stride) == 0)
                throw new InvalidOperationException("WebPPictureImportBGRX failed");
            pic.writer = GetWebpWriteFn();
            pic.custom_ptr = &wrt;
            if (WebPEncode(&cfg, &pic) == 0)
                throw new InvalidOperationException($"WebPEncode failed ({pic.error_code})");

            byte[] res = new byte[(int) wrt.size];
            Marshal.Copy(wrt.mem, res, 0, res.Length);
            return res;
        }
        finally
        {
            WebPMemoryWriterClear(&wrt);
            WebPPictureFree(&pic);
        }
    }

    private static byte[] EncodeWebpFallback(byte* bgra, int w, int h, int stride, int quality)
    {
        nuint sz = quality >= 100
            ? WebPEncodeLosslessBGRA(bgra, w, h, stride, out IntPtr ptr)
            : WebPEncodeBGRA(bgra, w, h, stride, quality, out ptr);
        if (sz == 0 || ptr == IntPtr.Zero)
            throw new InvalidOperationException("libwebp simple encode failed");
        try
        {
            byte[] res = new byte[(int) sz];
            Marshal.Copy(ptr, res, 0, res.Length);
            return res;
        }
        finally
        {
            WebPFree(ptr);
        }
    }

    // --- Direct avif.dll (libavif 1.4.2 + libaom v3.14.1, 4.5 MB, zero JXL/LCMS2 bloat) ---
    private static byte[] EncodeAvif(byte* bgra, int w, int h, int stride, int quality)
    {
        bool lossless = quality >= 100;
        int yuvFmt = (lossless || quality >= 90) ? 1 /* YUV444 */ : 3 /* YUV420 */;
        int threads = Math.Clamp(Environment.ProcessorCount, 1, 8);

        AvifImage* img = avifImageCreate((uint) w, (uint) h, 8, yuvFmt);
        if (img == null) throw new InvalidOperationException("avifImageCreate failed");

        AvifEncoderNative* enc = null;
        AvifRWData output = default;
        try
        {
            img->YuvRange = 1; // FULL
            img->ColorPrimaries = 1; // BT.709 / sRGB
            img->TransferCharacteristics = 13; // sRGB
            img->MatrixCoefficients = (ushort) (lossless ? 0 /* Identity GBR */ : 6 /* BT.601 */);

            AvifRgbImage rgb = default;
            avifRGBImageSetDefaults(&rgb, img);
            rgb.Format = 4; // AVIF_RGB_FORMAT_BGRA
            rgb.IgnoreAlpha = 1;
            rgb.MaxThreads = threads;
            rgb.Pixels = bgra;
            rgb.RowBytes = (uint) stride;

            int rc = avifImageRGBToYUV(img, &rgb);
            if (rc != 0) throw new InvalidOperationException($"avifImageRGBToYUV failed ({rc})");

            enc = avifEncoderCreate();
            if (enc == null) throw new InvalidOperationException("avifEncoderCreate failed");
            enc->MaxThreads = threads;
            enc->Speed = 8;
            enc->Quality = lossless ? 100 : quality;
            enc->QualityAlpha = 100;
            enc->AutoTiling = 1;

            rc = avifEncoderWrite(enc, img, &output);
            if (rc != 0) throw new InvalidOperationException($"avifEncoderWrite failed ({rc})");

            byte[] res = new byte[(int) output.Size];
            Marshal.Copy((IntPtr) output.Data, res, 0, res.Length);
            return res;
        }
        finally
        {
            avifRWDataFree(&output);
            if (enc != null) avifEncoderDestroy(enc);
            avifImageDestroy(img);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WebPConfig
    {
        public int lossless; public float quality; public int method; public int image_hint;
        public int target_size; public float target_PSNR; public int segments; public int sns_strength;
        public int filter_strength; public int filter_sharpness; public int filter_type; public int autofilter;
        public int alpha_compression; public int alpha_filtering; public int alpha_quality; public int pass;
        public int show_compressed; public int preprocessing; public int partitions; public int partition_limit;
        public int emulate_jpeg_size; public int thread_level; public int low_memory; public int near_lossless;
        public int exact; public int use_delta_palette; public int use_sharp_yuv; public int qmin; public int qmax;
        private fixed uint _pad[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WebPPicture
    {
        public int use_argb; public int colorspace; public int width; public int height;
        public byte* y; public byte* u; public byte* v;
        public int y_stride; public int uv_stride; public byte* a; public int a_stride;
        private fixed uint _pad1[2];
        public uint* argb; public int argb_stride;
        private fixed uint _pad2[3];
        public IntPtr writer; public void* custom_ptr;
        public int extra_info_type; public byte* extra_info; public void* stats; public int error_code;
        public IntPtr progress_hook; public void* user_data;
        private fixed uint _pad3[3];
        private byte* _pad4; private byte* _pad5;
        private fixed uint _pad6[8];
        private void* _mem; private void* _memArgb; private void* _pad7a; private void* _pad7b;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WebPMemoryWriter { public IntPtr mem; public nuint size; public nuint max_size; public uint pad0; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AvifRWData { public byte* Data; public nuint Size; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AvifImage
    {
        public uint Width, Height, Depth;
        public int YuvFormat, YuvRange, YuvChromaSamplePosition;
        public byte* YuvPlaneY, YuvPlaneU, YuvPlaneV;
        public fixed uint YuvRowBytes[3];
        public int ImageOwnsYuvPlanes;
        public byte* AlphaPlane; public uint AlphaRowBytes; public int ImageOwnsAlphaPlane, AlphaPremultiplied;
        public AvifRWData Icc;
        public ushort ColorPrimaries, TransferCharacteristics, MatrixCoefficients, MaxCll, MaxPall;
        public uint TransformFlags, PaspHSpacing, PaspVSpacing;
        public fixed uint Clap[8];
        public byte IrotAngle, ImirAxis;
        public AvifRWData Exif, Xmp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AvifRgbImage
    {
        public uint Width, Height, Depth;
        public int Format, ChromaUpsampling, ChromaDownsampling, AvoidLibYuv, IgnoreAlpha, AlphaPremultiplied, IsFloat, MaxThreads;
        public byte* Pixels; public uint RowBytes;
        private fixed byte _reserved[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AvifEncoderNative
    {
        public int CodecChoice, MaxThreads, Speed, KeyframeInterval;
        public ulong Timescale;
        public int RepetitionCount; public uint ExtraLayerCount;
        public int Quality, QualityAlpha, MinQuantizer, MaxQuantizer, MinQuantizerAlpha, MaxQuantizerAlpha;
        public int TileRowsLog2, TileColsLog2, AutoTiling;
        public int ScalingHN, ScalingHD, ScalingVN, ScalingVD;
        public nuint ColorObuSize, AlphaObuSize;
        private fixed byte Diagnostics[256];
        public void* Data, CodecSpecificOptions;
    }

    [DllImport("libwebp")] private static extern int WebPConfigInitInternal(WebPConfig* cfg, int preset, float quality, int ver);
    [DllImport("libwebp")] private static extern int WebPConfigLosslessPreset(WebPConfig* cfg, int level);
    [DllImport("libwebp")] private static extern int WebPPictureInitInternal(WebPPicture* pic, int ver);
    [DllImport("libwebp")] private static extern int WebPPictureImportBGRX(WebPPicture* pic, byte* bgrx, int stride);
    [DllImport("libwebp")] private static extern int WebPEncode(WebPConfig* cfg, WebPPicture* pic);
    [DllImport("libwebp")] private static extern void WebPPictureFree(WebPPicture* pic);
    [DllImport("libwebp")] private static extern void WebPMemoryWriterInit(WebPMemoryWriter* writer);
    [DllImport("libwebp")] private static extern void WebPMemoryWriterClear(WebPMemoryWriter* writer);
    [DllImport("libwebp")] private static extern nuint WebPEncodeBGRA(byte* bgra, int width, int height, int stride, float qualityFactor, out IntPtr output);
    [DllImport("libwebp")] private static extern nuint WebPEncodeLosslessBGRA(byte* bgra, int width, int height, int stride, out IntPtr output);
    [DllImport("libwebp")] private static extern void WebPFree(IntPtr ptr);

    [DllImport("avif")] private static extern AvifImage* avifImageCreate(uint width, uint height, uint depth, int yuvFormat);
    [DllImport("avif")] private static extern void avifImageDestroy(AvifImage* image);
    [DllImport("avif")] private static extern void avifRGBImageSetDefaults(AvifRgbImage* rgb, AvifImage* image);
    [DllImport("avif")] private static extern int avifImageRGBToYUV(AvifImage* image, AvifRgbImage* rgb);
    [DllImport("avif")] private static extern AvifEncoderNative* avifEncoderCreate();
    [DllImport("avif")] private static extern void avifEncoderDestroy(AvifEncoderNative* encoder);
    [DllImport("avif")] private static extern int avifEncoderWrite(AvifEncoderNative* encoder, AvifImage* image, AvifRWData* output);
    [DllImport("avif")] private static extern void avifRWDataFree(AvifRWData* raw);
}
