using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using ScreenSlop.Native;

namespace ScreenSlop.Capture;

internal static unsafe class HdrColor
{
	private const float PqM1 = 2610.0f / 16384.0f;
	private const float PqM2 = (2523.0f / 4096.0f) * 128.0f;
	private const float PqC1 = 3424.0f / 4096.0f;
	private const float PqC2 = (2413.0f / 4096.0f) * 32.0f;
	private const float PqC3 = (2392.0f / 4096.0f) * 32.0f;
	private const float InvPqM1 = 1.0f / PqM1;
	private const float InvPqM2 = 1.0f / PqM2;

	private const int SrgbLutSize = 4096;
	private static readonly byte[] LinToSrgb8Lut = BuildLinToSrgb8Lut();
	private static readonly float[] Srgb8ToLinLut = BuildSrgb8ToLinLut();

	private static byte[] BuildLinToSrgb8Lut()
	{
		var lut = new byte[SrgbLutSize + 1];
		for (int i = 0; i <= SrgbLutSize; i++)
		{
			float x = i / (float) SrgbLutSize;
			float s = x <= 0.0031308f ? x * 12.92f : 1.055f * MathF.Pow(x, 1.0f / 2.4f) - 0.055f;
			lut[i] = (byte) Math.Clamp((int) (s * 255.0f + 0.5f), 0, 255);
		}
		return lut;
	}

	private static float[] BuildSrgb8ToLinLut()
	{
		var lut = new float[256];
		for (int i = 0; i < 256; i++)
		{
			float s = i / 255.0f;
			lut[i] = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
		}
		return lut;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static byte LinToSrgb8(float x)
	{
		if (x <= 0.0f) return 0;
		if (x >= 1.0f) return 255;
		return LinToSrgb8Lut[(int) (x * SrgbLutSize + 0.5f)];
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static float Srgb8ToLin(byte v) => Srgb8ToLinLut[v];

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static float SrgbFloatToLin(float s)
		=> s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static float PqOetf(float nitsNorm)
	{
		if (nitsNorm <= 0.0f) return 0.0f;
		if (nitsNorm >= 1.0f) return 1.0f;
		float lm1 = MathF.Pow(nitsNorm, PqM1);
		return MathF.Pow((PqC1 + PqC2 * lm1) / (1.0f + PqC3 * lm1), PqM2);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static float PqEotf(float e)
	{
		if (e <= 0.0f) return 0.0f;
		if (e >= 1.0f) return 1.0f;
		float em2 = MathF.Pow(e, InvPqM2);
		float num = MathF.Max(em2 - PqC1, 0.0f);
		float den = MathF.Max(PqC2 - PqC3 * em2, 1e-6f);
		return MathF.Pow(num / den, InvPqM1);
	}

	// Fast sampled scan to detect whether the FP16 buffer actually contains highlights brighter than SDR white
	private static float EstimatePeakScRgb(byte* fp16, int w, int h, int fp16Stride)
	{
		int stepX = Math.Max(1, w / 240);
		int stepY = Math.Max(1, h / 135);
		float peak = 0.0f;
		for (int y = 0; y < h; y += stepY)
		{
			Half* row = (Half*) (fp16 + (long) y * fp16Stride);
			for (int x = 0; x < w; x += stepX)
			{
				int o = x << 2;
				float r = (float) row[o];
				float g = (float) row[o + 1];
				float b = (float) row[o + 2];
				float m = MathF.Max(r, MathF.Max(g, b));
				if (float.IsFinite(m) && m > peak)
					peak = m;
			}
		}
		return peak;
	}

	// Tone-map scRGB FP16 (1.0 = 80 nits, Rec.709) to 8-bit sRGB BGRA32.
	// SDR content (<= sdrWhite) stays 1:1 when no HDR highlights exceed SDR white; highlights above SDR white roll off via BT.2390 EETF.
	public static void ToneMapFp16ToBgra(
		byte* fp16, int w, int h, int fp16Stride,
		byte* dstBgra, int dstStride,
		float sdrWhiteScRgb, float maxDisplayNits)
	{
		float wSc = Math.Clamp(sdrWhiteScRgb, 1.0f, 8.0f);
		float invW = 1.0f / wSc;
		float sdrNits = wSc * 80.0f;

		float samplePeakSc = EstimatePeakScRgb(fp16, w, h, fp16Stride);
		bool hasHdrPeak = samplePeakSc > wSc * 1.02f;

		if (!hasHdrPeak)
		{
			Parallel.For(0, h, y =>
			{
				Half* s = (Half*) (fp16 + (long) y * fp16Stride);
				uint* d = (uint*) (dstBgra + (long) y * dstStride);
				for (int x = 0; x < w; x++)
				{
					int o = x << 2;
					float r = (float) s[o] * invW;
					float g = (float) s[o + 1] * invW;
					float b = (float) s[o + 2] * invW;
					uint ir = LinToSrgb8(r);
					uint ig = LinToSrgb8(g);
					uint ib = LinToSrgb8(b);
					d[x] = 0xFF000000u | (ir << 16) | (ig << 8) | ib;
				}
			});
			return;
		}

		float peakNits = Math.Clamp(MathF.Max(samplePeakSc * 80.0f, sdrNits * 1.15f), sdrNits * 1.15f, MathF.Max(maxDisplayNits, 1000.0f));
		float eMax = PqOetf(peakNits / 10000.0f);
		float eTgt = PqOetf(sdrNits / 10000.0f);
		float invEMax = 1.0f / MathF.Max(eMax, 1e-5f);
		float maxLum = Math.Clamp(eTgt * invEMax, 0.05f, 0.999f);
		float ks = Math.Clamp(1.5f * maxLum - 0.5f, 0.0f, maxLum);
		float oneMinusKs = MathF.Max(1.0f - ks, 1e-5f);
		float invOneMinusKs = 1.0f / oneMinusKs;
		float ksNits = PqEotf(ks * eMax) * 10000.0f;
		float ksSc = ksNits / 80.0f;

		// Precompute 1024-entry LUT over normalized PQ [ks..1.0] -> target linear scale so 4K ToneMap runs in ~4ms
		const int EetfLutN = 1024;
		float[] eetfOutSc = new float[EetfLutN + 1];
		for (int i = 0; i <= EetfLutN; i++)
		{
			float t = i / (float) EetfLutN;
			float t2 = t * t;
			float t3 = t2 * t;
			float eOutNorm = (2.0f * t3 - 3.0f * t2 + 1.0f) * ks
				+ (t3 - 2.0f * t2 + t) * oneMinusKs
				+ (-2.0f * t3 + 3.0f * t2) * maxLum;
			float nitsOut = PqEotf(eOutNorm * eMax) * 10000.0f;
			eetfOutSc[i] = nitsOut / 80.0f;
		}

		Parallel.For(0, h, y =>
		{
			Half* s = (Half*) (fp16 + (long) y * fp16Stride);
			uint* d = (uint*) (dstBgra + (long) y * dstStride);
			for (int x = 0; x < w; x++)
			{
				int o = x << 2;
				float r = MathF.Max(0.0f, (float) s[o]);
				float g = MathF.Max(0.0f, (float) s[o + 1]);
				float b = MathF.Max(0.0f, (float) s[o + 2]);
				float m = MathF.Max(r, MathF.Max(g, b));

				if (m <= ksSc)
				{
					uint ir = LinToSrgb8(r * invW);
					uint ig = LinToSrgb8(g * invW);
					uint ib = LinToSrgb8(b * invW);
					d[x] = 0xFF000000u | (ir << 16) | (ig << 8) | ib;
					continue;
				}

				float eNorm = PqOetf((m * 80.0f) / 10000.0f) * invEMax;
				float t = Math.Clamp((eNorm - ks) * invOneMinusKs, 0.0f, 1.0f);
				float idxF = t * EetfLutN;
				int idx0 = (int) idxF;
				int idx1 = Math.Min(EetfLutN, idx0 + 1);
				float frac = idxF - idx0;
				float mOutSc = eetfOutSc[idx0] + (eetfOutSc[idx1] - eetfOutSc[idx0]) * frac;
				float scale = (mOutSc / MathF.Max(m, 1e-6f)) * invW;

				uint hr = LinToSrgb8(r * scale);
				uint hg = LinToSrgb8(g * scale);
				uint hb = LinToSrgb8(b * scale);
				d[x] = 0xFF000000u | (hr << 16) | (hg << 8) | hb;
			}
		});
	}

	// Convert SDR 8-bit sRGB BGRA32 region into linear scRGB FP16 scaled by sdrWhiteScRgb (for mixed SDR+HDR captures)
	public static void SdrBgraToFp16(
		byte* srcBgra, int w, int h, int srcStride,
		byte* dstFp16, int dstStride,
		float sdrWhiteScRgb)
	{
		float wSc = Math.Clamp(sdrWhiteScRgb, 1.0f, 8.0f);
		Half one = (Half) 1.0f;

		// Precompute Half lookup for 0..255 * wSc
		var lut = new Half[256];
		for (int i = 0; i < 256; i++)
			lut[i] = (Half) (Srgb8ToLinLut[i] * wSc);

		Parallel.For(0, h, y =>
		{
			byte* s = srcBgra + (long) y * srcStride;
			Half* d = (Half*) (dstFp16 + (long) y * dstStride);
			for (int x = 0; x < w; x++)
			{
				int so = x << 2;
				int doff = x << 2;
				d[doff] = lut[s[so + 2]];
				d[doff + 1] = lut[s[so + 1]];
				d[doff + 2] = lut[s[so]];
				d[doff + 3] = one;
			}
		});
	}

	// Alpha-composite a premultiplied Pbgra32 SDR overlay (annotations) onto FP16 scRGB in linear light
	public static void BlendPbgraOverlayOntoFp16(
		byte* overlayPbgra, int ovStride,
		byte* dstFp16, int dstStride,
		int w, int h,
		float sdrWhiteScRgb)
	{
		float wSc = Math.Clamp(sdrWhiteScRgb, 1.0f, 8.0f);
		Half one = (Half) 1.0f;

		Parallel.For(0, h, y =>
		{
			byte* s = overlayPbgra + (long) y * ovStride;
			Half* d = (Half*) (dstFp16 + (long) y * dstStride);
			for (int x = 0; x < w; x++)
			{
				int so = x << 2;
				byte a = s[so + 3];
				if (a == 0) continue;

				int doff = x << 2;
				if (a == 255)
				{
					d[doff] = (Half) (Srgb8ToLinLut[s[so + 2]] * wSc);
					d[doff + 1] = (Half) (Srgb8ToLinLut[s[so + 1]] * wSc);
					d[doff + 2] = (Half) (Srgb8ToLinLut[s[so]] * wSc);
					d[doff + 3] = one;
					continue;
				}

				float af = a / 255.0f;
				float invA = 1.0f / a;
				float sr = SrgbFloatToLin(Math.Clamp(s[so + 2] * invA, 0.0f, 1.0f)) * wSc;
				float sg = SrgbFloatToLin(Math.Clamp(s[so + 1] * invA, 0.0f, 1.0f)) * wSc;
				float sb = SrgbFloatToLin(Math.Clamp(s[so] * invA, 0.0f, 1.0f)) * wSc;

				float invAf = 1.0f - af;
				d[doff] = (Half) (sr * af + (float) d[doff] * invAf);
				d[doff + 1] = (Half) (sg * af + (float) d[doff + 1] * invAf);
				d[doff + 2] = (Half) (sb * af + (float) d[doff + 2] * invAf);
				d[doff + 3] = one;
			}
		});
	}

	// Render live cursor via black+white dual-matte DIBs and blend onto FP16 scRGB (handles alpha + XOR cursors)
	public static void BlendCursorOntoFp16(
		byte* dstFp16, int dstStride,
		int originX, int originY, int w, int h,
		float sdrWhiteScRgb)
	{
		if (dstFp16 == null || w <= 0 || h <= 0) return;

		var ci = new Win32.CURSORINFO { cbSize = Marshal.SizeOf<Win32.CURSORINFO>() };
		if (!Win32.GetCursorInfo(ref ci)) return;
		if ((ci.flags & Win32.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;

		IntPtr hIcon = Win32.CopyIcon(ci.hCursor);
		bool ownsCopy = hIcon != IntPtr.Zero && hIcon != ci.hCursor;
		if (hIcon == IntPtr.Zero) hIcon = ci.hCursor;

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
			IntPtr hMon = Win32.MonitorFromPoint(ci.ptScreenPos, Win32.MONITOR_DEFAULTTONEAREST);
			if (hMon != IntPtr.Zero && Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint monDpi, out _) == 0 && monDpi > 0)
			{
				int sysCx = Win32.GetSystemMetrics(Win32.SM_CXCURSOR);
				int monCx = Win32.GetSystemMetricsForDpi(Win32.SM_CXCURSOR, monDpi);
				if (sysCx > 0 && monCx > 0 && monCx != sysCx && bmpW != monCx)
					scale = (double) monCx / sysCx;
			}

			int drawW = Math.Clamp((int) Math.Round(bmpW * scale), 1, 256);
			int drawH = Math.Clamp((int) Math.Round(bmpH * scale), 1, 256);
			int hotX = ii.fIcon ? 0 : (int) Math.Round(ii.xHotspot * scale);
			int hotY = ii.fIcon ? 0 : (int) Math.Round(ii.yHotspot * scale);

			int drawX = ci.ptScreenPos.X - originX - hotX;
			int drawY = ci.ptScreenPos.Y - originY - hotY;
			if (drawX + drawW <= 0 || drawY + drawH <= 0 || drawX >= w || drawY >= h)
				return;

			using var blackDib = new GdiDib(drawW, drawH);
			using var whiteDib = new GdiDib(drawW, drawH);
			new Span<uint>((void*) blackDib.Bits, drawW * drawH).Clear();
			new Span<uint>((void*) whiteDib.Bits, drawW * drawH).Fill(0x00FFFFFFu);

			Win32.DrawIconEx(blackDib.Mdc, 0, 0, hIcon, drawW, drawH, 0, IntPtr.Zero, Win32.DI_NORMAL);
			Win32.DrawIconEx(whiteDib.Mdc, 0, 0, hIcon, drawW, drawH, 0, IntPtr.Zero, Win32.DI_NORMAL);
			Win32.GdiFlush();

			uint* blk = (uint*) blackDib.Bits;
			uint* wht = (uint*) whiteDib.Bits;
			float wSc = Math.Clamp(sdrWhiteScRgb, 1.0f, 8.0f);
			Half one = (Half) 1.0f;

			int y0 = Math.Max(0, -drawY);
			int y1 = Math.Min(drawH, h - drawY);
			int x0 = Math.Max(0, -drawX);
			int x1 = Math.Min(drawW, w - drawX);

			for (int cy = y0; cy < y1; cy++)
			{
				Half* dRow = (Half*) (dstFp16 + (long) (drawY + cy) * dstStride);
				for (int cx = x0; cx < x1; cx++)
				{
					int idx = cy * drawW + cx;
					uint bp = blk[idx] & 0x00FFFFFFu;
					uint wp = wht[idx] & 0x00FFFFFFu;
					if (bp == 0 && wp == 0x00FFFFFFu) continue;

					int doff = (drawX + cx) << 2;
					if (bp == 0x00FFFFFFu && wp == 0)
					{
						// Monochrome XOR cursor (e.g. I-beam)
						dRow[doff] = (Half) MathF.Max(0.0f, wSc - (float) dRow[doff]);
						dRow[doff + 1] = (Half) MathF.Max(0.0f, wSc - (float) dRow[doff + 1]);
						dRow[doff + 2] = (Half) MathF.Max(0.0f, wSc - (float) dRow[doff + 2]);
						dRow[doff + 3] = one;
						continue;
					}

					int br = (int) ((bp >> 16) & 0xFF), bg = (int) ((bp >> 8) & 0xFF), bb = (int) (bp & 0xFF);
					int wr = (int) ((wp >> 16) & 0xFF), wg = (int) ((wp >> 8) & 0xFF), wb = (int) (wp & 0xFF);
					int diff = Math.Clamp(((wr - br) + (wg - bg) + (wb - bb) + 1) / 3, 0, 255);
					float af = (255 - diff) / 255.0f;
					if (af <= 0.002f) continue;

					float invAf = 1.0f - af;
					float sr = SrgbFloatToLin(Math.Clamp((br / 255.0f) / af, 0.0f, 1.0f)) * wSc;
					float sg = SrgbFloatToLin(Math.Clamp((bg / 255.0f) / af, 0.0f, 1.0f)) * wSc;
					float sb = SrgbFloatToLin(Math.Clamp((bb / 255.0f) / af, 0.0f, 1.0f)) * wSc;

					dRow[doff] = (Half) (sr * af + (float) dRow[doff] * invAf);
					dRow[doff + 1] = (Half) (sg * af + (float) dRow[doff + 1] * invAf);
					dRow[doff + 2] = (Half) (sb * af + (float) dRow[doff + 2] * invAf);
					dRow[doff + 3] = one;
				}
			}
		}
		finally
		{
			if (ii.hbmColor != IntPtr.Zero) Win32.DeleteObject(ii.hbmColor);
			if (ii.hbmMask != IntPtr.Zero) Win32.DeleteObject(ii.hbmMask);
			if (ownsCopy) Win32.DestroyIcon(hIcon);
		}
	}

	// Convert scRGB FP16 (Rec.709 linear, 1.0 = 80 nits) -> 10-bit BT.2020 PQ RGB (ushort[3], range 0..1023) + CLLI metadata
	public static void Fp16ToPq10Rgb(
		byte* fp16, int w, int h, int fp16Stride,
		ushort* dstRgb10,
		out ushort maxCll, out ushort maxPall)
	{
		const float ScRgbToPqNorm = 80.0f / 10000.0f;
		var rowMaxNits = new float[h];
		var rowSumMaxNits = new double[h];

		Parallel.For(0, h, y =>
		{
			Half* s = (Half*) (fp16 + (long) y * fp16Stride);
			ushort* d = dstRgb10 + (long) y * w * 3;
			float localMax = 0.0f;
			double localSum = 0.0;

			for (int x = 0; x < w; x++)
			{
				int so = x << 2;
				float r709 = (float) s[so];
				float g709 = (float) s[so + 1];
				float b709 = (float) s[so + 2];
				if (!float.IsFinite(r709)) r709 = 0.0f;
				if (!float.IsFinite(g709)) g709 = 0.0f;
				if (!float.IsFinite(b709)) b709 = 0.0f;

				// Rec.709 linear -> Rec.2020 linear (ITU-R BT.2087)
				float r20 = MathF.Max(0.0f, 0.6274039f * r709 + 0.3292830f * g709 + 0.0433131f * b709);
				float g20 = MathF.Max(0.0f, 0.0690973f * r709 + 0.9195404f * g709 + 0.0113623f * b709);
				float b20 = MathF.Max(0.0f, 0.0163914f * r709 + 0.0880133f * g709 + 0.8955953f * b709);

				float maxNits = MathF.Max(r20, MathF.Max(g20, b20)) * 80.0f;
				if (maxNits > localMax) localMax = maxNits;
				localSum += MathF.Min(maxNits, 10000.0f);

				int doff = x * 3;
				d[doff] = (ushort) Math.Clamp((int) (PqOetf(r20 * ScRgbToPqNorm) * 1023.0f + 0.5f), 0, 1023);
				d[doff + 1] = (ushort) Math.Clamp((int) (PqOetf(g20 * ScRgbToPqNorm) * 1023.0f + 0.5f), 0, 1023);
				d[doff + 2] = (ushort) Math.Clamp((int) (PqOetf(b20 * ScRgbToPqNorm) * 1023.0f + 0.5f), 0, 1023);
			}

			rowMaxNits[y] = localMax;
			rowSumMaxNits[y] = localSum;
		});

		float peak = 0.0f;
		double total = 0.0;
		for (int y = 0; y < h; y++)
		{
			if (rowMaxNits[y] > peak) peak = rowMaxNits[y];
			total += rowSumMaxNits[y];
		}

		int cll = Math.Clamp((int) MathF.Ceiling(peak), 0, 10000);
		int pall = Math.Clamp((int) Math.Round(total / Math.Max(1L, (long) w * h)), 0, cll);
		maxCll = (ushort) cll;
		maxPall = (ushort) pall;
	}
}
