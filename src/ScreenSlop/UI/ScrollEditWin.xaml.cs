using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenSlop.Annotations;
using ScreenSlop.Capture;
using ScreenSlop.Native;

namespace ScreenSlop.UI;

public sealed class ScrollSurface : FrameworkElement
{
	public ScrollEditWin? Owner { get; set; }

	public ScrollSurface()
	{
		SnapsToDevicePixels = true;
	}

	protected override void OnRender(DrawingContext dc) => Owner?.DrawCanvas(dc);
}

public partial class ScrollEditWin : Window
{
	private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
	private static readonly List<ScrollEditWin> OpenWindows = new();
	internal static bool HasOpenWindows => OpenWindows.Count != 0;
	private static readonly int[] ZoomSnaps = [10, 25, 33, 50, 67, 75, 100, 125, 150, 200, 300, 400];

	private static readonly SolidColorBrush CropDimBrush = Frozen(Color.FromArgb(132, 0, 0, 0));
	private static readonly SolidColorBrush AccentBrush = Frozen(Color.FromRgb(0, 120, 212));
	private static readonly SolidColorBrush CanvasFrameBrush = Frozen(Color.FromArgb(90, 130, 140, 156));

	internal readonly record struct HistEntry(Shot Shot, List<AnnItem> Items);

	private IntPtr _hwnd;
	private Shot _shot;
	private string _linkedFilePath = "";
	private Task<string>? _linkedSaveTask;
	private double _zoom = 1.0;
	private readonly ScaleTransform _zoomSc = new(1.0, 1.0);
	private bool _syncingZoom;
	private bool _canvasReady;
	private bool _heroCloaked;

	private bool _cropping;
	private PxRect _crop;

	// 0=none, 1=panScroll, 2=drawAnn, 3=moveAnn, 4=resizeAnn, 5=newCrop, 6=moveCrop, 7=resizeCrop
	private int _dragMode;
	private int _downPxX, _downPxY;
	private Point _panDownVp;
	private double _panStartH, _panStartV;
	private bool _midPanning;
	private Point _midDownVp;
	private double _midStartH, _midStartV;
	private bool _spaceHeld;
	private PxRect _origCrop;
	private int _cropDir;

	private ToolKind _tool = ToolKind.None;
	private Color _curColor = Color.FromRgb(229, 57, 53);
	private int _strokeW = 3;
	private int _fontSz = 18;
	private int _mosBrush = 24;
	private int _mosBlock = 12;
	private MosKind _mosKind = MosKind.Pixel;
	private bool _mosRect;
	private bool _isDark = true;

	private readonly List<AnnItem> _items = new();
	private readonly Stack<HistEntry> _undo = new();
	private readonly Stack<HistEntry> _redo = new();
	private AnnItem? _active;
	private AnnItem? _creating;
	private int _annHandle = -1;
	private TextAnn? _editingTxt;
	private int _txtPxX, _txtPxY;

	private static SolidColorBrush Frozen(Color c)
	{
		var b = new SolidColorBrush(c);
		b.Freeze();
		return b;
	}

	public static void Open(
		Shot shot,
		IntPtr targetMon = default,
		string? savedPath = null,
		Task<string>? saveTask = null,
		PxRect launchFromGlobalPx = default,
		bool fromWhiteRim = false,
		Action? onFirstFrame = null)
	{
		var win = new ScrollEditWin(shot, targetMon)
		{
			_linkedFilePath = savedPath ?? "",
			_linkedSaveTask = saveTask
		};
		OpenWindows.Add(win);

		if (!launchFromGlobalPx.Empty && (App.TryInst?.Config.AnimUi ?? true) && win.TryStartHeroLaunch(launchFromGlobalPx, fromWhiteRim, targetMon, onFirstFrame))
			return;

		onFirstFrame?.Invoke();
		win.Show();
		win.Activate();
	}

	internal static unsafe void OpenFromRaw(
		RawBuf raw,
		int w,
		int h,
		int stride,
		PxRect globalRc,
		string? savedPath = null,
		Task<string>? saveTask = null,
		PxRect launchFromGlobalPx = default,
		bool fromWhiteRim = false,
		Action? onFirstFrame = null,
		RawBuf? hdrRaw = null,
		int hdrStride = 0,
		float hdrSdrWhite = 1.0f)
	{
		w = Math.Max(1, w);
		h = Math.Max(1, h);
		var pt = new Win32.POINT { X = globalRc.X + w / 2, Y = globalRc.Y + h / 2 };
		IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
		double sc = 1.0;
		if (hMon != IntPtr.Zero && Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
			sc = dx / 96.0;

		var ownedHdr = hdrRaw?.AddRef();
		var shot = Shot.FromStandalonePtr(raw.Ptr, w, h, stride, globalRc.X, globalRc.Y, sc, hMon,
			ownedHdr: ownedHdr, hdrStride: hdrStride, hdrSdrWhite: hdrSdrWhite);
		Open(shot, hMon, savedPath, saveTask, launchFromGlobalPx, fromWhiteRim, onFirstFrame);
	}

	internal static unsafe void OpenFromBitmap(
		BitmapSource bmp,
		PxRect globalRc,
		string? savedPath = null,
		Task<string>? saveTask = null,
		PxRect launchFromGlobalPx = default,
		bool fromWhiteRim = false,
		Action? onFirstFrame = null,
		RawBuf? hdrRaw = null,
		int hdrStride = 0,
		float hdrSdrWhite = 1.0f)
	{
		int w = Math.Max(1, bmp.PixelWidth);
		int h = Math.Max(1, bmp.PixelHeight);
		int stride = w * 4;
		var src = bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Pbgra32
			? bmp
			: new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);

		var pt = new Win32.POINT { X = globalRc.X + w / 2, Y = globalRc.Y + h / 2 };
		IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
		double sc = 1.0;
		if (hMon != IntPtr.Zero && Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
			sc = dx / 96.0;

		using var raw = RawBuf.Rent(h * stride);
		src.CopyPixels(Int32Rect.Empty, raw.Handle, raw.Length, stride);
		var ownedHdr = hdrRaw?.AddRef();
		var shot = Shot.FromStandalonePtr(raw.Ptr, w, h, stride, globalRc.X, globalRc.Y, sc, hMon,
			ownedHdr: ownedHdr, hdrStride: hdrStride, hdrSdrWhite: hdrSdrWhite);
		Open(shot, hMon, savedPath, saveTask, launchFromGlobalPx, fromWhiteRim, onFirstFrame);
	}

	public static void SyncAllCaptureAffinity(bool exclude)
	{
		foreach (var w in OpenWindows)
			if (w._hwnd != IntPtr.Zero)
				Win32.SetExcludeFromCapture(w._hwnd, exclude);
	}

	public static void ApplyAllThemes(bool dark)
	{
		foreach (var w in OpenWindows)
			w.ApplyEditorTheme(dark);
	}

	public static void ApplyAllLang()
	{
		foreach (var w in OpenWindows)
			w.ApplyLang();
	}

	public static void CloseAll()
	{
		foreach (var w in OpenWindows.ToArray())
			w.Close();
		OpenWindows.Clear();
	}

	private ScrollEditWin(Shot shot, IntPtr targetMon)
	{
		_shot = shot;
		_crop = new PxRect(0, 0, shot.W, shot.H);

		InitializeComponent();
		Surface.Owner = this;
		ZoomStage.LayoutTransform = _zoomSc;

		if (App.TryInst?.TrayIcon != null)
			Icon = App.TryInst.TrayIcon.IconImage;

		PositionWindowForShot(targetMon);
		LoadPrefs();
		SetupToolsUi();
		ApplyEditorTheme(App.TryInst?.IsDarkTheme ?? true);
		ApplyLang();

		Loaded += (_, _) =>
		{
			EnsureInitialCanvasReady();
			if (!_heroCloaked)
				Focus();
		};

		Closed += (_, _) =>
		{
			_deleteArmTimer?.Stop();
			OpenWindows.Remove(this);
			var deadShots = new HashSet<Shot> { _shot };
			foreach (var h in _undo) deadShots.Add(h.Shot);
			foreach (var h in _redo) deadShots.Add(h.Shot);
			_items.Clear();
			_undo.Clear();
			_redo.Clear();
			foreach (var s in deadShots) s.Release();
			App.TryInst?.NotifyActivity();
		};
	}

	protected override void OnSourceInitialized(EventArgs e)
	{
		base.OnSourceInitialized(e);
		_hwnd = new WindowInteropHelper(this).Handle;
		SyncDwmTitlebar(_isDark);
		if (App.TryInst != null)
			Win32.SetExcludeFromCapture(_hwnd, App.TryInst.Config.ExcludeSelf);
	}

	private void EnsureInitialCanvasReady()
	{
		if (_canvasReady) return;
		_canvasReady = true;
		RefreshCanvasMetrics();
		InitComfortableZoom();
	}

	private static PxRect ScreenRectOf(Visual v, double dipW, double dipH)
	{
		Point p0 = v.PointToScreen(new Point(0, 0));
		Point p1 = v.PointToScreen(new Point(Math.Max(1.0, dipW), Math.Max(1.0, dipH)));
		int x = (int) Math.Round(Math.Min(p0.X, p1.X));
		int y = (int) Math.Round(Math.Min(p0.Y, p1.Y));
		int w = Math.Max(1, (int) Math.Round(Math.Abs(p1.X - p0.X)));
		int h = Math.Max(1, (int) Math.Round(Math.Abs(p1.Y - p0.Y)));
		return new PxRect(x, y, w, h);
	}

	private static BitmapSource? BakeStripBitmap(FrameworkElement el, double ws)
	{
		double aw = el.ActualWidth;
		double ah = el.ActualHeight;
		if (aw < 4 || ah < 4) return null;

		int pw = Math.Clamp((int) Math.Round(aw * ws), 4, 8192);
		int ph = Math.Clamp((int) Math.Round(ah * ws), 4, 1024);

		var vb = new VisualBrush(el)
		{
			Stretch = Stretch.Fill,
			AlignmentX = AlignmentX.Left,
			AlignmentY = AlignmentY.Top,
			ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
			Viewbox = new Rect(0, 0, 1, 1)
		};
		var dv = new DrawingVisual();
		using (var dc = dv.RenderOpen())
			dc.DrawRectangle(vb, null, new Rect(0, 0, aw, ah));

		var rtb = new RenderTargetBitmap(pw, ph, 96.0 * (pw / aw), 96.0 * (ph / ah), PixelFormats.Pbgra32);
		rtb.Render(dv);
		rtb.Freeze();
		return rtb;
	}

	private bool TryStartHeroLaunch(PxRect startGlobalPx, bool fromWhiteRim, IntPtr targetMon, Action? onFirstFrame)
	{
		try
		{
			_hwnd = new WindowInteropHelper(this).EnsureHandle();
			if (_hwnd == IntPtr.Zero) return false;

			int dis = 1;
			Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, ref dis, sizeof(int));
			Win32.SetCloak(_hwnd, true);
			_heroCloaked = true;

			Show();
			UpdateLayout();
			EnsureInitialCanvasReady();
			UpdateLayout();

			if (RootGrid.ActualWidth < 32 || RootGrid.ActualHeight < 32 || PresentationSource.FromVisual(RootGrid) == null)
			{
				onFirstFrame?.Invoke();
				RevealAfterHeroLaunch();
				return true;
			}

			if (Win32.DwmGetWindowAttribute(_hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT extRc, Marshal.SizeOf<Win32.RECT>()) != 0 || extRc.W < 32)
				Win32.GetWindowRect(_hwnd, out extRc);

			var winFramePx = new PxRect(extRc.Left, extRc.Top, Math.Max(32, extRc.W), Math.Max(32, extRc.H));
			var clientPx = ScreenRectOf(RootGrid, RootGrid.ActualWidth, RootGrid.ActualHeight);
			var viewportPx = ScreenRectOf(CanvasScroll, CanvasScroll.ViewportWidth, CanvasScroll.ViewportHeight);
			var imagePx = ScreenRectOf(Surface, Surface.Width, Surface.Height);

			double ws = Math.Max(0.5, clientPx.W / Math.Max(1.0, RootGrid.ActualWidth));
			var topBmp = BakeStripBitmap(TopToolbarBd, ws);
			var botBmp = BakeStripBitmap(BottomStatusBd, ws);
			Color bodyBg = (CanvasScroll.Background as SolidColorBrush)?.Color
				?? (_isDark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(243, 243, 243));

			IntPtr hMon = targetMon != IntPtr.Zero
				? targetMon
				: Win32.MonitorFromPoint(new Win32.POINT { X = winFramePx.X + winFramePx.W / 2, Y = winFramePx.Y + winFramePx.H / 2 }, Win32.MONITOR_DEFAULTTONEAREST);

			var metrics = new EditorLaunchAnim.TargetMetrics(
				hMon, winFramePx, clientPx, viewportPx, imagePx,
				topBmp, TopToolbarBd.ActualHeight,
				botBmp, BottomStatusBd.ActualHeight,
				bodyBg, _shot.Bmp, _isDark, Title, Icon);

			EditorLaunchAnim.Play(startGlobalPx, fromWhiteRim, this, in metrics, onFirstFrame, RevealAfterHeroLaunch);
			return true;
		}
		catch
		{
			onFirstFrame?.Invoke();
			RevealAfterHeroLaunch();
			return true;
		}
	}

	private void RevealAfterHeroLaunch()
	{
		if (!_heroCloaked) return;
		_heroCloaked = false;
		if (_hwnd != IntPtr.Zero && IsLoaded)
		{
			Win32.SetCloak(_hwnd, false);
			Activate();
			Focus();
			int en = 0;
			Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, ref en, sizeof(int));
		}
	}

	private void SyncDwmTitlebar(bool dark)
	{
		if (_hwnd == IntPtr.Zero) return;
		int flag = dark ? 1 : 0;
		Win32.DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref flag, sizeof(int));
	}

	private void PositionWindowForShot(IntPtr hMon)
	{
		if (hMon == IntPtr.Zero)
			hMon = Win32.MonitorFromPoint(new Win32.POINT { X = _shot.Vx, Y = _shot.Vy }, Win32.MONITOR_DEFAULTTOPRIMARY);

		var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
		if (!Win32.GetMonitorInfo(hMon, ref mi))
		{
			WindowStartupLocation = WindowStartupLocation.CenterScreen;
			return;
		}

		double sc = 1.0;
		if (Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
			sc = dx / 96.0;

		double workL = mi.rcWork.Left / sc;
		double workT = mi.rcWork.Top / sc;
		double workW = Math.Max(720, mi.rcWork.W / sc);
		double workH = Math.Max(500, mi.rcWork.H / sc);

		double naturalW = _shot.W / sc + 140;
		double naturalH = _shot.H / sc + 150;

		Width = Math.Clamp(naturalW, 780, workW * 0.86);
		Height = Math.Clamp(naturalH, 580, workH * 0.88);
		WindowStartupLocation = WindowStartupLocation.Manual;
		Left = workL + (workW - Width) * 0.5;
		Top = workT + (workH - Height) * 0.5;
	}

	internal double WinScale()
	{
		var dpi = VisualTreeHelper.GetDpi(this);
		return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
	}

	private void RefreshCanvasMetrics()
	{
		double ws = WinScale();
		double wDip = _shot.W / ws;
		double hDip = _shot.H / ws;
		ZoomStage.Width = wDip;
		ZoomStage.Height = hDip;
		Surface.Width = wDip;
		Surface.Height = hDip;
		UpdateScalingQuality();
		UpdateInfoText();
		Repaint();
	}

	private void InitComfortableZoom()
	{
		CanvasScroll.UpdateLayout();
		double availW = Math.Max(200, CanvasScroll.ViewportWidth - 56);
		double stageW = Math.Max(1, ZoomStage.Width);
		double fitW = availW / stageW;

		// Default to 100% if the capture fits horizontally; otherwise fit cleanly to window width and scroll to top
		double startZ = fitW < 1.0 ? Math.Clamp(fitW, 0.15, 1.0) : 1.0;
		SetZoom(startZ, anchorViewportPt: null);
		CanvasScroll.ScrollToVerticalOffset(0);
	}

	private void UpdateScalingQuality()
	{
		RenderOptions.SetBitmapScalingMode(Surface, _zoom >= 1.6 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
	}

	private void SetZoom(double nextZoom, Point? anchorViewportPt)
	{
		nextZoom = Math.Clamp(nextZoom, 0.10, 4.00);
		if (Math.Abs(nextZoom - _zoom) < 0.0005 && Math.Abs(_zoomSc.ScaleX - nextZoom) < 0.0005)
		{
			SyncZoomControls();
			return;
		}

		SmoothScroll.Stop(CanvasScroll);

		Point vpAnchor = anchorViewportPt ?? new Point(CanvasScroll.ViewportWidth * 0.5, CanvasScroll.ViewportHeight * 0.5);
		Point stagePt = CanvasScroll.TranslatePoint(vpAnchor, ZoomStage);
		stagePt.X = Math.Clamp(stagePt.X, 0, Math.Max(0, ZoomStage.Width));
		stagePt.Y = Math.Clamp(stagePt.Y, 0, Math.Max(0, ZoomStage.Height));

		_zoom = nextZoom;
		_zoomSc.ScaleX = nextZoom;
		_zoomSc.ScaleY = nextZoom;
		UpdateScalingQuality();
		SyncZoomControls();

		CanvasScroll.UpdateLayout();
		Point afterVp = ZoomStage.TranslatePoint(stagePt, CanvasScroll);
		double targetH = CanvasScroll.HorizontalOffset + (afterVp.X - vpAnchor.X);
		double targetV = CanvasScroll.VerticalOffset + (afterVp.Y - vpAnchor.Y);

		CanvasScroll.ScrollToHorizontalOffset(Math.Clamp(targetH, 0, Math.Max(0, CanvasScroll.ScrollableWidth)));
		CanvasScroll.ScrollToVerticalOffset(Math.Clamp(targetV, 0, Math.Max(0, CanvasScroll.ScrollableHeight)));
		Repaint();
	}

	private void FitToWidth()
	{
		CanvasScroll.UpdateLayout();
		double availW = Math.Max(120, CanvasScroll.ViewportWidth - 56);
		SetZoom(availW / Math.Max(1.0, ZoomStage.Width), null);
	}

	private void FitToWindow()
	{
		CanvasScroll.UpdateLayout();
		double availW = Math.Max(120, CanvasScroll.ViewportWidth - 56);
		double availH = Math.Max(120, CanvasScroll.ViewportHeight - 56);
		double zx = availW / Math.Max(1.0, ZoomStage.Width);
		double zy = availH / Math.Max(1.0, ZoomStage.Height);
		SetZoom(Math.Min(zx, zy), null);
		CanvasScroll.ScrollToVerticalOffset(0);
	}

	private void SyncZoomControls()
	{
		int pct = (int) Math.Round(_zoom * 100.0);
		_syncingZoom = true;
		SldZoom.Value = Math.Clamp(pct, SldZoom.Minimum, SldZoom.Maximum);
		BtZoomReset.Content = $"{pct}%";
		_syncingZoom = false;
		UpdateInfoText();
	}

	private void UpdateInfoText()
	{
		if (TxtInfo == null) return;
		TxtInfo.Text = _cropping && !_crop.Empty
			? $"{_shot.W} × {_shot.H} px  →  {_crop.W} × {_crop.H} px"
			: $"{_shot.W} × {_shot.H} px";
	}

	private void OnViewportPreviewWheel(object sender, MouseWheelEventArgs e)
	{
		if (e.Delta == 0) return;

		if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
		{
			double factor = e.Delta > 0 ? 1.15 : (1.0 / 1.15);
			double next = _zoom * Math.Pow(factor, Math.Abs(e.Delta) / 120.0);
			// Snap cleanly onto 100% when passing right through 1:1
			if ((_zoom < 0.995 && next > 0.96 && next < 1.05) || (_zoom > 1.005 && next < 1.04 && next > 0.95))
				next = 1.0;

			SetZoom(next, e.GetPosition(CanvasScroll));
			e.Handled = true;
			return;
		}

		if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
		{
			SmoothScroll.Stop(CanvasScroll);
			double step = -e.Delta * (78.0 / 120.0);
			CanvasScroll.ScrollToHorizontalOffset(Math.Clamp(CanvasScroll.HorizontalOffset + step, 0, Math.Max(0, CanvasScroll.ScrollableWidth)));
			e.Handled = true;
		}
	}

	private (int X, int Y) StageToPx(Point stageDip)
	{
		double ws = WinScale();
		return (Math.Clamp((int) Math.Round(stageDip.X * ws), 0, _shot.W),
				Math.Clamp((int) Math.Round(stageDip.Y * ws), 0, _shot.H));
	}

	private int HandleTolPx()
		=> Math.Max(5, (int) Math.Round((7.0 * WinScale()) / Math.Clamp(_zoom, 0.15, 2.5)));

	private void Repaint() => Surface.InvalidateVisual();

	internal void DrawCanvas(DrawingContext dc)
	{
		double ws = WinScale();
		Rect full = new(0, 0, _shot.W / ws, _shot.H / ws);

		dc.DrawImage(_shot.Bmp, full);

		foreach (var it in _items)
			it.Draw(dc, _shot, ws);

		double u = 1.0 / Math.Clamp(_zoom, 0.20, 2.5);

		if (_cropping && !_crop.Empty)
		{
			Rect b = _crop.ToDip(ws);
			if (b.Top > 0) dc.DrawRectangle(CropDimBrush, null, new Rect(0, 0, full.Width, b.Top));
			if (b.Bottom < full.Height) dc.DrawRectangle(CropDimBrush, null, new Rect(0, b.Bottom, full.Width, full.Height - b.Bottom));
			if (b.Left > 0) dc.DrawRectangle(CropDimBrush, null, new Rect(0, b.Top, b.Left, b.Height));
			if (b.Right < full.Width) dc.DrawRectangle(CropDimBrush, null, new Rect(b.Right, b.Top, full.Width - b.Right, b.Height));

			var cropPen = new Pen(AccentBrush, 1.6 * u);
			cropPen.Freeze();
			dc.DrawRectangle(null, cropPen, b);

			double hs = 4.0 * u;
			var hPen = new Pen(AccentBrush, 1.3 * u);
			hPen.Freeze();
			foreach (var (hx, hy) in AnnotUi.CropHandlePts(_crop))
				dc.DrawRectangle(Brushes.White, hPen, new Rect(hx / ws - hs, hy / ws - hs, hs * 2, hs * 2));
		}
		else
		{
			var borderPen = new Pen(CanvasFrameBrush, 1.0 * u);
			borderPen.Freeze();
			dc.DrawRectangle(null, borderPen, full);
			_active?.DrawHandles(dc, ws, u);
		}
	}

	private int HitCropHandle(int px, int py)
	{
		int t = HandleTolPx();
		var pts = AnnotUi.CropHandlePts(_crop);
		for (int i = 0; i < 8; i++)
			if (Math.Abs(px - pts[i].X) <= t && Math.Abs(py - pts[i].Y) <= t)
				return i;
		return -1;
	}

	private void OnViewportPreviewMouseDown(object sender, MouseButtonEventArgs e)
	{
		if (e.ChangedButton != MouseButton.Middle) return;

		if (IsNumBoxFocused())
			Focus();

		SmoothScroll.Stop(CanvasScroll);
		_midPanning = true;
		_midDownVp = e.GetPosition(CanvasScroll);
		_midStartH = CanvasScroll.HorizontalOffset;
		_midStartV = CanvasScroll.VerticalOffset;
		CanvasScroll.ForceCursor = true;
		CanvasScroll.Cursor = Cursors.ScrollAll;
		CanvasScroll.CaptureMouse();
		e.Handled = true;
	}

	private void OnViewportPreviewMouseMove(object sender, MouseEventArgs e)
	{
		if (!_midPanning) return;
		if (e.MiddleButton != MouseButtonState.Pressed)
		{
			EndMiddlePan();
			return;
		}

		Point cur = e.GetPosition(CanvasScroll);
		double dx = cur.X - _midDownVp.X;
		double dy = cur.Y - _midDownVp.Y;
		CanvasScroll.ScrollToHorizontalOffset(Math.Clamp(_midStartH - dx, 0, Math.Max(0, CanvasScroll.ScrollableWidth)));
		CanvasScroll.ScrollToVerticalOffset(Math.Clamp(_midStartV - dy, 0, Math.Max(0, CanvasScroll.ScrollableHeight)));
		e.Handled = true;
	}

	private void OnViewportPreviewMouseUp(object sender, MouseButtonEventArgs e)
	{
		if (!_midPanning || e.ChangedButton != MouseButton.Middle) return;
		EndMiddlePan();
		e.Handled = true;
	}

	private void OnViewportLostCapture(object sender, MouseEventArgs e)
	{
		if (_midPanning && !CanvasScroll.IsMouseCaptured)
			EndMiddlePan();
	}

	private void EndMiddlePan()
	{
		_midPanning = false;
		if (CanvasScroll.IsMouseCaptured)
			CanvasScroll.ReleaseMouseCapture();
		CanvasScroll.ForceCursor = false;
		CanvasScroll.Cursor = null;
		UpdateStageCursor(StageToPx(Mouse.GetPosition(ZoomStage)));
	}

	private void BeginHandPan(MouseEventArgs e)
	{
		SmoothScroll.Stop(CanvasScroll);
		_dragMode = 1;
		_panDownVp = e.GetPosition(CanvasScroll);
		_panStartH = CanvasScroll.HorizontalOffset;
		_panStartV = CanvasScroll.VerticalOffset;
		ZoomStage.Cursor = Cursors.ScrollAll;
		ZoomStage.CaptureMouse();
	}

	private void OnStageRightDown(object sender, MouseButtonEventArgs e)
	{
		if (InlineTxt.Visibility == Visibility.Visible)
		{
			CommitInlineText();
			Focus();
			Repaint();
			e.Handled = true;
			return;
		}
		if (_cropping)
		{
			ExitCropMode();
			e.Handled = true;
			return;
		}
		if (_tool != ToolKind.None || _active != null)
		{
			_tool = ToolKind.None;
			_active = null;
			RefreshToolVisuals();
			Repaint();
			e.Handled = true;
		}
	}

	private void OnStageLeftDown(object sender, MouseButtonEventArgs e)
	{
		if (!ReferenceEquals(e.OriginalSource, ZoomStage)) return;
		var (px, py) = StageToPx(e.GetPosition(ZoomStage));

		if (IsNumBoxFocused())
			Focus();

		if (InlineTxt.Visibility == Visibility.Visible)
		{
			CommitInlineText();
			Focus();
			Repaint();
		}

		if (_spaceHeld)
		{
			BeginHandPan(e);
			e.Handled = true;
			return;
		}

		if (e.ClickCount == 2 && !_cropping)
		{
			for (int i = _items.Count - 1; i >= 0; i--)
			{
				if (_items[i] is TextAnn ta && ta.HitBody(px, py, HandleTolPx()))
				{
					_active = null;
					OpenInlineText(ta.X, ta.Y, ta);
					e.Handled = true;
					return;
				}
			}
		}

		_downPxX = px;
		_downPxY = py;

		if (_cropping)
		{
			int ch = HitCropHandle(px, py);
			if (ch >= 0)
			{
				_cropDir = ch;
				_origCrop = _crop;
				_dragMode = 7;
			}
			else if (_crop.Contains(px, py))
			{
				_origCrop = _crop;
				_dragMode = 6;
			}
			else
			{
				_crop = new PxRect(px, py, 1, 1);
				_dragMode = 5;
			}
			ZoomStage.CaptureMouse();
			e.Handled = true;
			return;
		}

		if (_active != null)
		{
			int ah = _active.HitHandle(px, py, HandleTolPx());
			if (ah >= 0)
			{
				PushUndo();
				_annHandle = ah;
				_dragMode = 4;
				ZoomStage.CaptureMouse();
				e.Handled = true;
				return;
			}
		}

		for (int i = _items.Count - 1; i >= 0; i--)
		{
			if (_items[i].HitBody(px, py, HandleTolPx()))
			{
				_active = _items[i];
				SyncFromActive(_active);
				PushUndo();
				_dragMode = 3;
				RefreshToolVisuals();
				Repaint();
				ZoomStage.CaptureMouse();
				e.Handled = true;
				return;
			}
		}

		_active = null;
		RefreshToolVisuals();

		if (_tool != ToolKind.None)
		{
			if (_tool == ToolKind.Text)
			{
				OpenInlineText(px, py, null);
				e.Handled = true;
				return;
			}

			_creating = CreateNewItem(px, py);
			if (_creating != null)
			{
				PushUndo();
				_items.Add(_creating);
				_dragMode = 2;
				ZoomStage.CaptureMouse();
				Repaint();
				e.Handled = true;
				return;
			}
		}

		// Default hand/pan mode when dragging on empty canvas with ToolKind.None
		BeginHandPan(e);
		e.Handled = true;
	}

	private void OnStageMouseMove(object sender, MouseEventArgs e)
	{
		var (px, py) = StageToPx(e.GetPosition(ZoomStage));

		switch (_dragMode)
		{
			case 0:
				UpdateStageCursor((px, py));
				break;

			case 1:
				Point curVp = e.GetPosition(CanvasScroll);
				double dx = curVp.X - _panDownVp.X;
				double dy = curVp.Y - _panDownVp.Y;
				CanvasScroll.ScrollToHorizontalOffset(Math.Clamp(_panStartH - dx, 0, Math.Max(0, CanvasScroll.ScrollableWidth)));
				CanvasScroll.ScrollToVerticalOffset(Math.Clamp(_panStartV - dy, 0, Math.Max(0, CanvasScroll.ScrollableHeight)));
				break;

			case 2:
				_creating?.DragCreate(px, py);
				Repaint();
				break;

			case 3:
				if (_active != null)
				{
					_active.MoveBy(px - _downPxX, py - _downPxY);
					_downPxX = px;
					_downPxY = py;
					Repaint();
				}
				break;

			case 4:
				_active?.MoveHandle(_annHandle, px, py);
				Repaint();
				break;

			case 5:
				_crop = PxRect.FromPts(_downPxX, _downPxY, px, py).Clamp(_shot.W, _shot.H);
				UpdateInfoText();
				Repaint();
				break;

			case 6:
				int nx = Math.Clamp(_origCrop.X + (px - _downPxX), 0, _shot.W - _origCrop.W);
				int ny = Math.Clamp(_origCrop.Y + (py - _downPxY), 0, _shot.H - _origCrop.H);
				_crop = new PxRect(nx, ny, _origCrop.W, _origCrop.H);
				UpdateInfoText();
				Repaint();
				break;

			case 7:
				_crop = AnnotUi.ApplyCropResize(_origCrop, _cropDir, px, py).Clamp(_shot.W, _shot.H);
				UpdateInfoText();
				Repaint();
				break;
		}
	}

	private void OnStageLeftUp(object sender, MouseButtonEventArgs e)
	{
		if (_dragMode == 0) return;
		int mode = _dragMode;
		_dragMode = 0;
		if (ZoomStage.IsMouseCaptured)
			ZoomStage.ReleaseMouseCapture();

		if (mode == 2)
		{
			if (_creating != null && _creating.IsDegenerate())
			{
				_items.Remove(_creating);
				if (_undo.Count > 0) _undo.Pop();
			}
			_creating = null;
			SyncUndoButtons();
		}
		else if (mode == 5 && (_crop.W < 8 || _crop.H < 8))
		{
			_crop = new PxRect(0, 0, _shot.W, _shot.H);
			UpdateInfoText();
		}

		UpdateStageCursor(StageToPx(e.GetPosition(ZoomStage)));
		Repaint();
	}

	private void UpdateStageCursor((int X, int Y) p)
	{
		if (_spaceHeld)
		{
			ZoomStage.Cursor = Cursors.Hand;
			return;
		}
		if (_cropping)
		{
			int ch = HitCropHandle(p.X, p.Y);
			ZoomStage.Cursor = ch switch
			{
				0 or 4 => Cursors.SizeNWSE,
				2 or 6 => Cursors.SizeNESW,
				1 or 5 => Cursors.SizeNS,
				3 or 7 => Cursors.SizeWE,
				_ => _crop.Contains(p.X, p.Y) ? Cursors.SizeAll : Cursors.Cross
			};
			return;
		}
		if (_active != null && _active.HitHandle(p.X, p.Y, HandleTolPx()) >= 0)
		{
			ZoomStage.Cursor = Cursors.Hand;
			return;
		}
		for (int i = _items.Count - 1; i >= 0; i--)
		{
			if (_items[i].HitBody(p.X, p.Y, HandleTolPx()))
			{
				ZoomStage.Cursor = Cursors.SizeAll;
				return;
			}
		}
		ZoomStage.Cursor = _tool switch
		{
			ToolKind.None => (CanvasScroll.ScrollableHeight > 0 || CanvasScroll.ScrollableWidth > 0) ? Cursors.Hand : Cursors.Arrow,
			ToolKind.Text => Cursors.IBeam,
			_ => Cursors.Cross
		};
	}
}
