using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenSlop;

public sealed unsafe partial class Shot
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
}
