using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

using ScreenSlop.Capture;
using ScreenSlop.Native;

namespace ScreenSlop.UI;

internal sealed class EditorLaunchAnim
{
	private const double DurationSec = 0.44;
	private static readonly BitmapSource WinShadowTex = BakeWin11ShadowNineSlice();

	private HwndSource? _src;
	private IntPtr _hwnd;
	private IntPtr _origProc;
	private Win32.WndProcDelegate? _subDel;

	private readonly ScrollEditWin _targetWin;
	private Action? _onFirstFrame;
	private readonly Action _revealTarget;
	private readonly Canvas _root;
	private readonly Grid _shellUnit;
	private readonly Grid _shellShadow;
	private readonly ScaleTransform _shellSc = new(1, 1);
	private readonly TranslateTransform _shellTr = new();

	private readonly Canvas _heroClipBox;
	private readonly RectangleGeometry _heroClipGeo = new();
	private readonly RectangleGeometry _heroImgClip = new();
	private readonly Image _heroImg;
	private readonly Border? _rimOverlay;

	private readonly Rect _startClip;
	private readonly Rect _endClip;
	private readonly Rect _endWin;
	private readonly double _sRelX, _sRelY, _sImgW, _sImgH;
	private readonly double _eRelX, _eRelY, _eImgW, _eImgH;
	private readonly double _startOuterRad;
	private readonly double _startInnerRad;
	private readonly double _baseShadowOp;

	private long _startTicks;
	private Clock? _keepAliveClock;
	private bool _active;
	private int _warmupFrames;
	private int _handoffFrames;

	internal readonly record struct TargetMetrics(
		IntPtr HMon,
		PxRect WinFramePx,
		PxRect ClientPx,
		PxRect ViewportPx,
		PxRect ImagePx,
		BitmapSource? TopBarBmp,
		double TopBarDipH,
		BitmapSource? BottomBarBmp,
		double BottomBarDipH,
		Color BodyBg,
		BitmapSource HeroBmp,
		bool IsDark,
		string TitleText,
		ImageSource? AppIcon);

	public static void Play(
		PxRect startGlobalPx,
		bool fromWhiteRim,
		ScrollEditWin targetWin,
		in TargetMetrics m,
		Action? onFirstFrame,
		Action revealTarget)
	{
		var anim = new EditorLaunchAnim(startGlobalPx, fromWhiteRim, targetWin, in m, onFirstFrame, revealTarget);
		anim.Start();
	}

	private EditorLaunchAnim(
		PxRect startGlobalPx,
		bool fromWhiteRim,
		ScrollEditWin targetWin,
		in TargetMetrics m,
		Action? onFirstFrame,
		Action revealTarget)
	{
		_targetWin = targetWin;
		_onFirstFrame = onFirstFrame;
		_revealTarget = revealTarget;
		_baseShadowOp = m.IsDark ? 1.0 : 0.78;

		int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
		int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
		int vr = vx + Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
		int vb = vy + Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

		var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
		if (m.HMon == IntPtr.Zero || !Win32.GetMonitorInfo(m.HMon, ref mi))
		{
			mi.rcMonitor = new Win32.RECT { Left = vx, Top = vy, Right = vr, Bottom = vb };
		}
		else
		{
			const int pad = 64;
			int uL = Math.Max(vx, Math.Min(mi.rcMonitor.Left, Math.Min(startGlobalPx.X, m.WinFramePx.X) - pad));
			int uT = Math.Max(vy, Math.Min(mi.rcMonitor.Top, Math.Min(startGlobalPx.Y, m.WinFramePx.Y) - pad));
			int uR = Math.Min(vr, Math.Max(mi.rcMonitor.Right, Math.Max(startGlobalPx.X + startGlobalPx.W, m.WinFramePx.X + m.WinFramePx.W) + pad));
			int uB = Math.Min(vb, Math.Max(mi.rcMonitor.Bottom, Math.Max(startGlobalPx.Y + startGlobalPx.H, m.WinFramePx.Y + m.WinFramePx.H) + pad));
			mi.rcMonitor = new Win32.RECT { Left = uL, Top = uT, Right = uR, Bottom = uB };
		}

		int monL = mi.rcMonitor.Left;
		int monT = mi.rcMonitor.Top;
		int monW = Math.Max(64, mi.rcMonitor.W);
		int monH = Math.Max(64, mi.rcMonitor.H);

		double monScale = 1.0;
		if (m.HMon != IntPtr.Zero && Win32.GetDpiForMonitor(m.HMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
			monScale = dx / 96.0;

		_root = new Canvas
		{
			Background = null,
			ClipToBounds = true,
			SnapsToDevicePixels = false,
			UseLayoutRounding = false
		};

		var p = new HwndSourceParameters("ScreenSlopEditorLaunch")
		{
			PositionX = monL,
			PositionY = monT,
			Width = monW,
			Height = monH,
			WindowStyle = unchecked((int) Win32.WS_POPUP),
			ExtendedWindowStyle = (int) (Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT),
			UsesPerPixelOpacity = false,
			UsesPerPixelTransparency = false
		};

		_src = new HwndSource(p) { RootVisual = _root };
		_hwnd = _src.Handle;
		Win32.MarkNonRude(_hwnd);
		if (_src.CompositionTarget != null)
			_src.CompositionTarget.BackgroundColor = Colors.Transparent;

		_subDel = SubWndProc;
		_origProc = Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_subDel));

		long ex = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE).ToInt64();
		Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE,
			new IntPtr(ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT));
		Win32.SetLayeredWindowAttributes(_hwnd, 0, 255, Win32.LWA_ALPHA);

		int noBackdrop = Win32.DWMSBT_NONE, noRound = Win32.DWMWCP_DONOTROUND, noBorder = Win32.DWMWA_COLOR_NONE, ncDis = Win32.DWMNCRP_DISABLED;
		Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref noBackdrop, sizeof(int));
		Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(int));
		Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
		Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_NCRENDERING_POLICY, ref ncDis, sizeof(int));
		var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
		Win32.DwmExtendFrameIntoClientArea(_hwnd, ref margins);

		if (App.TryInst != null)
			Win32.SetExcludeFromCapture(_hwnd, App.TryInst.Config.ExcludeSelf);

		double ws = _src.CompositionTarget?.TransformToDevice.M11 ?? monScale;
		if (ws <= 0) ws = monScale;
		_root.Width = monW / ws;
		_root.Height = monH / ws;

		Rect ToLocalDip(PxRect r) => new(
			(r.X - monL) / ws,
			(r.Y - monT) / ws,
			Math.Max(1.0, r.W / ws),
			Math.Max(1.0, r.H / ws));

		_startClip = ToLocalDip(startGlobalPx);
		_endWin = ToLocalDip(m.WinFramePx);
		Rect clientDip = ToLocalDip(m.ClientPx);
		Rect vpDip = ToLocalDip(m.ViewportPx);
		Rect fullImgDip = ToLocalDip(m.ImagePx);

		Rect visImgDip = Rect.Intersect(vpDip, fullImgDip);
		if (visImgDip.IsEmpty || visImgDip.Width < 2 || visImgDip.Height < 2)
			visImgDip = vpDip;
		_endClip = visImgDip;

		int borderPx = fromWhiteRim ? Math.Max(1, (int) Math.Round(1.0 * ws)) : 0;
		int rimPadPx = fromWhiteRim ? Math.Max(2, (int) Math.Round(3.0 * ws)) : 0;
		double rimTotalDip = (borderPx + rimPadPx) / ws;

		_sRelX = rimTotalDip;
		_sRelY = rimTotalDip;
		_sImgW = Math.Max(2.0, _startClip.Width - rimTotalDip * 2.0);
		_sImgH = Math.Max(2.0, _startClip.Height - rimTotalDip * 2.0);

		_eRelX = fullImgDip.X - _endClip.X;
		_eRelY = fullImgDip.Y - _endClip.Y;
		_eImgW = fullImgDip.Width;
		_eImgH = fullImgDip.Height;

		if (fromWhiteRim)
		{
			double shortInner = Math.Min(_sImgW, _sImgH);
			_startInnerRad = Math.Clamp(shortInner * 0.28, 2.0, 6.0);
			_startOuterRad = Math.Min(10.0, _startInnerRad + rimTotalDip);
		}
		else
		{
			_startInnerRad = Math.Clamp(Math.Min(_sImgW, _sImgH) * 0.30, 2.0, 5.0);
			_startOuterRad = _startInnerRad;
		}

		_shellShadow = BuildWin11ShadowGrid(_baseShadowOp);
		var shellBody = BuildShellVisual(in m, _endWin, clientDip);

		_shellUnit = new Grid
		{
			Width = _endWin.Width,
			Height = _endWin.Height,
			IsHitTestVisible = false,
			SnapsToDevicePixels = false,
			RenderTransformOrigin = new Point(0.5, 0.5)
		};
		_shellUnit.Children.Add(_shellShadow);
		_shellUnit.Children.Add(shellBody);

		var stg = new TransformGroup();
		stg.Children.Add(_shellSc);
		stg.Children.Add(_shellTr);
		_shellUnit.RenderTransform = stg;
		Canvas.SetLeft(_shellUnit, _endWin.X);
		Canvas.SetTop(_shellUnit, _endWin.Y);
		_root.Children.Add(_shellUnit);

		_heroImg = new Image
		{
			Source = m.HeroBmp,
			Stretch = Stretch.Fill,
			Clip = _heroImgClip,
			SnapsToDevicePixels = false
		};
		RenderOptions.SetBitmapScalingMode(_heroImg, BitmapScalingMode.HighQuality);

		_heroClipBox = new Canvas
		{
			Clip = _heroClipGeo,
			SnapsToDevicePixels = false,
			IsHitTestVisible = false
		};
		if (fromWhiteRim)
		{
			_rimOverlay = new Border
			{
				Background = new SolidColorBrush(Color.FromRgb(252, 252, 254)),
				BorderBrush = new SolidColorBrush(Color.FromArgb(98, 0, 0, 0)),
				BorderThickness = new Thickness(Math.Max(1.0 / ws, borderPx / ws)),
				SnapsToDevicePixels = false
			};
			_heroClipBox.Children.Add(_rimOverlay);
		}
		_heroClipBox.Children.Add(_heroImg);
		_root.Children.Add(_heroClipBox);

		ApplyFrame(0.0);
		_root.UpdateLayout();
		Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, monL, monT, monW, monH,
			Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
	}

	private static BitmapSource BakeWin11ShadowNineSlice()
	{
		const int sz = 120;
		const double cx = 60.0;
		const double cy = 63.0;
		const double halfInner = 24.0;
		const double rad = 8.0;
		const double sigma = 7.2;
		const double maxOpacity = 0.36;

		byte[] px = new byte[sz * sz * 4];
		for (int y = 0; y < sz; y++)
		{
			double py = y + 0.5;
			for (int x = 0; x < sz; x++)
			{
				double qx = Math.Abs((x + 0.5) - cx) - halfInner;
				double qy = Math.Abs(py - cy) - halfInner;
				double outX = Math.Max(qx, 0.0);
				double outY = Math.Max(qy, 0.0);
				double sdf = Math.Sqrt(outX * outX + outY * outY) + Math.Min(Math.Max(qx, qy), 0.0) - rad;

				double z = sdf / sigma;
				double cdf = 1.0 / (1.0 + Math.Exp(1.702 * z));
				px[(y * sz + x) * 4 + 3] = (byte) Math.Clamp((int) Math.Round(255.0 * maxOpacity * cdf), 0, 255);
			}
		}

		var bmp = BitmapSource.Create(sz, sz, 96, 96, PixelFormats.Pbgra32, null, px, sz * 4);
		bmp.Freeze();
		return bmp;
	}

	private static Grid BuildWin11ShadowGrid(double opacity)
	{
		var g = new Grid
		{
			Margin = new Thickness(-28.0, -31.0, -28.0, -25.0),
			Opacity = opacity,
			IsHitTestVisible = false,
			SnapsToDevicePixels = false
		};
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40.0) });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40.0) });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40.0) });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40.0) });

		const double third = 1.0 / 3.0;
		for (int r = 0; r < 3; r++)
		{
			for (int c = 0; c < 3; c++)
			{
				var br = new ImageBrush(WinShadowTex)
				{
					ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
					Viewbox = new Rect(c * third, r * third, third, third),
					Stretch = Stretch.Fill
				};
				RenderOptions.SetBitmapScalingMode(br, BitmapScalingMode.Linear);
				br.Freeze();

				var tile = new Rectangle { Fill = br, SnapsToDevicePixels = false };
				Grid.SetRow(tile, r);
				Grid.SetColumn(tile, c);
				g.Children.Add(tile);
			}
		}
		return g;
	}

	private static Border BuildShellVisual(in TargetMetrics m, Rect winDip, Rect clientDip)
	{
		Color capBg = m.IsDark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(243, 243, 243);
		Color capFg = m.IsDark ? Color.FromRgb(240, 240, 240) : Color.FromRgb(26, 26, 26);
		Color strokeCol = m.IsDark ? Color.FromArgb(68, 255, 255, 255) : Color.FromArgb(44, 0, 0, 0);

		double capH = Math.Max(0.0, clientDip.Y - winDip.Y);
		double clientOffX = Math.Max(0.0, clientDip.X - winDip.X);

		var innerCanvas = new Canvas
		{
			Width = winDip.Width,
			Height = winDip.Height,
			Background = new SolidColorBrush(m.BodyBg),
			Clip = new RectangleGeometry(new Rect(0, 0, winDip.Width, winDip.Height), 8.0, 8.0),
			SnapsToDevicePixels = false
		};

		if (capH >= 12.0)
		{
			var capGrid = new Grid
			{
				Width = winDip.Width,
				Height = capH,
				Background = new SolidColorBrush(capBg)
			};

			var leftStack = new StackPanel
			{
				Orientation = Orientation.Horizontal,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(11, 0, 0, 0)
			};
			if (m.AppIcon != null)
			{
				leftStack.Children.Add(new Image
				{
					Source = m.AppIcon,
					Width = 16,
					Height = 16,
					Margin = new Thickness(0, 0, 8, 0),
					VerticalAlignment = VerticalAlignment.Center
				});
			}
			leftStack.Children.Add(new TextBlock
			{
				Text = m.TitleText,
				FontSize = 12,
				Foreground = new SolidColorBrush(capFg),
				VerticalAlignment = VerticalAlignment.Center
			});
			capGrid.Children.Add(leftStack);

			var rightBtns = new StackPanel
			{
				Orientation = Orientation.Horizontal,
				HorizontalAlignment = HorizontalAlignment.Right,
				VerticalAlignment = VerticalAlignment.Center,
				Opacity = 0.82
			};
			var iconFont = Application.Current?.TryFindResource("FluentIcons") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
			var glyphBrush = new SolidColorBrush(capFg);
			foreach (string gl in new[] { "\uE921", "\uE922", "\uE8BB" })
			{
				rightBtns.Children.Add(new TextBlock
				{
					FontFamily = iconFont,
					Text = gl,
					FontSize = 10,
					Width = 46,
					TextAlignment = TextAlignment.Center,
					Foreground = glyphBrush,
					VerticalAlignment = VerticalAlignment.Center
				});
			}
			capGrid.Children.Add(rightBtns);
			innerCanvas.Children.Add(capGrid);
		}

		if (m.TopBarBmp != null && m.TopBarDipH > 2.0)
		{
			var topImg = new Image
			{
				Source = m.TopBarBmp,
				Width = clientDip.Width,
				Height = m.TopBarDipH,
				Stretch = Stretch.Fill,
				SnapsToDevicePixels = false
			};
			RenderOptions.SetBitmapScalingMode(topImg, BitmapScalingMode.Linear);
			Canvas.SetLeft(topImg, clientOffX);
			Canvas.SetTop(topImg, capH);
			innerCanvas.Children.Add(topImg);
		}

		if (m.BottomBarBmp != null && m.BottomBarDipH > 2.0)
		{
			var botImg = new Image
			{
				Source = m.BottomBarBmp,
				Width = clientDip.Width,
				Height = m.BottomBarDipH,
				Stretch = Stretch.Fill,
				SnapsToDevicePixels = false
			};
			RenderOptions.SetBitmapScalingMode(botImg, BitmapScalingMode.Linear);
			Canvas.SetLeft(botImg, clientOffX);
			Canvas.SetTop(botImg, capH + clientDip.Height - m.BottomBarDipH);
			innerCanvas.Children.Add(botImg);
		}

		var shell = new Border
		{
			Width = winDip.Width,
			Height = winDip.Height,
			CornerRadius = new CornerRadius(8.0),
			BorderBrush = new SolidColorBrush(strokeCol),
			BorderThickness = new Thickness(1),
			Child = innerCanvas,
			IsHitTestVisible = false,
			SnapsToDevicePixels = false
		};
		Subpx.Begin(shell);
		return shell;
	}

	private void Start()
	{
		_startTicks = Stopwatch.GetTimestamp();
		_active = true;
		_keepAliveClock = new ParallelTimeline(TimeSpan.Zero, TimeSpan.FromSeconds(DurationSec + 0.6)).CreateClock();
		CompositionTarget.Rendering += OnFrame;
	}

	private void OnFrame(object? sender, EventArgs e)
	{
		if (!_active) return;

		if (_warmupFrames < 2)
		{
			if (++_warmupFrames < 2)
				return;

			_startTicks = Stopwatch.GetTimestamp();
			var cb = _onFirstFrame;
			_onFirstFrame = null;
			cb?.Invoke();
			return;
		}

		if (!_targetWin.IsLoaded && _handoffFrames == 0 && (Stopwatch.GetTimestamp() - _startTicks) > Stopwatch.Frequency * 2)
		{
			Dispose();
			return;
		}

		if (_handoffFrames > 0)
		{
			_shellShadow.Opacity = 0.0;
			if (--_handoffFrames <= 0)
				Dispose();
			return;
		}

		double elapsed = (Stopwatch.GetTimestamp() - _startTicks) / (double) Stopwatch.Frequency;
		double t = Math.Clamp(elapsed / DurationSec, 0.0, 1.0);
		ApplyFrame(t);

		if (t >= 1.0)
		{
			_revealTarget();
			_shellShadow.Opacity = _baseShadowOp * 0.25;
			_handoffFrames = 2;
		}
	}

	private void ApplyFrame(double t)
	{
		double k = Md3EmphasizedEase.EvalStdDecel(t);

		double scx = _startClip.X + _startClip.Width * 0.5;
		double scy = _startClip.Y + _startClip.Height * 0.5;
		double ecx = _endClip.X + _endClip.Width * 0.5;
		double ecy = _endClip.Y + _endClip.Height * 0.5;

		double ccx = scx + (ecx - scx) * k;
		double ccy = scy + (ecy - scy) * k;
		double cw = _startClip.Width + (_endClip.Width - _startClip.Width) * k;
		double ch = _startClip.Height + (_endClip.Height - _startClip.Height) * k;

		double clipX = ccx - cw * 0.5;
		double clipY = ccy - ch * 0.5;
		double outerRad = _startOuterRad * (1.0 - k);
		double innerRad = _startInnerRad * (1.0 - k);

		Canvas.SetLeft(_heroClipBox, clipX);
		Canvas.SetTop(_heroClipBox, clipY);
		_heroClipBox.Width = cw;
		_heroClipBox.Height = ch;
		_heroClipGeo.Rect = new Rect(0, 0, cw, ch);
		_heroClipGeo.RadiusX = outerRad;
		_heroClipGeo.RadiusY = outerRad;

		if (_rimOverlay != null)
		{
			_rimOverlay.Width = cw;
			_rimOverlay.Height = ch;
			_rimOverlay.CornerRadius = new CornerRadius(outerRad);
			_rimOverlay.Opacity = Math.Clamp(1.0 - k * 1.35, 0.0, 1.0);
		}

		double relX = _sRelX + (_eRelX - _sRelX) * k;
		double relY = _sRelY + (_eRelY - _sRelY) * k;
		double imgW = Math.Max(1.0, _sImgW + (_eImgW - _sImgW) * k);
		double imgH = Math.Max(1.0, _sImgH + (_eImgH - _sImgH) * k);
		Canvas.SetLeft(_heroImg, relX);
		Canvas.SetTop(_heroImg, relY);
		_heroImg.Width = imgW;
		_heroImg.Height = imgH;
		_heroImgClip.Rect = new Rect(0, 0, imgW, imgH);
		_heroImgClip.RadiusX = innerRad;
		_heroImgClip.RadiusY = innerRad;

		double endWinCx = _endWin.X + _endWin.Width * 0.5;
		double endWinCy = _endWin.Y + _endWin.Height * 0.5;
		double dCx = endWinCx - ecx;
		double dCy = endWinCy - ecy;

		double shellW = _startClip.Width + (_endWin.Width - _startClip.Width) * k;
		double shellH = _startClip.Height + (_endWin.Height - _startClip.Height) * k;
		double shellCx = ccx + dCx * k;
		double shellCy = ccy + dCy * k;

		_shellSc.ScaleX = shellW / Math.Max(1.0, _endWin.Width);
		_shellSc.ScaleY = shellH / Math.Max(1.0, _endWin.Height);
		_shellTr.X = shellCx - endWinCx;
		_shellTr.Y = shellCy - endWinCy;
		_shellUnit.Opacity = k;
	}

	private IntPtr SubWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
		=> Win32.KeepLayeredWndProc(_origProc, hwnd, msg, wParam, lParam);

	private void Dispose()
	{
		var cb = _onFirstFrame;
		_onFirstFrame = null;
		cb?.Invoke();

		if (_active)
		{
			_active = false;
			CompositionTarget.Rendering -= OnFrame;
		}
		_keepAliveClock?.Controller?.Remove();
		_keepAliveClock = null;
		_root.Children.Clear();
		if (_hwnd != IntPtr.Zero && _origProc != IntPtr.Zero)
			Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_WNDPROC, _origProc);
		Win32.UnmarkNonRude(_hwnd);
		try { _src?.Dispose(); } catch { }
		_src = null;
		_hwnd = IntPtr.Zero;
		_origProc = IntPtr.Zero;
		_subDel = null;
	}
}
