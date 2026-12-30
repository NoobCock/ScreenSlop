using System;

namespace ScreenSlop.Capture;

// Floating junk (back-to-top buttons, chat bubbles, toasts) sits still on screen while the page slides under it.
// Every pixel that stayed put gets marked pending; once a later frame shows that page spot uncovered, the real content is patched in.
// Uncovered spots get replaced; never-uncovered spots keep the floater once.
internal sealed class ScrollPatch
{
	private const int Tol = 12;
	private const int Grow = 8; // eat AA edges + soft drop shadows around a detected floater

	private readonly int _w, _h;
	private readonly byte[] _pend; // frame-space, row y == stitched row _top + y
	private int _top;

	public ScrollPatch(int w, int h)
	{
		_w = w;
		_h = h;
		_pend = new byte[w * h];
	}

	// scratch must hold 2 * w * h bytes (the settle-probe frame is free by now)
	public unsafe void Step(
		byte[] prev, byte[] curr, byte[] stitched, int stitchedH, int currTop, int hdr, int ftr, byte[] scratch,
		byte[]? currHdr = null, byte[]? stitchedHdr = null)
	{
		int w = _w, h = _h, n = w * h;
		int d = currTop - _top;
		_top = currTop;
		if (d >= h) Array.Clear(_pend);
		else if (d > 0)
		{
			Buffer.BlockCopy(_pend, d * w, _pend, 0, (h - d) * w);
			Array.Clear(_pend, (h - d) * w, d * w);
		}

		int y0 = Math.Clamp(Math.Max(hdr, -currTop), 0, h), y1 = Math.Clamp(Math.Min(h - ftr, stitchedH - currTop), y0, h);
		if (y1 <= y0) return;

		fixed (byte* pp = prev)
		fixed (byte* pc = curr)
		fixed (byte* ps = stitched)
		fixed (byte* pend = _pend)
		fixed (byte* sc = scratch)
		{
			byte* still = sc, grown = sc + n;
			new Span<byte>(still, n).Clear();
			long st = (long) w * 4;
			// Must disagree with both shifted directions, otherwise newly uncovered spots get flagged too
			for (int y = y0; y < y1; y++)
			{
				uint* rp = (uint*) (pp + y * st), rc = (uint*) (pc + y * st);
				uint* rpDn = y + d < y1 ? (uint*) (pp + (y + d) * st) : null;
				uint* rcUp = y - d >= y0 ? (uint*) (pc + (y - d) * st) : null;
				if (rpDn == null && rcUp == null) continue;
				byte* m = still + y * w;
				for (int x = 0; x < w; x++)
				{
					if (!Near(rp[x], rc[x], Tol)) continue;
					if (rpDn != null && Near(rc[x], rpDn[x], 30)) continue;
					if (rcUp != null && Near(rp[x], rcUp[x], 30)) continue;
					m[x] = 1;
				}
			}
			Dilate(still, grown, w, h, y0, y1);

			// prev's copy of the floater sits d rows lower in page space than curr's
			for (int y = y0; y < y1; y++)
			{
				byte* g = grown + y * w, a = pend + y * w;
				byte* b = y - d >= 0 ? pend + (y - d) * w : null;
				for (int x = 0; x < w; x++)
				{
					if (g[x] == 0) continue;
					a[x] = 1;
					if (b != null) b[x] = 1;
				}
			}

			fixed (byte* pCh = currHdr)
			fixed (byte* pSh = stitchedHdr)
			{
				bool syncHdr = pCh != null && pSh != null;
				for (int y = y0; y < y1; y++)
				{
					byte* g = grown + y * w, a = pend + y * w;
					uint* src = (uint*) (pc + (long) y * w * 4);
					uint* dst = (uint*) (ps + (long) (currTop + y) * w * 4);
					ulong* srcH = syncHdr ? (ulong*) (pCh + (long) y * w * 8) : null;
					ulong* dstH = syncHdr ? (ulong*) (pSh + (long) (currTop + y) * w * 8) : null;
					for (int x = 0; x < w; x++)
					{
						if (a[x] == 0 || g[x] != 0) continue;
						dst[x] = src[x];
						if (syncHdr) dstH[x] = srcH[x];
						a[x] = 0;
					}
				}
			}
		}
	}

	private static bool Near(uint a, uint b, int tol)
	{
		int db = (int) (a & 0xFF) - (int) (b & 0xFF);
		int dg = (int) ((a >> 8) & 0xFF) - (int) ((b >> 8) & 0xFF);
		int dr = (int) ((a >> 16) & 0xFF) - (int) ((b >> 16) & 0xFF);
		return Math.Abs(db) + Math.Abs(dg) + Math.Abs(dr) <= tol;
	}

	// separable box max via running counts, O(w*h) no matter how fat Grow gets
	private static unsafe void Dilate(byte* src, byte* dst, int w, int h, int y0, int y1)
	{
		byte* tmp = dst;
		new Span<byte>(dst, w * h).Clear();
		for (int y = y0; y < y1; y++)
		{
			byte* s = src + y * w, t = tmp + y * w;
			int cnt = 0;
			for (int x = 0; x < Math.Min(Grow, w); x++) cnt += s[x];
			for (int x = 0; x < w; x++)
			{
				if (x + Grow < w) cnt += s[x + Grow];
				if (x - Grow - 1 >= 0) cnt -= s[x - Grow - 1];
				t[x] = cnt > 0 ? (byte) 1 : (byte) 0;
			}
		}

		// vertical pass row-major with per-column counts (cache-friendly), written into src since the raw mask is done
		var cc = new int[w];
		for (int y = y0; y < Math.Min(y0 + Grow, y1); y++)
			for (int x = 0; x < w; x++) cc[x] += tmp[y * w + x];
		for (int y = y0; y < y1; y++)
		{
			byte* add = y + Grow < y1 ? tmp + (y + Grow) * w : null;
			byte* sub = y - Grow - 1 >= y0 ? tmp + (y - Grow - 1) * w : null;
			byte* o = src + y * w;
			for (int x = 0; x < w; x++)
			{
				if (add != null) cc[x] += add[x];
				if (sub != null) cc[x] -= sub[x];
				o[x] = cc[x] > 0 ? (byte) 1 : (byte) 0;
			}
		}
		Buffer.MemoryCopy(src, dst, w * h, w * h);
	}
}
