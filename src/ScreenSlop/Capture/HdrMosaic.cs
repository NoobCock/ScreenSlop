using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using ScreenSlop.Annotations;

namespace ScreenSlop.Capture;

internal static unsafe class HdrMosaic
{
	private readonly record struct Tap(int Dx, int Dy, int PIdx, float Mask);

	public static void Apply(MosaicAnn ma, byte* fp16, int w, int h, int stride, PxRect cropRc)
	{
		if (fp16 == null || w <= 0 || h <= 0) return;

		if (ma.Kind == MosKind.Smudge)
		{
			ApplySmudge(ma, fp16, w, h, stride, cropRc);
			return;
		}

		if (!ComputeBounds(ma, w, h, cropRc, out PxRect bounds))
			return;

		int bw = bounds.W, bh = bounds.H;
		byte[] mask = new byte[bw * bh];
		RasterizeMask(ma, bounds, cropRc, mask);

		if (ma.Kind == MosKind.Pixel)
			ApplyPixel(ma.BlockSz, fp16, w, h, stride, cropRc, bounds, mask);
		else
			ApplyGaussian(ma.BlockSz, fp16, w, h, stride, bounds, mask);
	}

	private static bool ComputeBounds(MosaicAnn ma, int w, int h, PxRect cropRc, out PxRect bounds)
	{
		bounds = default;
		if (ma.IsRect)
		{
			var r = PxRect.FromPts(ma.X1 - cropRc.X, ma.Y1 - cropRc.Y, ma.X2 - cropRc.X, ma.Y2 - cropRc.Y).Clamp(w, h);
			if (r.Empty) return false;
			bounds = r;
			return true;
		}

		if (ma.Pts.Count == 0) return false;
		int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
		foreach (var p in ma.Pts)
		{
			int x = p.X - cropRc.X, y = p.Y - cropRc.Y;
			if (x < minX) minX = x;
			if (x > maxX) maxX = x;
			if (y < minY) minY = y;
			if (y > maxY) maxY = y;
		}
		int rad = Math.Max(2, (ma.BrushSz + 1) / 2 + 1);
		var b = PxRect.FromPts(minX - rad, minY - rad, maxX + rad + 1, maxY + rad + 1).Clamp(w, h);
		if (b.Empty) return false;
		bounds = b;
		return true;
	}

	private static void RasterizeMask(MosaicAnn ma, PxRect bounds, PxRect cropRc, byte[] mask)
	{
		int bw = bounds.W, bh = bounds.H;
		if (ma.IsRect)
		{
			Array.Fill(mask, (byte) 1);
			return;
		}

		double rad = Math.Max(1.0, ma.BrushSz * 0.5);
		double radSq = rad * rad;
		var pts = ma.Pts;

		if (pts.Count == 1)
		{
			StampCircle(mask, bw, bh, pts[0].X - cropRc.X - bounds.X, pts[0].Y - cropRc.Y - bounds.Y, rad, radSq);
			return;
		}

		for (int i = 1; i < pts.Count; i++)
		{
			double x0 = pts[i - 1].X - cropRc.X - bounds.X;
			double y0 = pts[i - 1].Y - cropRc.Y - bounds.Y;
			double x1 = pts[i].X - cropRc.X - bounds.X;
			double y1 = pts[i].Y - cropRc.Y - bounds.Y;
			StampCapsule(mask, bw, bh, x0, y0, x1, y1, rad, radSq);
		}
	}

	private static void StampCircle(byte[] mask, int bw, int bh, double cx, double cy, double rad, double radSq)
	{
		int x0 = Math.Clamp((int) Math.Floor(cx - rad), 0, bw - 1);
		int x1 = Math.Clamp((int) Math.Ceiling(cx + rad), 0, bw - 1);
		int y0 = Math.Clamp((int) Math.Floor(cy - rad), 0, bh - 1);
		int y1 = Math.Clamp((int) Math.Ceiling(cy + rad), 0, bh - 1);
		for (int y = y0; y <= y1; y++)
		{
			double dy = y + 0.5 - cy;
			int row = y * bw;
			for (int x = x0; x <= x1; x++)
			{
				double dx = x + 0.5 - cx;
				if (dx * dx + dy * dy <= radSq)
					mask[row + x] = 1;
			}
		}
	}

	private static void StampCapsule(byte[] mask, int bw, int bh, double ax, double ay, double bx, double by, double rad, double radSq)
	{
		int x0 = Math.Clamp((int) Math.Floor(Math.Min(ax, bx) - rad), 0, bw - 1);
		int x1 = Math.Clamp((int) Math.Ceiling(Math.Max(ax, bx) + rad), 0, bw - 1);
		int y0 = Math.Clamp((int) Math.Floor(Math.Min(ay, by) - rad), 0, bh - 1);
		int y1 = Math.Clamp((int) Math.Ceiling(Math.Max(ay, by) + rad), 0, bh - 1);
		double vx = bx - ax, vy = by - ay;
		double lenSq = vx * vx + vy * vy;

		for (int y = y0; y <= y1; y++)
		{
			double py = y + 0.5;
			int row = y * bw;
			for (int x = x0; x <= x1; x++)
			{
				if (mask[row + x] != 0) continue;
				double px = x + 0.5;
				double t = lenSq > 1e-6 ? Math.Clamp(((px - ax) * vx + (py - ay) * vy) / lenSq, 0.0, 1.0) : 0.0;
				double dx = px - (ax + t * vx);
				double dy = py - (ay + t * vy);
				if (dx * dx + dy * dy <= radSq)
					mask[row + x] = 1;
			}
		}
	}

	private static void ApplyPixel(int blk, byte* fp16, int w, int h, int stride, PxRect cropRc, PxRect bounds, byte[] mask)
	{
		blk = Math.Clamp(blk, 4, 64);
		int startBy = Math.Max(0, ((bounds.Y + cropRc.Y) / blk) * blk - cropRc.Y);
		int startBx = Math.Max(0, ((bounds.X + cropRc.X) / blk) * blk - cropRc.X);
		Half one = (Half) 1.0f;

		for (int by = startBy; by < bounds.B; by += blk)
		{
			int ey = Math.Min(h, by + blk);
			int my0 = Math.Max(by, bounds.Y);
			int my1 = Math.Min(ey, bounds.B);
			if (my1 <= my0) continue;

			for (int bx = startBx; bx < bounds.R; bx += blk)
			{
				int ex = Math.Min(w, bx + blk);
				int mx0 = Math.Max(bx, bounds.X);
				int mx1 = Math.Min(ex, bounds.R);
				if (mx1 <= mx0) continue;

				bool hit = false;
				for (int y = my0; y < my1 && !hit; y++)
				{
					int mRow = (y - bounds.Y) * bounds.W;
					for (int x = mx0; x < mx1; x++)
					{
						if (mask[mRow + (x - bounds.X)] != 0) { hit = true; break; }
					}
				}
				if (!hit) continue;

				double sr = 0, sg = 0, sb = 0;
				int sy0 = Math.Max(0, by), sx0 = Math.Max(0, bx);
				int cnt = (ex - sx0) * (ey - sy0);
				for (int y = sy0; y < ey; y++)
				{
					Half* row = (Half*) (fp16 + (long) y * stride);
					for (int x = sx0; x < ex; x++)
					{
						int o = x << 2;
						sr += (float) row[o];
						sg += (float) row[o + 1];
						sb += (float) row[o + 2];
					}
				}

				float inv = 1.0f / Math.Max(1, cnt);
				Half ar = (Half) (float) (sr * inv);
				Half ag = (Half) (float) (sg * inv);
				Half ab = (Half) (float) (sb * inv);

				for (int y = my0; y < my1; y++)
				{
					int mRow = (y - bounds.Y) * bounds.W;
					Half* row = (Half*) (fp16 + (long) y * stride);
					for (int x = mx0; x < mx1; x++)
					{
						if (mask[mRow + (x - bounds.X)] == 0) continue;
						int o = x << 2;
						row[o] = ar;
						row[o + 1] = ag;
						row[o + 2] = ab;
						row[o + 3] = one;
					}
				}
			}
		}
	}

	private static void ApplyGaussian(int strength, byte* fp16, int w, int h, int stride, PxRect bounds, byte[] mask)
	{
		strength = Math.Clamp(strength, 2, 128);
		int rad = Math.Max(2, (int) Math.Round(strength * 1.25));
		int pad = rad * 3;
		var roi = PxRect.FromPts(bounds.X - pad, bounds.Y - pad, bounds.R + pad, bounds.B + pad).Clamp(w, h);
		int rw = roi.W, rh = roi.H;
		int len = rw * rh;

		var aR = new float[len]; var aG = new float[len]; var aB = new float[len];
		var bR = new float[len]; var bG = new float[len]; var bB = new float[len];

		Parallel.For(0, rh, y =>
		{
			Half* s = (Half*) (fp16 + (long) (roi.Y + y) * stride);
			int dRow = y * rw;
			for (int x = 0; x < rw; x++)
			{
				int o = (roi.X + x) << 2;
				aR[dRow + x] = (float) s[o];
				aG[dRow + x] = (float) s[o + 1];
				aB[dRow + x] = (float) s[o + 2];
			}
		});

		for (int pass = 0; pass < 3; pass++)
		{
			BoxBlurH(aR, aG, aB, bR, bG, bB, rw, rh, rad);
			BoxBlurV(bR, bG, bB, aR, aG, aB, rw, rh, rad);
		}

		Half one = (Half) 1.0f;
		int ox = bounds.X - roi.X;
		int oy = bounds.Y - roi.Y;

		for (int y = 0; y < bounds.H; y++)
		{
			int mRow = y * bounds.W;
			int sRow = (oy + y) * rw + ox;
			Half* dRow = (Half*) (fp16 + (long) (bounds.Y + y) * stride);
			for (int x = 0; x < bounds.W; x++)
			{
				if (mask[mRow + x] == 0) continue;
				int si = sRow + x;
				int doff = (bounds.X + x) << 2;
				dRow[doff] = (Half) aR[si];
				dRow[doff + 1] = (Half) aG[si];
				dRow[doff + 2] = (Half) aB[si];
				dRow[doff + 3] = one;
			}
		}
	}

	private static void BoxBlurH(float[] sR, float[] sG, float[] sB, float[] dR, float[] dG, float[] dB, int w, int h, int r)
	{
		float inv = 1.0f / (r * 2 + 1);
		Parallel.For(0, h, y =>
		{
			int row = y * w;
			float sr = sR[row] * (r + 1), sg = sG[row] * (r + 1), sb = sB[row] * (r + 1);
			for (int i = 1; i <= r; i++)
			{
				int idx = row + Math.Min(w - 1, i);
				sr += sR[idx]; sg += sG[idx]; sb += sB[idx];
			}
			for (int x = 0; x < w; x++)
			{
				dR[row + x] = sr * inv;
				dG[row + x] = sg * inv;
				dB[row + x] = sb * inv;
				int rem = row + Math.Max(0, x - r);
				int add = row + Math.Min(w - 1, x + r + 1);
				sr += sR[add] - sR[rem];
				sg += sG[add] - sG[rem];
				sb += sB[add] - sB[rem];
			}
		});
	}

	private static void BoxBlurV(float[] sR, float[] sG, float[] sB, float[] dR, float[] dG, float[] dB, int w, int h, int r)
	{
		float inv = 1.0f / (r * 2 + 1);
		Parallel.For(0, w, x =>
		{
			float sr = sR[x] * (r + 1), sg = sG[x] * (r + 1), sb = sB[x] * (r + 1);
			for (int i = 1; i <= r; i++)
			{
				int idx = Math.Min(h - 1, i) * w + x;
				sr += sR[idx]; sg += sG[idx]; sb += sB[idx];
			}
			for (int y = 0; y < h; y++)
			{
				int di = y * w + x;
				dR[di] = sr * inv;
				dG[di] = sg * inv;
				dB[di] = sb * inv;
				int rem = Math.Max(0, y - r) * w + x;
				int add = Math.Min(h - 1, y + r + 1) * w + x;
				sr += sR[add] - sR[rem];
				sg += sG[add] - sG[rem];
				sb += sB[add] - sB[rem];
			}
		});
	}

	private static void ApplySmudge(MosaicAnn ma, byte* fp16, int w, int h, int stride, PxRect cropRc)
	{
		var pts = ma.Pts;
		if (pts.Count < 2) return;

		int r = Math.Clamp(ma.BrushSz / 2, 2, 120);
		int d = r * 2 + 1;
		double rSq = r * r;
		var tapList = new List<Tap>(d * d);
		for (int dy = -r; dy <= r; dy++)
		{
			for (int dx = -r; dx <= r; dx++)
			{
				int d2 = dx * dx + dy * dy;
				if (d2 > r * r) continue;
				double u = 1.0 - (d2 / Math.Max(1.0, rSq));
				tapList.Add(new Tap(dx, dy, (dy + r) * d + (dx + r), (float) (u * Math.Sqrt(u))));
			}
		}
		var taps = tapList.ToArray();

		int n = d * d;
		var pickR = new float[n]; var pickG = new float[n]; var pickB = new float[n];
		var tmpR = new float[n]; var tmpG = new float[n]; var tmpB = new float[n];

		int x0 = pts[0].X - cropRc.X;
		int y0 = pts[0].Y - cropRc.Y;
		for (int dy = -r; dy <= r; dy++)
		{
			int sy = Math.Clamp(y0 + dy, 0, h - 1);
			Half* sRow = (Half*) (fp16 + (long) sy * stride);
			for (int dx = -r; dx <= r; dx++)
			{
				int sx = Math.Clamp(x0 + dx, 0, w - 1);
				int pi = (dy + r) * d + (dx + r);
				int o = sx << 2;
				pickR[pi] = (float) sRow[o];
				pickG[pi] = (float) sRow[o + 1];
				pickB[pi] = (float) sRow[o + 2];
			}
		}

		double stepDist = Math.Clamp(r * 0.065, 1.0, 1.5);
		float dt = (float) (stepDist / Math.Max(3.0, r));
		float tStr = Math.Clamp((ma.BlockSz - 2) / 30.0f, 0.05f, 1.15f);
		float keepPerRad = Math.Clamp(0.28f + 0.62f * MathF.Sqrt(Math.Min(1.0f, tStr)), 0.28f, 0.93f);
		float pickKeep = MathF.Pow(keepPerRad, dt);
		float carry = 1.0f - MathF.Pow(0.012f, dt * (0.65f + 0.55f * Math.Min(1.0f, tStr)));
		float diffMix = 1.0f - MathF.Pow(0.18f, dt);
		float diffKeep = 1.0f - diffMix;
		Half one = (Half) 1.0f;

		for (int i = 1; i < pts.Count; i++)
		{
			int ax = pts[i - 1].X - cropRc.X, ay = pts[i - 1].Y - cropRc.Y;
			int bx = pts[i].X - cropRc.X, by = pts[i].Y - cropRc.Y;
			double dist = double.Hypot(bx - ax, by - ay);
			int steps = Math.Max(1, (int) Math.Ceiling(dist / stepDist));

			for (int s = 1; s <= steps; s++)
			{
				double t = s / (double) steps;
				int cx = (int) Math.Round(ax + (bx - ax) * t);
				int cy = (int) Math.Round(ay + (by - ay) * t);

				for (int k = 0; k < taps.Length; k++)
				{
					int idx = taps[k].PIdx;
					tmpR[idx] = pickR[idx];
					tmpG[idx] = pickG[idx];
					tmpB[idx] = pickB[idx];
				}
				for (int k = 0; k < taps.Length; k++)
				{
					var tap = taps[k];
					int gx = tap.Dx + r, gy = tap.Dy + r;
					if (gx <= 0 || gx >= d - 1 || gy <= 0 || gy >= d - 1) continue;
					int idx = tap.PIdx;
					pickR[idx] = tmpR[idx] * diffKeep + 0.25f * (tmpR[idx - 1] + tmpR[idx + 1] + tmpR[idx - d] + tmpR[idx + d]) * diffMix;
					pickG[idx] = tmpG[idx] * diffKeep + 0.25f * (tmpG[idx - 1] + tmpG[idx + 1] + tmpG[idx - d] + tmpG[idx + d]) * diffMix;
					pickB[idx] = tmpB[idx] * diffKeep + 0.25f * (tmpB[idx - 1] + tmpB[idx + 1] + tmpB[idx - d] + tmpB[idx + d]) * diffMix;
				}

				for (int k = 0; k < taps.Length; k++)
				{
					var tap = taps[k];
					int px = cx + tap.Dx;
					int py = cy + tap.Dy;
					if ((uint) px >= (uint) w || (uint) py >= (uint) h) continue;

					Half* row = (Half*) (fp16 + (long) py * stride);
					int o = px << 2;
					float cr = (float) row[o];
					float cg = (float) row[o + 1];
					float cb = (float) row[o + 2];

					int pi = tap.PIdx;
					float alpha = carry * tap.Mask;
					row[o] = (Half) (cr + (pickR[pi] - cr) * alpha);
					row[o + 1] = (Half) (cg + (pickG[pi] - cg) * alpha);
					row[o + 2] = (Half) (cb + (pickB[pi] - cb) * alpha);
					row[o + 3] = one;

					pickR[pi] = cr + (pickR[pi] - cr) * pickKeep;
					pickG[pi] = cg + (pickG[pi] - cg) * pickKeep;
					pickB[pi] = cb + (pickB[pi] - cb) * pickKeep;
				}
			}
		}
	}
}
