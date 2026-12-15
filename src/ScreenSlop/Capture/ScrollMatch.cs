using System;
using System.Buffers;

namespace ScreenSlop.Capture;

// Only pixels that changed between frames vote on the shift; fixed / parallax backgrounds don't get a say
internal static class ScrollMatch
{
	private const int Tol = 30;
	private const int CoarsePts = 3000;
	private const int FinePts = 40000;
	private const int TopK = 8;

	public static unsafe (int Shift, int HeaderH, int FooterH) Find(byte[] prev, byte[] curr, int w, int h, int x0, int x1, int lastShift)
	{
		int maxSticky = h / 3, topStatic = 0, botStatic = 0;
		fixed (byte* pp = prev)
		fixed (byte* pc = curr)
		{
			for (int y = 0; y < maxSticky && RowSad(pp, pc, w, y, x0, x1) <= 2.4; y++) topStatic = y + 1;
			for (int y = h - 1; y >= h - maxSticky && RowSad(pp, pc, w, y, x0, x1) <= 2.4; y--) botStatic = h - y;

			int top = topStatic, bot = Math.Max(top + 24, h - botStatic);
			int bandH = bot - top;
			int sx = x1 - x0 > 1600 ? 3 : 2;

			int nDyn = 0, nEdge = 0, rowsDyn = 0;
			for (int y = top; y < bot; y++)
			{
				byte* rp = pp + (long) y * w * 4, rc = pc + (long) y * w * 4;
				int rn = 0;
				for (int x = x0; x < x1; x += sx)
				{
					if (Diff(rc + (x << 2), rp + (x << 2)) <= Tol) continue;
					rn++;
					if (IsEdge(pc, w, h, x, y)) nEdge++;
				}
				nDyn += rn;
				if (rn >= 2) rowsDyn++;
			}
			// GIF / video / caret blinking in a corner != scrolling
			if (nDyn < 64 || rowsDyn * 2 < bandH) return (0, topStatic, botStatic);

			// text & UI strokes are sharp, wallpapers / parallax art / gradients are soft: let the sharp stuff vote
			bool edgeOnly = nEdge >= 400;
			int pool = edgeOnly ? nEdge : nDyn;
			int kf = (pool + FinePts - 1) / FinePts;
			int[] pts = ArrayPool<int>.Shared.Rent(FinePts + 1);
			float[] curve = ArrayPool<float>.Shared.Rent(bandH + 1);
			try
			{
				int n = 0, seen = 0;
				for (int y = top; y < bot && n < FinePts; y++)
				{
					byte* rp = pp + (long) y * w * 4, rc = pc + (long) y * w * 4;
					for (int x = x0; x < x1 && n < FinePts; x += sx)
					{
						if (Diff(rc + (x << 2), rp + (x << 2)) <= Tol) continue;
						if (edgeOnly && !IsEdge(pc, w, h, x, y)) continue;
						if (seen++ % kf == 0) pts[n++] = (y << 16) | x;
					}
				}

				int kc = Math.Max(1, (n + CoarsePts - 1) / CoarsePts);
				int minTc = Math.Max(24, n / kc / 10), minTf = Math.Max(64, n / 10);
				int minS = 4, maxS = Math.Max(minS, bandH - Math.Max(20, bandH / 7));
				int len = maxS - minS + 1;

				int valid = 0;
				for (int s = minS; s <= maxS; s++)
				{
					float r = Ratio(pp, pc, w, pts, n, kc, s, bot, minTc);
					curve[s - minS] = r;
					if (r >= 0) valid++;
				}
				if (valid == 0) return (0, topStatic, botStatic);

				float baseR = Median(curve, len);
				Span<int> pkS = stackalloc int[TopK];
				Span<float> pkR = stackalloc float[TopK];
				PickPeaks(curve, len, minS, pkS, pkR);

				// refine each coarse peak at full density; keep the winner per peak so parallax layers stay separate
				Span<int> fS = stackalloc int[TopK];
				Span<float> fR = stackalloc float[TopK];
				float best = -1f;
				for (int k = 0; k < TopK; k++)
				{
					fR[k] = -1f;
					if (pkR[k] < 0) continue;
					for (int d = -2; d <= 2; d++)
					{
						int s = pkS[k] + d;
						if (s < minS || s > maxS) continue;
						float r = Ratio(pp, pc, w, pts, n, 1, s, bot, minTf);
						if (r > fR[k]) { fR[k] = r; fS[k] = s; }
					}
					best = Math.Max(best, fR[k]);
				}
				if (best < 0) return (0, topStatic, botStatic);

				int pick = -1;
				for (int k = 0; k < TopK; k++)
				{
					if (fR[k] < 0) continue;
					if (lastShift > 0 ? fR[k] >= best * 0.9f : fR[k] >= best)
					{
						if (pick < 0 || (lastShift > 0 && Math.Abs(fS[k] - lastShift) < Math.Abs(fS[pick] - lastShift)))
							pick = k;
					}
				}

				// solid bg: uncovered bg pixels match anywhere (~0.5 floor), so judge the lift over the floor, not the raw ratio
				float lift = fR[pick] - baseR;
				return lift >= Math.Max(0.15f, 0.25f * (1f - baseR)) ? (fS[pick], topStatic, botStatic) : (0, topStatic, botStatic);
			}
			finally
			{
				ArrayPool<int>.Shared.Return(pts);
				ArrayPool<float>.Shared.Return(curve);
			}
		}
	}

	private static unsafe int Diff(byte* a, byte* b)
		=> Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);

	// pts sorted by row, so bail as soon as y + s falls off the band
	private static unsafe float Ratio(byte* pp, byte* pc, int w, int[] pts, int n, int step, int s, int bot, int minT)
	{
		int hit = 0, t = 0;
		for (int i = 0; i < n; i += step)
		{
			int y = pts[i] >> 16;
			if (y + s >= bot) break;
			int o = (pts[i] & 0xFFFF) << 2;
			t++;
			if (Diff(pc + (long) y * w * 4 + o, pp + (long) (y + s) * w * 4 + o) <= Tol) hit++;
		}
		return t >= minT ? hit / (float) t : -1f;
	}

	private static unsafe int Lum(byte* p) => p[0] + (p[1] << 1) + p[2];

	// central difference on b+2g+r (0..1020); 240 clears per-pixel noise / soft art, any readable glyph stroke blows past it
	private static unsafe bool IsEdge(byte* img, int w, int h, int x, int y)
	{
		long st = (long) w * 4;
		byte* p = img + y * st + (x << 2);
		if (Math.Abs(Lum(p + 4) - Lum(p - 4)) > 240) return true;
		return y > 0 && y < h - 1 && Math.Abs(Lum(p + st) - Lum(p - st)) > 240;
	}

	// real local maxima only (radius 6), so one broad soft-bg hill can't hog every slot and bury the text peak
	private static void PickPeaks(float[] c, int len, int minS, Span<int> pkS, Span<float> pkR)
	{
		pkR.Fill(-1f);
		for (int i = 0; i < len; i++)
		{
			float r = c[i];
			if (r < 0) continue;
			bool isMax = true;
			for (int j = Math.Max(0, i - 6); j <= Math.Min(len - 1, i + 6) && isMax; j++)
				if (c[j] > r || (c[j] == r && j < i)) isMax = false;
			if (!isMax) continue;
			int worst = 0;
			for (int k = 1; k < TopK; k++)
				if (pkR[k] < pkR[worst]) worst = k;
			if (r > pkR[worst]) { pkR[worst] = r; pkS[worst] = i + minS; }
		}
	}

	private static float Median(float[] c, int len)
	{
		var tmp = ArrayPool<float>.Shared.Rent(len);
		int m = 0;
		for (int i = 0; i < len; i++)
			if (c[i] >= 0) tmp[m++] = c[i];
		Array.Sort(tmp, 0, m);
		float med = m > 0 ? tmp[m / 2] : 0f;
		ArrayPool<float>.Shared.Return(tmp);
		return med;
	}

	private static unsafe double RowSad(byte* prev, byte* curr, int w, int y, int x0, int x1)
	{
		byte* rp = prev + (long) y * w * 4;
		byte* rc = curr + (long) y * w * 4;
		long sum = 0, cnt = 0;
		for (int x = x0; x < x1; x += 4)
		{
			sum += Diff(rp + (x << 2), rc + (x << 2));
			cnt += 3;
		}
		return cnt > 0 ? sum / (double) cnt : 0.0;
	}
}
