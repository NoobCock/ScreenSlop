using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;

using ScreenSlop.Native;

namespace ScreenSlop.Capture;

public readonly record struct SnapWin(IntPtr Hwnd, PxRect Bounds);

public sealed unsafe partial class Shot
{
	public MonInfo MonAt(int x, int y)
	{
		foreach (var m in Mons)
			if (m.Bounds.Contains(x, y)) return m;

		MonInfo best = Mons[0];
		long bestD = long.MaxValue;
		foreach (var m in Mons)
		{
			long dx = x < m.Bounds.X ? m.Bounds.X - x : (x >= m.Bounds.R ? x - m.Bounds.R + 1 : 0);
			long dy = y < m.Bounds.Y ? m.Bounds.Y - y : (y >= m.Bounds.B ? y - m.Bounds.B + 1 : 0);
			long d = dx * dx + dy * dy;
			if (d < bestD) { bestD = d; best = m; }
		}
		return best;
	}

	public SnapWin HitSnapWin(int x, int y)
	{
		foreach (var w in SnapWins)
			if (w.Bounds.Contains(x, y)) return w;
		return new SnapWin(IntPtr.Zero, MonAt(x, y).Bounds);
	}

	public IntPtr ResolveWinForBox(PxRect box, IntPtr hintHwnd)
	{
		if (box.Empty) return IntPtr.Zero;
		long boxArea = (long) box.W * box.H;
		if (boxArea <= 0) return IntPtr.Zero;

		// Walk SnapWins front-to-back and compute each window's unoccluded visible area inside box.
		// Once box is fully covered (e.g. by a fullscreen windowed game), occluded windows behind it are never considered.
		var remaining = new List<PxRect>(8) { box };
		var nextRem = new List<PxRect>(16);
		var visible = new List<(IntPtr Hwnd, PxRect Bounds, long VisArea)>(8);

		foreach (var w in SnapWins)
		{
			if (remaining.Count == 0) break;
			if (w.Hwnd == IntPtr.Zero || !IsLiveCapturableWin(w.Hwnd)) continue;

			PxRect clip = w.Bounds.Intersect(box);
			if (clip.Empty) continue;

			long visArea = 0;
			nextRem.Clear();
			for (int i = 0; i < remaining.Count; i++)
			{
				PxRect r = remaining[i];
				PxRect ov = r.Intersect(clip);
				if (ov.Empty)
				{
					nextRem.Add(r);
					continue;
				}
				visArea += (long) ov.W * ov.H;
				SubtractRect(r, ov, nextRem);
			}

			if (visArea > 0)
			{
				visible.Add((w.Hwnd, w.Bounds, visArea));
				(remaining, nextRem) = (nextRem, remaining);
				if (remaining.Count > 256) break;
			}
		}

		if (visible.Count == 0)
			return IntPtr.Zero;

		if (hintHwnd != IntPtr.Zero)
		{
			for (int i = 0; i < visible.Count; i++)
			{
				if (visible[i].Hwnd == hintHwnd && BoxIoU(box, visible[i].Bounds) >= 0.35)
					return hintHwnd;
			}
		}

		IntPtr bestFramed = IntPtr.Zero;
		double bestIou = 0.0;
		for (int i = 0; i < visible.Count; i++)
		{
			var v = visible[i];
			if (v.VisArea * 4 < boxArea) continue;
			double iou = BoxIoU(box, v.Bounds);
			if (iou > bestIou)
			{
				bestIou = iou;
				bestFramed = v.Hwnd;
			}
		}
		if (bestIou >= 0.45 && bestFramed != IntPtr.Zero)
			return bestFramed;

		IntPtr bestVis = visible[0].Hwnd;
		long bestArea = visible[0].VisArea;
		for (int i = 1; i < visible.Count; i++)
		{
			if (visible[i].VisArea > bestArea)
			{
				bestArea = visible[i].VisArea;
				bestVis = visible[i].Hwnd;
			}
		}
		return bestVis;
	}

	private static void SubtractRect(PxRect r, PxRect cut, List<PxRect> dst)
	{
		if (cut.Y > r.Y)
			dst.Add(new PxRect(r.X, r.Y, r.W, cut.Y - r.Y));
		if (cut.B < r.B)
			dst.Add(new PxRect(r.X, cut.B, r.W, r.B - cut.B));
		if (cut.X > r.X)
			dst.Add(new PxRect(r.X, cut.Y, cut.X - r.X, cut.H));
		if (cut.R < r.R)
			dst.Add(new PxRect(cut.R, cut.Y, r.R - cut.R, cut.H));
	}

	private static bool IsLiveCapturableWin(IntPtr h)
		=> h != IntPtr.Zero && Win32.IsWindow(h) && Win32.IsWindowVisible(h) && !Win32.IsIconic(h);

	private static double BoxIoU(PxRect a, PxRect b)
	{
		PxRect inter = a.Intersect(b);
		if (inter.Empty) return 0.0;
		long ia = (long) inter.W * inter.H;
		long ua = (long) a.W * a.H + (long) b.W * b.H - ia;
		return ua > 0 ? ia / (double) ua : 0.0;
	}

	private static List<MonInfo> GrabMonitors(int vx, int vy, int vw, int vh)
	{
		var list = new List<MonInfo>(4);
		Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Win32.RECT _, IntPtr _) =>
		{
			var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
			if (Win32.GetMonitorInfo(hMon, ref mi))
			{
				double sc = 1.0;
				if (Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
					sc = dx / 96.0;
				var r = new PxRect(mi.rcMonitor.Left - vx, mi.rcMonitor.Top - vy, mi.rcMonitor.W, mi.rcMonitor.H).Clamp(vw, vh);
				if (!r.Empty) list.Add(new MonInfo(hMon, r, sc));
			}
			return true;
		}, IntPtr.Zero);

		if (list.Count == 0)
			list.Add(new MonInfo(IntPtr.Zero, new PxRect(0, 0, vw, vh), 1.0));
		return list;
	}

	private readonly record struct EnumWinEntry(IntPtr Hwnd, PxRect Bounds, bool IsTaskbar, bool IsTopmost, IntPtr MonHandle);

	internal static bool IsTaskbarClass(string cls)
		=> cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

	private static bool CoversMonitor(PxRect wBounds, PxRect monBounds)
		=> wBounds.X <= monBounds.X + 2 && wBounds.Y <= monBounds.Y + 2 &&
		   wBounds.R >= monBounds.R - 2 && wBounds.B >= monBounds.B - 2;

	private static bool TryGetWindowBounds(IntPtr hWnd, out Win32.RECT rc)
	{
		if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out rc, Marshal.SizeOf<Win32.RECT>()) == 0 &&
			rc.W >= 8 && rc.H >= 8)
			return true;
		return Win32.GetWindowRect(hWnd, out rc) && rc.W >= 8 && rc.H >= 8;
	}

	private static bool IsOverlayOrGhostWindow(IntPtr hWnd, long ex, string cls, bool coversAnyMonitor)
	{
		if (cls is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow"
			or "Shell_InputSwitchTopLevelWindow" or "tooltips_class32" or "CEF-OSC-WIDGET")
			return true;

		bool layered = (ex & Win32.WS_EX_LAYERED) != 0;
		bool noRedir = (ex & Win32.WS_EX_NOREDIRECTIONBITMAP) != 0;
		bool transp = (ex & Win32.WS_EX_TRANSPARENT) != 0;
		bool tool = (ex & Win32.WS_EX_TOOLWINDOW) != 0;
		bool noAct = (ex & Win32.WS_EX_NOACTIVATE) != 0;

		if (transp && (layered || noRedir || noAct))
			return true;

		if (layered &&
			Win32.GetLayeredWindowAttributes(hWnd, out _, out byte alpha, out uint flags) &&
			(flags & Win32.LWA_ALPHA) != 0 && alpha <= 2)
			return true;

		if (noAct && (layered || noRedir) && (tool || coversAnyMonitor))
			return true;

		return false;
	}

	private static PxRect ClampMonitorFrame(PxRect pr, IntPtr hWnd, List<MonInfo> mons, out IntPtr monHandle)
	{
		monHandle = Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST);
		bool zoomed = Win32.IsZoomed(hWnd);

		foreach (var m in mons)
		{
			if (m.Handle != monHandle) continue;
			if (zoomed)
				return pr.Intersect(m.Bounds);

			// Borderless/oversized fullscreen-windowed games often push window chrome slightly outside the monitor edge without WS_MAXIMIZE
			if (pr.X <= m.Bounds.X && pr.Y <= m.Bounds.Y && pr.R >= m.Bounds.R && pr.B >= m.Bounds.B &&
				m.Bounds.X - pr.X <= 48 && m.Bounds.Y - pr.Y <= 48 &&
				pr.R - m.Bounds.R <= 48 && pr.B - m.Bounds.B <= 48)
				return m.Bounds;
			break;
		}
		return pr;
	}

	private static List<SnapWin> GrabWindows(
		int vx, int vy, int vw, int vh,
		List<MonInfo> mons,
		IReadOnlySet<IntPtr>? excludeHwnds,
		IReadOnlyList<PxRect>? priorityRects)
	{
		var list = new List<SnapWin>(36);

		if (priorityRects != null)
		{
			foreach (var pr in priorityRects)
			{
				var c = pr.Clamp(vw, vh);
				if (c.W >= 8 && c.H >= 8)
					list.Add(new SnapWin(IntPtr.Zero, c));
			}
		}

		var raw = new List<EnumWinEntry>(36);
		var sb = new StringBuilder(64);
		IntPtr fg = Win32.GetForegroundWindow();
		string fgCls = "";
		if (fg != IntPtr.Zero)
		{
			Win32.GetClassName(fg, sb, sb.Capacity);
			fgCls = sb.ToString();
		}

		Win32.EnumWindows((hWnd, _) =>
		{
			if ((excludeHwnds != null && excludeHwnds.Contains(hWnd)) ||
				!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
				return true;

			if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
				return true;

			if (Win32.GetWindowDisplayAffinity(hWnd, out uint aff) && aff == Win32.WDA_EXCLUDEFROMCAPTURE)
				return true;

			if (!TryGetWindowBounds(hWnd, out Win32.RECT rc))
				return true;

			var pr = new PxRect(rc.Left - vx, rc.Top - vy, rc.W, rc.H).Clamp(vw, vh);
			if (pr.W < 8 || pr.H < 8) return true;

			pr = ClampMonitorFrame(pr, hWnd, mons, out IntPtr monHandle);
			if (pr.Empty) return true;

			bool coversMon = false;
			foreach (var m in mons)
			{
				if (m.Handle == monHandle && CoversMonitor(pr, m.Bounds))
				{
					coversMon = true;
					break;
				}
			}

			long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
			sb.Clear();
			Win32.GetClassName(hWnd, sb, sb.Capacity);
			string cls = sb.ToString();
			if (IsOverlayOrGhostWindow(hWnd, ex, cls, coversMon))
				return true;

			raw.Add(new EnumWinEntry(hWnd, pr, IsTaskbarClass(cls), (ex & Win32.WS_EX_TOPMOST) != 0, monHandle));
			return true;
		}, IntPtr.Zero);

		// Determine monitors visually covered by a fullscreen windowed app/game (Windows renders rude fullscreen windows above Shell_TrayWnd)
		var fullscreenMons = new HashSet<IntPtr>();
		IntPtr fgMon = fg != IntPtr.Zero ? Win32.MonitorFromWindow(fg, Win32.MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
		bool fgIsTaskbar = IsTaskbarClass(fgCls);

		foreach (var m in mons)
		{
			if (fgIsTaskbar && fgMon == m.Handle) continue;

			// Find the topmost non-taskbar application window on monitor m (first non-topmost window, or a fullscreen topmost window)
			for (int i = 0; i < raw.Count; i++)
			{
				var w = raw[i];
				if (w.IsTaskbar) continue;

				PxRect inter = w.Bounds.Intersect(m.Bounds);
				if (inter.Empty) continue;
				long wArea = (long) w.Bounds.W * w.Bounds.H;
				long iArea = (long) inter.W * inter.H;
				if (w.MonHandle != m.Handle && iArea * 4 < wArea && !CoversMonitor(w.Bounds, m.Bounds))
					continue;

				if (CoversMonitor(w.Bounds, m.Bounds))
				{
					fullscreenMons.Add(m.Handle);
					break;
				}

				if (!w.IsTopmost)
					break;
			}
		}

		// Exclusive fullscreen covers even normal WS_EX_TOPMOST windows on its monitor
		int fgFsIdx = -1;
		if (fg != IntPtr.Zero && Win32.IsExclusiveFullscreenActive())
		{
			for (int i = 0; i < raw.Count; i++)
			{
				if (raw[i].Hwnd == fg && fullscreenMons.Contains(raw[i].MonHandle))
				{
					fgFsIdx = i;
					break;
				}
			}
		}

		if (fgFsIdx >= 0)
			list.Add(new SnapWin(raw[fgFsIdx].Hwnd, raw[fgFsIdx].Bounds));

		for (int i = 0; i < raw.Count; i++)
		{
			if (i == fgFsIdx) continue;
			var w = raw[i];
			if (w.IsTaskbar && fullscreenMons.Contains(w.MonHandle))
				continue;
			list.Add(new SnapWin(w.Hwnd, w.Bounds));
		}

		return list;
	}

	private static IntPtr ResolveActiveDesktopHwnd(IntPtr ignoreHwnd)
	{
		var sb = new StringBuilder(64);
		IntPtr fg = Win32.GetForegroundWindow();
		if (fg != IntPtr.Zero && fg != ignoreHwnd && IsEligibleDesktopWindow(fg, sb))
			return fg;

		IntPtr found = IntPtr.Zero;
		Win32.EnumWindows((hWnd, _) =>
		{
			if (hWnd == ignoreHwnd || !IsEligibleDesktopWindow(hWnd, sb))
				return true;
			found = hWnd;
			return false;
		}, IntPtr.Zero);
		return found != IntPtr.Zero ? found : fg;
	}

	private static IntPtr ResolveTopWindowOnRect(PxRect targetGlobal, IntPtr ignoreHwnd)
	{
		var sb = new StringBuilder(64);
		IntPtr fg = Win32.GetForegroundWindow();
		if (fg != IntPtr.Zero && fg != ignoreHwnd && IsEligibleDesktopWindow(fg, sb) &&
			TryGetWindowBounds(fg, out var fgRc) &&
			!new PxRect(fgRc.Left, fgRc.Top, fgRc.W, fgRc.H).Intersect(targetGlobal).Empty)
			return fg;

		IntPtr found = IntPtr.Zero;
		Win32.EnumWindows((hWnd, _) =>
		{
			if (hWnd == ignoreHwnd || !IsEligibleDesktopWindow(hWnd, sb))
				return true;
			if (!TryGetWindowBounds(hWnd, out var rc))
				return true;
			if (new PxRect(rc.Left, rc.Top, rc.W, rc.H).Intersect(targetGlobal).Empty)
				return true;
			found = hWnd;
			return false;
		}, IntPtr.Zero);
		return found != IntPtr.Zero ? found : ResolveActiveDesktopHwnd(ignoreHwnd);
	}

	private static PxRect ResolveDirectGlobalRect(int mode, bool fullAllMonitors, IntPtr ignoreHwnd, PxRect? activeOverlayLocalBox, out IntPtr resolvedHwnd)
	{
		resolvedHwnd = IntPtr.Zero;
		int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
		int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
		int vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
		int vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
		var virt = new PxRect(vx, vy, vw, vh);

		if (mode == 1)
		{
			PxRect targetRc = fullAllMonitors ? virt : CursorMonitorGlobalRect(virt);
			resolvedHwnd = ResolveTopWindowOnRect(targetRc, ignoreHwnd);
			return targetRc;
		}

		if (activeOverlayLocalBox is { Empty: false } ob)
		{
			var ovGlobal = new PxRect(vx + ob.X, vy + ob.Y, ob.W, ob.H).Intersect(virt);
			if (!ovGlobal.Empty) return ovGlobal;
		}

		IntPtr fg = Win32.GetForegroundWindow();
		if (TryGetCaptureableWindowGlobalRect(fg, ignoreHwnd, virt, out var fgRc))
		{
			resolvedHwnd = fg;
			return fgRc;
		}

		PxRect fallbackWin = default;
		IntPtr fallbackH = IntPtr.Zero;
		var sb = new StringBuilder(64);
		Win32.EnumWindows((hWnd, _) =>
		{
			if (hWnd == ignoreHwnd || !IsEligibleDesktopWindow(hWnd, sb))
				return true;
			if (TryGetCaptureableWindowGlobalRect(hWnd, ignoreHwnd, virt, out var r))
			{
				fallbackWin = r;
				fallbackH = hWnd;
				return false;
			}
			return true;
		}, IntPtr.Zero);

		if (!fallbackWin.Empty)
		{
			resolvedHwnd = fallbackH;
			return fallbackWin;
		}

		return CursorMonitorGlobalRect(virt);
	}

	private static bool TryGetCaptureableWindowGlobalRect(IntPtr hWnd, IntPtr ignoreHwnd, PxRect virt, out PxRect result)
	{
		result = default;
		if (hWnd == IntPtr.Zero || hWnd == ignoreHwnd || !Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
			return false;
		if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
			return false;
		if (Win32.GetWindowDisplayAffinity(hWnd, out uint aff) && aff == Win32.WDA_EXCLUDEFROMCAPTURE)
			return false;
		if (!TryGetWindowBounds(hWnd, out Win32.RECT rc))
			return false;

		var pr = new PxRect(rc.Left, rc.Top, rc.W, rc.H);
		IntPtr hm = Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST);
		var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
		bool hasMon = hm != IntPtr.Zero && Win32.GetMonitorInfo(hm, ref mi);
		PxRect monRc = hasMon ? new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.W, mi.rcMonitor.H) : default;

		if (hasMon)
		{
			if (Win32.IsZoomed(hWnd))
				pr = pr.Intersect(monRc);
			else if (pr.X <= monRc.X && pr.Y <= monRc.Y && pr.R >= monRc.R && pr.B >= monRc.B &&
				monRc.X - pr.X <= 48 && monRc.Y - pr.Y <= 48 &&
				pr.R - monRc.R <= 48 && pr.B - monRc.B <= 48)
				pr = monRc;
		}

		long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
		var sb = new StringBuilder(64);
		Win32.GetClassName(hWnd, sb, sb.Capacity);
		string cls = sb.ToString();
		if (IsOverlayOrGhostWindow(hWnd, ex, cls, hasMon && CoversMonitor(pr, monRc)) || IsTaskbarClass(cls))
			return false;

		pr = pr.Intersect(virt);
		if (pr.W < 8 || pr.H < 8)
			return false;

		result = pr;
		return true;
	}

	internal static bool IsEligibleDesktopWindow(IntPtr hWnd, StringBuilder sb)
	{
		if (hWnd == IntPtr.Zero || !Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd)) return false;
		if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
			return false;
		if (Win32.GetWindowDisplayAffinity(hWnd, out uint aff) && aff == Win32.WDA_EXCLUDEFROMCAPTURE)
			return false;
		if (!TryGetWindowBounds(hWnd, out Win32.RECT rc))
			return false;

		IntPtr hm = Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST);
		var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
		bool coversMon = hm != IntPtr.Zero && Win32.GetMonitorInfo(hm, ref mi) &&
			CoversMonitor(new PxRect(rc.Left, rc.Top, rc.W, rc.H), new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.W, mi.rcMonitor.H));

		long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
		sb.Clear();
		Win32.GetClassName(hWnd, sb, sb.Capacity);
		string cls = sb.ToString();
		if (IsTaskbarClass(cls) || IsOverlayOrGhostWindow(hWnd, ex, cls, coversMon))
			return false;
		return true;
	}

	private static PxRect CursorMonitorGlobalRect(PxRect fallback)
	{
		Win32.GetCursorPos(out var pt);
		IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
		var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
		if (Win32.GetMonitorInfo(hMon, ref mi))
		{
			var r = new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.W, mi.rcMonitor.H);
			if (!r.Empty) return r;
		}
		return fallback;
	}

	// DWM offscreen redirect grab via PrintWindow(PW_RENDERFULLCONTENT): rips clean pixels from occluded background HWNDs without activating them
	public static bool TryGrabWindowUnoccluded(IntPtr hwnd, Shot? bgShot, out byte[] bgra, out int outW, out int outH, out PxRect globalExtRc)
	{
		bgra = Array.Empty<byte>();
		outW = outH = 0;
		globalExtRc = default;

		if (!IsLiveCapturableWin(hwnd))
			return false;
		if (!Win32.GetWindowRect(hwnd, out var winRc) || winRc.W < 8 || winRc.H < 8)
			return false;

		if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT extRc, Marshal.SizeOf<Win32.RECT>()) != 0)
			extRc = winRc;

		bool zoomed = Win32.IsZoomed(hwnd);
		IntPtr hm = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
		double monScale = 1.0;
		if (hm != IntPtr.Zero && Win32.GetDpiForMonitor(hm, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
			monScale = dpiX / 96.0;

		if (zoomed && hm != IntPtr.Zero)
		{
			var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
			if (Win32.GetMonitorInfo(hm, ref mi))
			{
				extRc.Left = Math.Max(extRc.Left, mi.rcMonitor.Left);
				extRc.Top = Math.Max(extRc.Top, mi.rcMonitor.Top);
				extRc.Right = Math.Min(extRc.Right, mi.rcMonitor.Right);
				extRc.Bottom = Math.Min(extRc.Bottom, mi.rcMonitor.Bottom);
			}
		}

		int winW = winRc.W, winH = winRc.H;
		int cropX = Math.Clamp(extRc.Left - winRc.Left, 0, winW - 1);
		int cropY = Math.Clamp(extRc.Top - winRc.Top, 0, winH - 1);
		int cw = Math.Clamp(extRc.W, 1, winW - cropX);
		int ch = Math.Clamp(extRc.H, 1, winH - cropY);
		if (cw < 8 || ch < 8)
			return false;

		IntPtr sdc = Win32.GetDC(IntPtr.Zero);
		IntPtr mdc = Win32.CreateCompatibleDC(sdc);
		IntPtr dib = IntPtr.Zero, oldObj = IntPtr.Zero;
		try
		{
			var bmi = new Win32.BITMAPINFO
			{
				bmiHeader = new Win32.BITMAPINFOHEADER
				{
					biSize = (uint) sizeof(Win32.BITMAPINFOHEADER),
					biWidth = winW,
					biHeight = -winH,
					biPlanes = 1,
					biBitCount = 32
				}
			};
			dib = Win32.CreateDIBSection(sdc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
			if (dib == IntPtr.Zero || bits == IntPtr.Zero)
				return false;

			oldObj = Win32.SelectObject(mdc, dib);

			bool dwmPrint = true;
			bool ok = Win32.PrintWindow(hwnd, mdc, Win32.PW_RENDERFULLCONTENT);
			if (!ok || !HasNonBlackPixels((uint*) bits, winW, cropX, cropY, cw, ch))
			{
				dwmPrint = false;
				new Span<uint>((void*) bits, winW * winH).Clear();
				ok = Win32.PrintWindow(hwnd, mdc, 0);
				if (!ok || !HasNonBlackPixels((uint*) bits, winW, cropX, cropY, cw, ch))
					return false;
			}

			globalExtRc = new PxRect(winRc.Left + cropX, winRc.Top + cropY, cw, ch);
			outW = cw;
			outH = ch;
			bgra = new byte[cw * ch * 4];

			int cornerPad = zoomed ? 0 : Math.Max(8, (int) Math.Ceiling(9.5 * monScale));
			double innerRad = Math.Max(1.0, cornerPad - 1.5);
			double innerRadSq = innerRad * innerRad;

			fixed (byte* pOut = bgra)
			{
				for (int y = 0; y < ch; y++)
				{
					uint* sRow = (uint*) bits + (long) (cropY + y) * winW + cropX;
					uint* dRow = (uint*) (pOut + (long) y * cw * 4);
					bool nearVertCorner = cornerPad > 0 && (y < cornerPad || y >= ch - cornerPad);
					double cornerDy = y < cornerPad ? (cornerPad - 0.5 - y) : (y >= ch - cornerPad ? (y - (ch - cornerPad) + 0.5) : 0.0);

					for (int x = 0; x < cw; x++)
					{
						uint rawPx = sRow[x];
						if (rawPx == 0 && nearVertCorner && (x < cornerPad || x >= cw - cornerPad) && bgShot != null)
						{
							double cornerDx = x < cornerPad ? (cornerPad - 0.5 - x) : (x - (cw - cornerPad) + 0.5);
							if (dwmPrint || (cornerDx * cornerDx + cornerDy * cornerDy >= innerRadSq))
							{
								int bx = globalExtRc.X + x - bgShot.Vx;
								int by = globalExtRc.Y + y - bgShot.Vy;
								if ((uint) bx < (uint) bgShot.W && (uint) by < (uint) bgShot.H)
								{
									Color bc = bgShot.PixelAt(bx, by);
									dRow[x] = 0xFF000000u | ((uint) bc.R << 16) | ((uint) bc.G << 8) | bc.B;
									continue;
								}
							}
						}
						dRow[x] = rawPx | 0xFF000000u;
					}
				}
			}
			return true;
		}
		finally
		{
			if (mdc != IntPtr.Zero)
			{
				if (oldObj != IntPtr.Zero) Win32.SelectObject(mdc, oldObj);
				if (dib != IntPtr.Zero) Win32.DeleteObject(dib);
				Win32.DeleteDC(mdc);
			}
			if (sdc != IntPtr.Zero)
				Win32.ReleaseDC(IntPtr.Zero, sdc);
		}
	}

	private static bool HasNonBlackPixels(uint* bits, int stridePx, int cx, int cy, int cw, int ch)
	{
		int stepY = Math.Max(1, ch / 32);
		int stepX = Math.Max(1, cw / 32);
		for (int y = 0; y < ch; y += stepY)
		{
			uint* row = bits + (long) (cy + y) * stridePx + cx;
			for (int x = 0; x < cw; x += stepX)
			{
				if ((row[x] & 0x00FFFFFFu) != 0)
					return true;
			}
		}
		return false;
	}
}
