using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenSlop.Config;
using ScreenSlop.Native;

namespace ScreenSlop.Capture;

public sealed unsafe partial class Shot
{
	internal readonly record struct DirectGrab(
		RawBuf Raw, int W, int H, int Stride, PxRect GlobalRc, NameFmt.CaptureMeta Meta,
		RawBuf? HdrRaw = null, int HdrStride = 0, float HdrSdrWhite = 1.0f);

	public int Vx { get; private set; }
	public int Vy { get; private set; }
	internal void SetGlobalOrigin(int vx, int vy) { Vx = vx; Vy = vy; }
	public int W { get; private set; }
	public int H { get; private set; }
	public int PixelStride { get; private set; }
	public IntPtr PixelData { get; private set; }
	public byte* PixelPtr => (byte*) PixelData;
	internal RawBuf? HdrRaw { get; private set; }
	internal int HdrStride { get; private set; }
	internal float HdrSdrWhite { get; private set; } = 1.0f;
	internal bool HasHdr => HdrRaw != null && HdrRaw.Handle != IntPtr.Zero;
	public BitmapSource Bmp { get; private set; } = null!;
	public IntPtr MemDc => _buf?.Mdc ?? IntPtr.Zero;
	public List<MonInfo> Mons { get; private set; } = new();
	public List<SnapWin> SnapWins { get; private set; } = new();
	public string ActiveTitle { get; private set; } = "";
	public string ActiveProcess { get; private set; } = "";

	public NameFmt.CaptureMeta BuildMeta(int width, int height, PxRect? localBox = null, IntPtr hintHwnd = default)
	{
		string capTitle = "";
		string capProc = "";
		if (localBox is { Empty: false } box)
		{
			IntPtr h = ResolveWinForBox(box, hintHwnd);
			if (h != IntPtr.Zero)
				(capTitle, capProc) = Win32.ReadWindowMeta(h);
		}
		return new NameFmt.CaptureMeta(width, height, ActiveTitle, ActiveProcess, capTitle, capProc);
	}

	public Color PixelAt(int x, int y)
	{
		if (PixelData == IntPtr.Zero) return Colors.Black;
		x = Math.Clamp(x, 0, W - 1);
		y = Math.Clamp(y, 0, H - 1);
		byte* p = PixelPtr + (long) y * PixelStride + (x << 2);
		return Color.FromArgb(255, p[2], p[1], p[0]);
	}

	public (int X, int Y) CursorPx()
	{
		Win32.GetCursorPos(out var p);
		return (Math.Clamp(p.X - Vx, 0, W - 1), Math.Clamp(p.Y - Vy, 0, H - 1));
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
			if (HasHdr)
			{
				byte* dstHdr = HdrRaw!.Ptr + (long) dstLocal.Y * HdrStride + (long) dstLocal.X * 8;
				HdrColor.SdrBgraToFp16(pPatch, cw, ch, srcStride, dstHdr, HdrStride, HdrSdrWhite);
			}
		}
		RebindInteropBitmap();
	}

	internal void AttachOwnedHdr(RawBuf? hdrRaw, int hdrStride, float sdrWhite)
	{
		HdrRaw?.Dispose();
		HdrRaw = hdrRaw;
		HdrStride = hdrRaw != null ? hdrStride : 0;
		HdrSdrWhite = sdrWhite > 0.0f ? sdrWhite : 1.0f;
	}

	internal RawBuf? CropHdrCopy(PxRect rc, out int outStride)
	{
		outStride = 0;
		if (!HasHdr) return null;
		rc = rc.Clamp(W, H);
		int cw = Math.Max(1, rc.W), ch = Math.Max(1, rc.H);
		outStride = cw * 8;
		long bytes = (long) ch * outStride;
		if (bytes <= 0 || bytes > int.MaxValue) return null;

		var dst = RawBuf.Rent((int) bytes);
		byte* srcBase = HdrRaw!.Ptr;
		int srcStride = HdrStride;
		byte* dstBase = dst.Ptr;
		for (int y = 0; y < ch; y++)
		{
			byte* s = srcBase + (long) (rc.Y + y) * srcStride + (long) rc.X * 8;
			byte* d = dstBase + (long) y * outStride;
			Buffer.MemoryCopy(s, d, outStride, outStride);
		}
		return dst;
	}

	public static Shot FromStandaloneBgra(byte[] bgra, int w, int h, int globalX, int globalY, double monScale, IntPtr hMon, string activeTitle = "", string activeProcess = "")
	{
		fixed (byte* pSrc = bgra)
			return FromStandalonePtr(pSrc, w, h, w * 4, globalX, globalY, monScale, hMon, activeTitle, activeProcess);
	}

	internal static Shot FromStandalonePtr(
		byte* srcPtr, int w, int h, int srcStride,
		int globalX, int globalY, double monScale, IntPtr hMon,
		string activeTitle = "", string activeProcess = "",
		RawBuf? ownedHdr = null, int hdrStride = 0, float hdrSdrWhite = 1.0f)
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
			HdrRaw = ownedHdr,
			HdrStride = ownedHdr != null ? hdrStride : 0,
			HdrSdrWhite = hdrSdrWhite > 0.0f ? hdrSdrWhite : 1.0f,
			Bmp = mem.Bmp,
			Mons = [new MonInfo(hMon, new PxRect(0, 0, w, h), monScale > 0 ? monScale : 1.0)],
			SnapWins = [],
			ActiveTitle = activeTitle,
			ActiveProcess = activeProcess
		};
	}

	private static bool CaptureHdrRegions(
		int capX, int capY, int capW, int capH,
		byte* dstBgra, int bgraStride,
		bool keepHdr,
		out RawBuf? hdrBuf, out int hdrStride, out float refSdrWhite,
		out bool cursorAlreadyBaked)
	{
		hdrBuf = null;
		hdrStride = 0;
		refSdrWhite = 1.0f;
		cursorAlreadyBaked = false;

		var mons = HdrDisplay.QueryMonitors();
		var capRc = new PxRect(capX, capY, capW, capH);
		bool anyHdr = false, hadSdr = false;
		foreach (var m in mons)
		{
			var mr = new PxRect(m.Bounds.Left, m.Bounds.Top, m.Bounds.W, m.Bounds.H);
			if (mr.Intersect(capRc).Empty) continue;
			if (m.IsHdr)
			{
				if (!anyHdr) refSdrWhite = m.SdrWhiteScRgb;
				anyHdr = true;
			}
			else
			{
				hadSdr = true;
			}
		}
		if (!anyHdr) return false;

		if (keepHdr)
		{
			long hdrBytes = (long) capH * capW * 8;
			if (hdrBytes > 0 && hdrBytes <= int.MaxValue)
			{
				hdrStride = capW * 8;
				hdrBuf = RawBuf.Rent((int) hdrBytes);
				if (hadSdr)
					HdrColor.SdrBgraToFp16(dstBgra, capW, capH, bgraStride, hdrBuf.Ptr, hdrStride, refSdrWhite);
			}
		}

		IntPtr cursorMon = IntPtr.Zero;
		if (Win32.GetCursorPos(out var curPt))
			cursorMon = Win32.MonitorFromPoint(curPt, Win32.MONITOR_DEFAULTTONEAREST);

		bool capturedAny = false;
		foreach (var m in mons)
		{
			if (!m.IsHdr) continue;
			var mr = new PxRect(m.Bounds.Left, m.Bounds.Top, m.Bounds.W, m.Bounds.H);
			var inter = mr.Intersect(capRc);
			if (inter.Empty) continue;

			int subX = inter.X - m.Bounds.Left;
			int subY = inter.Y - m.Bounds.Top;
			int dstX = inter.X - capX;
			int dstY = inter.Y - capY;
			byte* dstBgraSub = dstBgra + (long) dstY * bgraStride + (dstX << 2);

			if (hdrBuf != null)
			{
				byte* dstFp16Sub = hdrBuf.Ptr + (long) dstY * hdrStride + (long) dstX * 8;
				if (HdrDisplay.TryCaptureMonitorFp16(m.DeviceName, subX, subY, inter.W, inter.H, dstFp16Sub, hdrStride, out float maxNits, out bool cursorBaked))
				{
					HdrColor.ToneMapFp16ToBgra(dstFp16Sub, inter.W, inter.H, hdrStride, dstBgraSub, bgraStride, m.SdrWhiteScRgb, maxNits);
					capturedAny = true;
					if (cursorBaked && m.HMon == cursorMon)
						cursorAlreadyBaked = true;
				}
				else
				{
					HdrColor.SdrBgraToFp16(dstBgraSub, inter.W, inter.H, bgraStride, dstFp16Sub, hdrStride, m.SdrWhiteScRgb);
				}
			}
			else
			{
				int tmpStride = inter.W * 8;
				using var tmpFp16 = RawBuf.Rent(inter.H * tmpStride);
				if (HdrDisplay.TryCaptureMonitorFp16(m.DeviceName, subX, subY, inter.W, inter.H, tmpFp16.Ptr, tmpStride, out float maxNits, out bool cursorBaked))
				{
					HdrColor.ToneMapFp16ToBgra(tmpFp16.Ptr, inter.W, inter.H, tmpStride, dstBgraSub, bgraStride, m.SdrWhiteScRgb, maxNits);
					capturedAny = true;
					if (cursorBaked && m.HMon == cursorMon)
						cursorAlreadyBaked = true;
				}
			}
		}

		if (!capturedAny && hdrBuf != null)
		{
			hdrBuf.Dispose();
			hdrBuf = null;
			hdrStride = 0;
		}
		return capturedAny;
	}

	internal static DirectGrab GrabDirect(int mode, bool fullAllMonitors, IntPtr ignoreHwnd, PxRect? activeOverlayLocalBox, bool includeCursor = false)
	{
		PxRect globalRc = ResolveDirectGlobalRect(mode, fullAllMonitors, ignoreHwnd, activeOverlayLocalBox, out IntPtr activeHwnd);
		var (winTitle, winProc) = Win32.ReadWindowMeta(ResolveActiveDesktopHwnd(ignoreHwnd));
		var (capTitle, capProc) = activeHwnd != IntPtr.Zero ? Win32.ReadWindowMeta(activeHwnd) : ("", "");
		int w = Math.Max(1, globalRc.W);
		int h = Math.Max(1, globalRc.H);
		int stride = w * 4;
		int rawBytes = h * stride;

		if (_fastDib == null || _fastDib.W < w || _fastDib.H < h || _fastDib.Mdc == IntPtr.Zero)
		{
			int allocW = Math.Max(w, _fastDib?.W ?? 0);
			int allocH = Math.Max(h, _fastDib?.H ?? 0);
			_fastDib?.Dispose();
			_fastDib = new GdiDib(allocW, allocH);
		}

		var dib = _fastDib;
		IntPtr sdc = Win32.GetDC(IntPtr.Zero);
		Win32.BitBlt(dib.Mdc, 0, 0, w, h, sdc, globalRc.X, globalRc.Y, Win32.SRCCOPY | Win32.CAPTUREBLT);
		Win32.ReleaseDC(IntPtr.Zero, sdc);
		Win32.GdiFlush();

		bool keepHdr = App.TryInst?.Config.UseHdrSave ?? false;
		CaptureHdrRegions(globalRc.X, globalRc.Y, w, h, (byte*) dib.Bits, dib.W * 4, keepHdr,
			out RawBuf? hdrBuf, out int hdrStride, out float hdrSdrWhite, out bool cursorAlreadyBaked);

		if (includeCursor && !cursorAlreadyBaked)
		{
			DrawCursorOnDc(dib.Mdc, globalRc.X, globalRc.Y, w, h);
			if (hdrBuf != null)
				HdrColor.BlendCursorOntoFp16(hdrBuf.Ptr, hdrStride, globalRc.X, globalRc.Y, w, h, hdrSdrWhite);
		}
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

		var meta = new NameFmt.CaptureMeta(w, h, winTitle, winProc, capTitle, capProc);
		return new DirectGrab(raw, w, h, stride, globalRc, meta, hdrBuf, hdrStride, hdrSdrWhite);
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
		Win32.GdiFlush();

		bool keepHdr = App.TryInst?.Config.UseHdrSave ?? false;
		CaptureHdrRegions(vx, vy, vw, vh, (byte*) fb.Bits, fb.Stride, keepHdr,
			out RawBuf? hdrBuf, out int hdrStride, out float hdrSdrWhite, out bool cursorAlreadyBaked);

		// Draw cursor onto GDI DIB BEFORE in-place 64-bit alpha clamp so XOR cursors never punch 0x00 alpha holes
		if (includeCursor && !cursorAlreadyBaked)
		{
			DrawCursorOnDc(fb.Mdc, vx, vy, vw, vh);
			if (hdrBuf != null)
				HdrColor.BlendCursorOntoFp16(hdrBuf.Ptr, hdrStride, vx, vy, vw, vh, hdrSdrWhite);
		}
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

		var sbFg = new System.Text.StringBuilder(64);
		IntPtr fg = Win32.GetForegroundWindow();
		if (fg == IntPtr.Zero || (excludeSnapHwnds != null && excludeSnapHwnds.Contains(fg)) || !IsEligibleDesktopWindow(fg, sbFg))
		{
			fg = IntPtr.Zero;
			for (int i = 0; i < wins.Count; i++)
			{
				IntPtr wh = wins[i].Hwnd;
				if (wh == IntPtr.Zero) continue;
				sbFg.Clear();
				Win32.GetClassName(wh, sbFg, sbFg.Capacity);
				if (IsTaskbarClass(sbFg.ToString())) continue;
				fg = wh;
				break;
			}
		}
		var (actTitle, actProc) = Win32.ReadWindowMeta(fg);

		return new Shot
		{
			_buf = fb,
			Vx = vx, Vy = vy, W = vw, H = vh,
			PixelStride = fb.Stride,
			PixelData = fb.Bits,
			HdrRaw = hdrBuf,
			HdrStride = hdrStride,
			HdrSdrWhite = hdrSdrWhite,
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
}
