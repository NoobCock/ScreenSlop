using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using ScreenSlop.Capture;
using ScreenSlop.Config;
using ScreenSlop.Native;

namespace ScreenSlop.UI;

// shared stationary D3D9 stage per Topmost band: zero SetWindowPos spam during drag/zoom
internal sealed partial class StickerWin
{
	private const double SideGutterDip = 52.0;
	private const double VertGutterDip = 22.0;
	private const double MinZoom = 0.10;
	private const double MaxZoom = 8.00;

	internal static readonly SolidColorBrush CardPadBgBrush = MakeFrozenBrush(255, 252, 252, 254);
	internal static readonly SolidColorBrush CardPadBorderBrush = MakeFrozenBrush(72, 0, 0, 0);
	internal static readonly SolidColorBrush CardFramelessBorderBrush = MakeFrozenBrush(92, 132, 142, 158);
	private static readonly SolidColorBrush ViewportBgBrush = MakeFrozenBrush(255, 22, 24, 29);

	private static SolidColorBrush MakeFrozenBrush(byte a, byte r, byte g, byte b)
	{
		var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
		br.Freeze();
		return br;
	}

	internal static void CalcCardRadii(double vw, double vh, double pad, out double outerRad, out double innerRad)
	{
		outerRad = pad > 0 ? Math.Clamp(Math.Min(vw, vh) * 0.12 + pad * 0.75, 4.0, 11.0) : 2.0;
		innerRad = pad > 0 ? Math.Max(1.5, outerRad - pad - 0.5) : 1.5;
	}

	private StickerStageHost _host = null!;
	public IntPtr Hwnd => _host?.Hwnd ?? IntPtr.Zero;
	private int _winPxX => _host.WinPxX;
	private int _winPxY => _host.WinPxY;

	private int _cachedWorkL, _cachedWorkT, _cachedWorkR = 999999, _cachedWorkB = 999999;
	private bool _hasCachedWork;

	private readonly BitmapSource _bmp;
	private RawBuf? _hdrRaw;
	private readonly int _hdrStride;
	private readonly float _hdrSdrWhite;
	private readonly int _imgPxW, _imgPxH;
	private readonly NameFmt.CaptureMeta? _meta;

	private readonly Canvas _stage;
	private readonly Grid _cardUnit;
	private readonly Grid _shadowGrid;
	private readonly Border _cardBd;
	private readonly Canvas _viewport;
	private readonly RectangleGeometry _viewClip;
	private readonly Image _imgElem;

	private readonly ScaleTransform _wobbleSc = new(1, 1);
	private readonly RotateTransform _wobbleRot = new(0);
	private readonly TranslateTransform _wobbleTr = new(0, 0);

	private Rect _crop;
	private double _scale = 1.0;
	private int _borderDip;
	private bool _pinTop = true;
	private bool _locked;
	private bool _closing;
	private bool _cloakedWaiting;
	private StickerMesh? _settlingMesh;
	private bool _settlingControlsReady;
	private Point _redragStartMeshDip;
	private long _suppressMenuDeactivateUntil;

	private int _cardPxX, _cardPxY;

	private int _dragMode;
	private int _cropDir;
	private Point _downStageDip;
	private double _origCardDipX, _origCardDipY;
	private int _origCardPxX, _origCardPxY;
	private Rect _origCrop;
	private bool _rightArmed;
	private Win32.POINT _rightDownScreenPt;

	private StickerWin(BitmapSource bmp, NameFmt.CaptureMeta? meta, RawBuf? hdrRaw = null, int hdrStride = 0, float hdrSdrWhite = 1.0f)
	{
		_bmp = bmp;
		_hdrRaw = hdrRaw?.AddRef();
		_hdrStride = _hdrRaw != null ? hdrStride : 0;
		_hdrSdrWhite = hdrSdrWhite > 0.0f ? hdrSdrWhite : 1.0f;
		_imgPxW = Math.Max(1, bmp.PixelWidth);
		_imgPxH = Math.Max(1, bmp.PixelHeight);
		_meta = meta;
		_crop = new Rect(0, 0, _imgPxW, _imgPxH);
		_borderDip = Math.Clamp(App.TryInst?.Config.StickerBorderSize ?? 4, 0, 16);

		_shadowGrid = BuildNineSliceShadowGrid(outsetDip: 17.0, cornerSliceDip: 23.0, opacity: 1.0);

		_imgElem = new Image
		{
			Source = _bmp,
			Stretch = Stretch.Fill,
			SnapsToDevicePixels = false
		};
		RenderOptions.SetBitmapScalingMode(_imgElem, BitmapScalingMode.HighQuality);

		_viewClip = new RectangleGeometry();
		_viewport = new Canvas
		{
			Clip = _viewClip,
			Background = ViewportBgBrush,
			SnapsToDevicePixels = false
		};
		_viewport.Children.Add(_imgElem);

		_cardBd = new Border
		{
			BorderThickness = new Thickness(1),
			Child = _viewport,
			SnapsToDevicePixels = false
		};

		_cardUnit = new Grid
		{
			Background = Brushes.Transparent,
			RenderTransformOrigin = new Point(0.5, 0.5)
		};
		var tg = new TransformGroup();
		tg.Children.Add(_wobbleSc);
		tg.Children.Add(_wobbleRot);
		tg.Children.Add(_wobbleTr);
		_cardUnit.RenderTransform = tg;

		_cardUnit.Children.Add(_shadowGrid);
		_cardUnit.Children.Add(_cardBd);

		_stage = new Canvas
		{
			Background = null,
			ClipToBounds = false
		};
		_stage.Children.Add(_cardUnit);
		BuildSideIslandsAndMenu();
		WireMouse();
	}

	public static void ComputeToastStickerPlacement(
		int imgPxW, int imgPxH, int borderDip,
		Win32.POINT releaseGlobalPx, Win32.MONITORINFO mi, double monScale,
		out double fitScale, out PxRect targetCardGlobalPx,
		double grabU = 0.5, double grabV = 0.5)
	{
		int workL = mi.rcWork.Left;
		int workT = mi.rcWork.Top;
		int workW = Math.Max(320, mi.rcWork.W);
		int workH = Math.Max(240, mi.rcWork.H);

		double maxW = workW * 0.45;
		double maxH = workH * 0.45;
		fitScale = Math.Clamp(Math.Min(1.0, Math.Min(maxW / Math.Max(1, imgPxW), maxH / Math.Max(1, imgPxH))), MinZoom, 1.0);

		GetExactCardDipSize(imgPxW, imgPxH, fitScale, borderDip, monScale, out double exactDipW, out double exactDipH);
		int cardWpx = Math.Max(16, (int) Math.Round(exactDipW * monScale));
		int cardHpx = Math.Max(16, (int) Math.Round(exactDipH * monScale));

		int marginPx = (int) Math.Round(12.0 * monScale);
		int rawX = (int) Math.Round(releaseGlobalPx.X - cardWpx * Math.Clamp(grabU, 0.0, 1.0));
		int rawY = (int) Math.Round(releaseGlobalPx.Y - cardHpx * Math.Clamp(grabV, 0.0, 1.0));
		int cx = Math.Clamp(rawX, workL + marginPx, Math.Max(workL + marginPx, workL + workW - cardWpx - marginPx));
		int cy = Math.Clamp(rawY, workT + marginPx, Math.Max(workT + marginPx, workT + workH - cardHpx - marginPx));

		targetCardGlobalPx = new PxRect(cx, cy, cardWpx, cardHpx);
	}

	internal static void GetExactCardDipSize(int imgPxW, int imgPxH, double scale, int borderDip, double ws, out double cardDipW, out double cardDipH)
	{
		double s = Math.Max(0.5, ws);
		double vw = Math.Max(8.0, (imgPxW * scale) / s);
		double vh = Math.Max(8.0, (imgPxH * scale) / s);
		double ex = borderDip > 0 ? (borderDip + 1.0) * 2.0 : 2.0;
		cardDipW = vw + ex;
		cardDipH = vh + ex;
	}

	public static StickerWin SpawnCloakedAtTarget(
		BitmapSource bmp,
		double targetScale,
		PxRect targetCardGlobalPx,
		double monScale,
		NameFmt.CaptureMeta? meta = null,
		RawBuf? hdrRaw = null,
		int hdrStride = 0,
		float hdrSdrWhite = 1.0f)
	{
		_ = monScale;
		if (!bmp.IsFrozen && bmp.CanFreeze) bmp.Freeze();

		var win = new StickerWin(bmp, meta, hdrRaw, hdrStride, hdrSdrWhite)
		{
			_scale = Math.Clamp(targetScale, MinZoom, MaxZoom),
			_cardPxX = targetCardGlobalPx.X,
			_cardPxY = targetCardGlobalPx.Y,
			_cloakedWaiting = true
		};
		win._stage.Visibility = Visibility.Hidden;

		var host = GetOrCreateStage(pinTop: true, targetCardGlobalPx.X + targetCardGlobalPx.W / 2, targetCardGlobalPx.Y + targetCardGlobalPx.H / 2);
		win._host = host;
		host.AttachItem(win);
		Active.Add(win);

		win.SyncRestingLayoutAndWindow();
		host.UpdateLayout();
		host.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
		return win;
	}

	internal void BindSettlingMesh(StickerMesh mesh)
	{
		_settlingMesh = mesh;
		_settlingControlsReady = false;
		if (_closing || _host == null || _host.Hwnd == IntPtr.Zero) return;
		_cloakedWaiting = false;
		_cardUnit.Opacity = 0.0;
		_shadowGrid.Opacity = 0.0;
		_stage.Visibility = Visibility.Visible;
		SyncRestingLayoutAndWindow();
		_host.MarkLayoutDirty();
		_host.UpdateLayout();
		_host.EnsureUncloaked();
	}

	internal void ClearSettlingMesh(StickerMesh mesh)
	{
		if (ReferenceEquals(_settlingMesh, mesh))
		{
			_settlingMesh = null;
			_settlingControlsReady = false;
		}
	}

	internal void RevealControlsWhileSettling()
	{
		if (_closing || _host == null || _host.Hwnd == IntPtr.Zero || _dragMode == 4) return;
		_settlingControlsReady = true;
		_cloakedWaiting = false;
		_cardUnit.Opacity = 0.0;
		_shadowGrid.Opacity = 0.0;
		_stage.Visibility = Visibility.Visible;
		SyncRestingLayoutAndWindow();
		_host.MarkLayoutDirty();
		_host.UpdateLayout();
		_host.EnsureUncloaked();
		SetIslandsOpen(true, immediate: false);
	}

	private void FinishSettlingMeshImmediate()
	{
		var m = _settlingMesh;
		if (m == null) return;
		_settlingMesh = null;
		_settlingControlsReady = false;
		RevealFromCloak(fadeShadow: true);
		m.FinishOrAbortImmediate(revealSticker: false);
	}

	public void RevealFromCloak(bool fadeShadow = false)
	{
		if (_closing || _host == null || _host.Hwnd == IntPtr.Zero) return;
		_cloakedWaiting = false;
		_settlingMesh = null;
		_settlingControlsReady = false;
		_cardUnit.Opacity = 1.0;
		_shadowGrid.BeginAnimation(UIElement.OpacityProperty, null);
		if (fadeShadow && App.Inst.Config.AnimUi)
		{
			_shadowGrid.Opacity = 0.0;
			_shadowGrid.BeginAnimation(UIElement.OpacityProperty,
				new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = Md3DecelEase.Shared });
		}
		else
		{
			_shadowGrid.Opacity = 1.0;
		}
		_stage.Visibility = Visibility.Visible;
		SyncRestingLayoutAndWindow();
		_host.MarkLayoutDirty();
		_host.UpdateLayout();
		_host.EnsureUncloaked();
	}

	public static void Spawn(
		BitmapSource bmp,
		PxRect startGlobalPx,
		Vector pullVec = default,
		bool fromToast = false,
		NameFmt.CaptureMeta? meta = null,
		RawBuf? hdrRaw = null,
		int hdrStride = 0,
		float hdrSdrWhite = 1.0f)
	{
		if (bmp == null || bmp.PixelWidth < 1 || bmp.PixelHeight < 1) return;
		if (!bmp.IsFrozen && bmp.CanFreeze) bmp.Freeze();

		var win = new StickerWin(bmp, meta, hdrRaw, hdrStride, hdrSdrWhite);
		Active.Add(win);
		win.PresentDirectWithWobble(startGlobalPx, pullVec, fromToast);
	}

	internal static bool HasStickers => Active.Count != 0;

	public static void CloseAll()
	{
		foreach (var s in Active.ToArray())
			s.CloseImmediate();
		Active.Clear();
	}

	public static void ApplyAllLang()
	{
		foreach (var s in Active)
			s.ApplyStickerLang();
	}

	public static void ApplyAllThemes(bool dark)
	{
		foreach (var s in Active)
			s.ApplyStickerTheme(dark);
	}

	public static void CollectSnapInfo(HashSet<IntPtr> excludeHwnds, List<PxRect>? priorityLocalRects, int vx, int vy)
	{
		if (TopHost is { Hwnd: var th } && th != IntPtr.Zero) excludeHwnds.Add(th);
		if (NormalHost is { Hwnd: var nh } && nh != IntPtr.Zero) excludeHwnds.Add(nh);

		if (priorityLocalRects == null) return;
		for (int i = Active.Count - 1; i >= 0; i--)
		{
			var s = Active[i];
			if (s._closing || s._cloakedWaiting) continue;
			var rc = s.GetVisibleCardGlobalPx();
			if (!rc.Empty)
				priorityLocalRects.Add(new PxRect(rc.X - vx, rc.Y - vy, rc.W, rc.H));
		}
	}

	private void RebindStageHostForTopmost()
	{
		if (_closing) return;

		bool wasMenuOpen = IsContextMenuOpen;
		if (wasMenuOpen)
			_suppressMenuDeactivateUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;

		var oldHost = _host;
		var newHost = GetOrCreateStage(_pinTop, _cardPxX + 32, _cardPxY + 32);
		if (ReferenceEquals(oldHost, newHost)) return;

		if (_ctxPopup != null)
		{
			_ctxPopup.IsOpen = false;
			_ctxPopup = null; // drop old HwndSource owner so closing oldHost doesn't nuke PopupRoot
		}

		oldHost?.UnlinkItemWithoutDestroy(this);

		_host = newHost;
		newHost.AttachItem(this);
		SyncRestingLayoutAndWindow();
		newHost.UpdateLayout();
		newHost.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
		newHost.EnsureUncloaked();

		if (wasMenuOpen)
		{
			EnsureContextMenuBuilt();
			ApplyStickerTheme(App.TryInst?.IsDarkTheme ?? true);
			ApplyStickerLang();
			SyncMenuState();
			newHost.Activate();
			newHost.Focus();
			newHost.ActiveItem = this;
			if (_ctxPopup != null)
				_ctxPopup.IsOpen = true;
		}

		oldHost?.ScheduleDestroyIfEmpty();
	}

	private PxRect GetVisibleCardGlobalPx()
	{
		double ws = WinScale();
		GetCardSizeDip(ws, out double cw, out double ch);
		int wPx = Math.Max(1, (int) Math.Round(cw * ws));
		int hPx = Math.Max(1, (int) Math.Round(ch * ws));
		return new PxRect(_cardPxX, _cardPxY, wPx, hPx);
	}

	internal double WinScale() => _host?.Scale() ?? 1.0;

	internal bool IsScreenPointInInteractiveBounds(Win32.POINT pt)
	{
		double ws = WinScale();
		double cardL = _winPxX + Canvas.GetLeft(_cardUnit) * ws;
		double cardT = _winPxY + Canvas.GetTop(_cardUnit) * ws;
		double cardR = cardL + _cardUnit.Width * ws;
		double cardB = cardT + _cardUnit.Height * ws;

		if (pt.X >= cardL - 1.0 && pt.X <= cardR + 1.0 &&
			pt.Y >= cardT - 1.0 && pt.Y <= cardB + 1.0)
			return true;

		if (_islandsOpen)
		{
			double dockL = _winPxX + Math.Min(Canvas.GetLeft(_islandDock), Canvas.GetLeft(_hoverGap)) * ws - 3.0;
			double dockR = _winPxX + Math.Max(Canvas.GetLeft(_islandDock) + 32.0, Canvas.GetLeft(_hoverGap) + _hoverGap.Width) * ws + 3.0;
			double dockT = _winPxY + Canvas.GetTop(_hoverGap) * ws - 3.0;
			double dockB = dockT + Math.Max(110.0 * ws, _hoverGap.Height * ws) + 6.0;
			if (pt.X >= dockL && pt.X <= dockR && pt.Y >= dockT && pt.Y <= dockB)
				return true;
		}

		return false;
	}

	internal bool IsCursorInInteractiveBounds()
		=> Win32.GetCursorPos(out var pt) && ReferenceEquals(_host?.HitVisibleItem(pt), this);

	private void RaiseToFrontOfStickerBand()
	{
		int idx = Active.IndexOf(this);
		if (idx >= 0 && idx < Active.Count - 1)
		{
			Active.RemoveAt(idx);
			Active.Add(this);
		}
		_host?.BringToFront(this);
	}

	private double FrameExtraDip() => _borderDip > 0 ? (_borderDip + 1.0) * 2.0 : 2.0;

	private void GetCardSizeDip(double ws, out double cardW, out double cardH)
	{
		double vw = Math.Max(8.0, (_crop.Width * _scale) / ws);
		double vh = Math.Max(8.0, (_crop.Height * _scale) / ws);
		double ex = FrameExtraDip();
		cardW = vw + ex;
		cardH = vh + ex;
	}

	private void ApplyCardVisualMetrics(double ws)
	{
		double vw = Math.Max(8.0, (_crop.Width * _scale) / ws);
		double vh = Math.Max(8.0, (_crop.Height * _scale) / ws);
		double pad = _borderDip;
		CalcCardRadii(vw, vh, pad, out double outerRad, out double innerRad);

		_cardBd.Padding = new Thickness(pad);
		if (pad > 0)
		{
			_cardBd.Background = CardPadBgBrush;
			_cardBd.BorderBrush = CardPadBorderBrush;
		}
		else
		{
			_cardBd.Background = Brushes.Transparent;
			_cardBd.BorderBrush = CardFramelessBorderBrush;
		}
		_cardBd.CornerRadius = new CornerRadius(outerRad);

		_viewport.Width = vw;
		_viewport.Height = vh;
		_viewClip.Rect = new Rect(0, 0, vw, vh);
		_viewClip.RadiusX = innerRad;
		_viewClip.RadiusY = innerRad;

		_imgElem.Width = (_imgPxW * _scale) / ws;
		_imgElem.Height = (_imgPxH * _scale) / ws;
		Canvas.SetLeft(_imgElem, -(_crop.X * _scale) / ws);
		Canvas.SetTop(_imgElem, -(_crop.Y * _scale) / ws);

		var targetMode = _scale >= 2.25 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;
		if (RenderOptions.GetBitmapScalingMode(_imgElem) != targetMode)
			RenderOptions.SetBitmapScalingMode(_imgElem, targetMode);

		double ex = FrameExtraDip();
		_cardUnit.Width = vw + ex;
		_cardUnit.Height = vh + ex;
	}

	private void RefreshMonitorWorkBoundsCache(int refCenterPxX, int refTopPxY)
	{
		var pt = new Win32.POINT { X = refCenterPxX, Y = refTopPxY };
		IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
		var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
		if (hMon != IntPtr.Zero && Win32.GetMonitorInfo(hMon, ref mi))
		{
			_cachedWorkL = mi.rcWork.Left;
			_cachedWorkT = mi.rcWork.Top;
			_cachedWorkR = mi.rcWork.Right;
			_cachedWorkB = mi.rcWork.Bottom;
			_hasCachedWork = true;
		}
	}

	private void EnsureStageBounds(double cardXpx, double cardYpx, double cardWpx, double cardHpx, double ws)
		=> _host?.EnsureCoversBounds(cardXpx, cardYpx, cardWpx, cardHpx, ws);

	private void SyncRestingLayoutAndWindow()
	{
		if (_host == null || _host.Hwnd == IntPtr.Zero) return;

		double ws = WinScale();
		ApplyCardVisualMetrics(ws);

		int cardWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
		int cardHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));

		EnsureStageBounds(_cardPxX, _cardPxY, cardWpx, cardHpx, ws);
		RefreshMonitorWorkBoundsCache(_cardPxX + cardWpx / 2, _cardPxY + 16);

		_curOuterCardX = _cardPxX;
		_curOuterCardY = _cardPxY;

		double cardLeftDip = (_cardPxX - _winPxX) / ws;
		double cardTopDip = (_cardPxY - _winPxY) / ws;
		Canvas.SetLeft(_cardUnit, cardLeftDip);
		Canvas.SetTop(_cardUnit, cardTopDip);
		PositionSideIslands(ws, cardLeftDip, cardTopDip, cardWpx);
	}

	private void WireMouse()
	{
		_cardUnit.MouseMove += OnCardMouseMove;
		_cardUnit.MouseDown += OnCardMouseDown;
		_cardUnit.MouseUp += OnCardMouseUp;
		_cardUnit.LostMouseCapture += (_, _) => EndDrag();
		_cardUnit.MouseWheel += OnCardMouseWheel;
		_cardUnit.MouseEnter += (_, _) => NotifyHoverActivity();
		_cardUnit.MouseLeave += (_, _) => ScheduleHoverCheck();
	}

	private int HitCropZone(Point ptCard)
	{
		if (_locked) return -1;
		double w = _cardUnit.Width;
		double h = _cardUnit.Height;
		const double cornerTol = 11.0;
		const double edgeTol = 6.5;

		bool nearL = ptCard.X <= cornerTol;
		bool nearR = ptCard.X >= w - cornerTol;
		bool nearT = ptCard.Y <= cornerTol;
		bool nearB = ptCard.Y >= h - cornerTol;

		if (nearL && nearT) return 0;
		if (nearR && nearT) return 2;
		if (nearR && nearB) return 4;
		if (nearL && nearB) return 6;

		if (ptCard.Y <= edgeTol) return 1;
		if (ptCard.X >= w - edgeTol) return 3;
		if (ptCard.Y >= h - edgeTol) return 5;
		if (ptCard.X <= edgeTol) return 7;
		return -1;
	}

	private static Cursor CursorForZone(int z) => z switch
	{
		0 or 4 => Cursors.SizeNWSE,
		2 or 6 => Cursors.SizeNESW,
		1 or 5 => Cursors.SizeNS,
		3 or 7 => Cursors.SizeWE,
		_ => Cursors.SizeAll
	};

	private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
	{
		if (_closing) return;

		bool menuWasOpen = IsContextMenuOpen;
		CloseContextMenu();
		RaiseToFrontOfStickerBand();
		_host.Focus();

		if (e.ChangedButton == MouseButton.Right)
		{
			Win32.GetCursorPos(out _rightDownScreenPt);
			_rightArmed = true;
			_cardUnit.CaptureMouse();
			e.Handled = true;
			return;
		}

		if (menuWasOpen && e.ChangedButton == MouseButton.Left)
		{
			e.Handled = true;
			return;
		}

		if (_locked)
			return;

		if (e.ChangedButton == MouseButton.Left && e.ClickCount == 1 && _settlingMesh != null)
		{
			Point ptLocal = e.GetPosition(_cardUnit);
			if (HitCropZone(ptLocal) < 0)
			{
				StopResetAnim();
				_settlingControlsReady = false;
				SetIslandsOpen(false, immediate: false);
				_downStageDip = e.GetPosition(_host.Root);
				_origCardPxX = _cardPxX;
				_origCardPxY = _cardPxY;
				Win32.GetCursorPos(out var curPt);
				_redragStartMeshDip = _settlingMesh.ScreenPxToCanvasDip(curPt.X, curPt.Y);
				_settlingMesh.RegrabOnSticker(_redragStartMeshDip);
				if (_host != null && _host.Hwnd != IntPtr.Zero)
					ShotToastWin.RaiseActiveHostsAbove(_host.Hwnd);
				_dragMode = 4;
				_cardUnit.Cursor = Cursors.SizeAll;
				_cardUnit.CaptureMouse();
				e.Handled = true;
				return;
			}
		}

		FinishSettlingMeshImmediate();
		if (_morphing)
		{
			StopMorph();
			SyncRestingLayoutAndWindow();
		}
		StopInnerZoomAnim();
		if (_outerZoomTicking)
			StopOuterZoomAnim(syncResting: false);

		_downStageDip = e.GetPosition(_host.Root);

		if (e.ChangedButton == MouseButton.Middle)
		{
			StopResetAnim();
			_dragMode = 3;
			_origCrop = _crop;
			_cardUnit.Cursor = Cursors.ScrollAll;
			_cardUnit.CaptureMouse();
			e.Handled = true;
			return;
		}

		if (e.ChangedButton == MouseButton.Left)
		{
			if (e.ClickCount == 2)
			{
				ResetCropAndZoom();
				e.Handled = true;
				return;
			}

			StopResetAnim();
			Point pt = e.GetPosition(_cardUnit);
			int zone = HitCropZone(pt);
			_origCardDipX = Canvas.GetLeft(_cardUnit);
			_origCardDipY = Canvas.GetTop(_cardUnit);
			_origCardPxX = _cardPxX;
			_origCardPxY = _cardPxY;
			_origCrop = _crop;

			if (zone >= 0)
			{
				_dragMode = 2;
				_cropDir = zone;
				_cardUnit.Cursor = CursorForZone(zone);
			}
			else
			{
				_dragMode = 1;
				_cardUnit.Cursor = Cursors.SizeAll;
			}

			_cardUnit.CaptureMouse();
			e.Handled = true;
		}
	}

	private void OnCardMouseMove(object sender, MouseEventArgs e)
	{
		if (_closing) return;

		if (_dragMode == 0)
		{
			if (_locked)
			{
				_cardUnit.Cursor = Cursors.Arrow;
				return;
			}
			int z = HitCropZone(e.GetPosition(_cardUnit));
			_cardUnit.Cursor = z >= 0 ? CursorForZone(z) : Cursors.SizeAll;
			return;
		}

		Point curStageDip = e.GetPosition(_host.Root);
		double dxDip = curStageDip.X - _downStageDip.X;
		double dyDip = curStageDip.Y - _downStageDip.Y;
		double ws = WinScale();
		double dxPx = dxDip * ws;
		double dyPx = dyDip * ws;

		if (_dragMode == 4)
		{
			if (_settlingMesh == null)
			{
				EndDrag();
				return;
			}
			Win32.GetCursorPos(out var curPt);
			Point curMeshDip = _settlingMesh.ScreenPxToCanvasDip(curPt.X, curPt.Y);
			_settlingMesh.UpdateStickerRedrag(curMeshDip.X - _redragStartMeshDip.X, curMeshDip.Y - _redragStartMeshDip.Y);

			int cardWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
			int cardHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));
			int nx = (int) Math.Round(_origCardPxX + dxPx);
			int ny = (int) Math.Round(_origCardPxY + dyPx);
			if (_settlingMesh.TryGetHostScreenBounds(out int ml, out int mt, out int mr, out int mb))
			{
				int pad = (int) Math.Round(12.0 * ws);
				nx = Math.Clamp(nx, ml + pad, Math.Max(ml + pad, mr - cardWpx - pad));
				ny = Math.Clamp(ny, mt + pad, Math.Max(mt + pad, mb - cardHpx - pad));
			}
			_cardPxX = nx;
			_cardPxY = ny;
			return;
		}

		if (_dragMode == 1)
		{
			double cardLeftDip = Math.Round((_origCardDipX + dxDip) * ws) / ws;
			double cardTopDip = Math.Round((_origCardDipY + dyDip) * ws) / ws;
			_curOuterCardX = _winPxX + cardLeftDip * ws;
			_curOuterCardY = _winPxY + cardTopDip * ws;
			_cardPxX = (int) Math.Round(_curOuterCardX);
			_cardPxY = (int) Math.Round(_curOuterCardY);

			int cardWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
			int cardHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));
			if (!_host.CoversVirtualDesktop)
			{
				EnsureStageBounds(_curOuterCardX, _curOuterCardY, cardWpx, cardHpx, ws);
				cardLeftDip = (_curOuterCardX - _winPxX) / ws;
				cardTopDip = (_curOuterCardY - _winPxY) / ws;
			}
			RefreshMonitorWorkBoundsCache(_cardPxX + cardWpx / 2, _cardPxY + 16);

			Canvas.SetLeft(_cardUnit, cardLeftDip);
			Canvas.SetTop(_cardUnit, cardTopDip);
			PositionSideIslands(ws, cardLeftDip, cardTopDip, cardWpx);
			return;
		}

		if (_dragMode == 3)
		{
			double maxX = Math.Max(0.0, _imgPxW - _origCrop.Width);
			double maxY = Math.Max(0.0, _imgPxH - _origCrop.Height);
			double nx = Math.Clamp(_origCrop.X - dxPx / _scale, 0.0, maxX);
			double ny = Math.Clamp(_origCrop.Y - dyPx / _scale, 0.0, maxY);
			_crop = new Rect(nx, ny, _origCrop.Width, _origCrop.Height);
			ApplyCardVisualMetrics(ws);
			return;
		}

		if (_dragMode == 2)
		{
			double dSrcX = dxPx / _scale;
			double dSrcY = dyPx / _scale;
			double minSrcW = Math.Min(_imgPxW, Math.Max(8.0, 36.0 / _scale));
			double minSrcH = Math.Min(_imgPxH, Math.Max(8.0, 36.0 / _scale));

			double l = _origCrop.Left;
			double t = _origCrop.Top;
			double r = _origCrop.Right;
			double b = _origCrop.Bottom;

			bool moveL = _cropDir is 0 or 6 or 7;
			bool moveR = _cropDir is 2 or 3 or 4;
			bool moveT = _cropDir is 0 or 1 or 2;
			bool moveB = _cropDir is 4 or 5 or 6;

			if (moveL) l = Math.Clamp(_origCrop.Left + dSrcX, 0.0, r - minSrcW);
			if (moveR) r = Math.Clamp(_origCrop.Right + dSrcX, l + minSrcW, _imgPxW);
			if (moveT) t = Math.Clamp(_origCrop.Top + dSrcY, 0.0, b - minSrcH);
			if (moveB) b = Math.Clamp(_origCrop.Bottom + dSrcY, t + minSrcH, _imgPxH);

			_crop = new Rect(l, t, Math.Max(1.0, r - l), Math.Max(1.0, b - t));
			double exactCardX = _origCardPxX + (l - _origCrop.Left) * _scale;
			double exactCardY = _origCardPxY + (t - _origCrop.Top) * _scale;
			_curOuterCardX = exactCardX;
			_curOuterCardY = exactCardY;
			_cardPxX = (int) Math.Round(exactCardX);
			_cardPxY = (int) Math.Round(exactCardY);

			ApplyCardVisualMetrics(ws);
			int cardWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
			int cardHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));
			EnsureStageBounds(exactCardX, exactCardY, cardWpx, cardHpx, ws);
			RefreshMonitorWorkBoundsCache(_cardPxX + cardWpx / 2, _cardPxY + 16);

			double cardLeftDip = (exactCardX - _winPxX) / ws;
			double cardTopDip = (exactCardY - _winPxY) / ws;
			Canvas.SetLeft(_cardUnit, cardLeftDip);
			Canvas.SetTop(_cardUnit, cardTopDip);
			PositionSideIslands(ws, cardLeftDip, cardTopDip, cardWpx);
		}
	}

	private void OnCardMouseUp(object sender, MouseButtonEventArgs e)
	{
		if (e.ChangedButton == MouseButton.Right && _rightArmed)
		{
			_rightArmed = false;
			if (_cardUnit.IsMouseCaptured && _dragMode == 0)
				_cardUnit.ReleaseMouseCapture();

			if (Win32.GetCursorPos(out var upPt) &&
				Math.Abs(upPt.X - _rightDownScreenPt.X) < 14 &&
				Math.Abs(upPt.Y - _rightDownScreenPt.Y) < 14)
			{
				OpenStickerContextMenu();
			}
			e.Handled = true;
			return;
		}

		if (_dragMode == 0) return;
		EndDrag();
		e.Handled = true;
	}

	private void EndDrag()
	{
		_rightArmed = false;
		if (_dragMode == 0)
		{
			if (_cardUnit.IsMouseCaptured)
				_cardUnit.ReleaseMouseCapture();
			return;
		}
		int prevMode = _dragMode;
		_dragMode = 0;
		if (_cardUnit.IsMouseCaptured)
			_cardUnit.ReleaseMouseCapture();
		SyncRestingLayoutAndWindow();
		_cardUnit.Cursor = _locked ? Cursors.Arrow : Cursors.SizeAll;

		if (prevMode == 4 && _settlingMesh != null)
		{
			_cardUnit.Opacity = 0.0;
			_shadowGrid.Opacity = 0.0;
			var targetDip = _settlingMesh.ScreenRectToCanvasDip(GetVisibleCardGlobalPx());
			_settlingMesh.ReleaseFromStickerRedrag(targetDip);
			return;
		}

		ScheduleHoverCheck();
	}

	private void OnCardMouseWheel(object sender, MouseWheelEventArgs e)
	{
		if (_closing || _locked || e.Delta == 0) return;
		FinishSettlingMeshImmediate();
		if (_morphing)
		{
			StopMorph();
			SyncRestingLayoutAndWindow();
		}
		StopResetAnim();

		CloseContextMenu();
		double ws = WinScale();
		double stepPow = e.Delta / 120.0;
		double factor = Math.Pow(1.14, stepPow);
		bool wholeSticker = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

		if (wholeSticker)
		{
			StopInnerZoomAnim();

			double baseScale = _outerZoomTicking ? _targetOuterScale : _scale;
			double minWhole = Math.Max(MinZoom, 36.0 / Math.Max(1.0, Math.Min(_crop.Width, _crop.Height)));
			double nextTarget = Math.Clamp(baseScale * factor, minWhole, MaxZoom);
			if (Math.Abs(nextTarget - baseScale) < 1e-5 && !_outerZoomTicking) return;

			if (!_outerZoomTicking)
			{
				_curOuterCardX = _cardPxX;
				_curOuterCardY = _cardPxY;
			}

			double frameExPx = FrameExtraDip() * ws;
			double curCardW = Math.Max(8.0 * ws, _crop.Width * _scale) + frameExPx;
			double curCardH = Math.Max(8.0 * ws, _crop.Height * _scale) + frameExPx;

			Point stagePt = e.GetPosition(_host.Root);
			double curScreenX = _winPxX + stagePt.X * ws;
			double curScreenY = _winPxY + stagePt.Y * ws;
			double anchorRatioX = curCardW > 1.0 ? Math.Clamp((curScreenX - _curOuterCardX) / curCardW, 0.0, 1.0) : 0.5;
			double anchorRatioY = curCardH > 1.0 ? Math.Clamp((curScreenY - _curOuterCardY) / curCardH, 0.0, 1.0) : 0.5;

			double anchorScreenX = _curOuterCardX + curCardW * anchorRatioX;
			double anchorScreenY = _curOuterCardY + curCardH * anchorRatioY;

			double targetCardW = Math.Max(8.0 * ws, _crop.Width * nextTarget) + frameExPx;
			double targetCardH = Math.Max(8.0 * ws, _crop.Height * nextTarget) + frameExPx;

			_targetOuterScale = nextTarget;
			_targetOuterCardX = Math.Round(anchorScreenX - targetCardW * anchorRatioX);
			_targetOuterCardY = Math.Round(anchorScreenY - targetCardH * anchorRatioY);

			if (!(App.TryInst?.Config.AnimUi ?? true))
			{
				StopOuterZoomAnim(syncResting: false);
				_scale = nextTarget;
				_curOuterCardX = _targetOuterCardX;
				_curOuterCardY = _targetOuterCardY;
				_cardPxX = (int) _targetOuterCardX;
				_cardPxY = (int) _targetOuterCardY;
				SyncRestingLayoutAndWindow();
			}
			else
			{
				EnsureStageBounds(_targetOuterCardX, _targetOuterCardY, targetCardW, targetCardH, ws);
				RefreshMonitorWorkBoundsCache((int) Math.Round(_targetOuterCardX + targetCardW * 0.5), (int) Math.Round(_targetOuterCardY + 16));

				if (!_outerZoomTicking)
				{
					_outerZoomTicking = true;
					_outerZoomLastTicks = Stopwatch.GetTimestamp();
					CompositionTarget.Rendering += OnOuterZoomFrame;
				}
			}
		}
		else
		{
			if (_outerZoomTicking)
				StopOuterZoomAnim(syncResting: false);

			Point ptView = e.GetPosition(_viewport);
			double uX = _viewport.Width > 1 ? Math.Clamp(ptView.X / _viewport.Width, 0.0, 1.0) : 0.5;
			double uY = _viewport.Height > 1 ? Math.Clamp(ptView.Y / _viewport.Height, 0.0, 1.0) : 0.5;

			double viewPxW = _innerZoomTicking ? _zoomFixedViewPxW : (_crop.Width * _scale);
			double viewPxH = _innerZoomTicking ? _zoomFixedViewPxH : (_crop.Height * _scale);
			double minInnerScale = Math.Max(MinZoom, Math.Max(viewPxW / _imgPxW, viewPxH / _imgPxH));

			double baseTarget = _innerZoomTicking ? _targetInnerScale : _scale;
			double nextTarget = Math.Clamp(baseTarget * factor, minInnerScale, MaxZoom);

			_zoomFixedViewPxW = viewPxW;
			_zoomFixedViewPxH = viewPxH;
			_zoomAnchorUx = uX;
			_zoomAnchorUy = uY;
			_zoomFocusSrcX = _crop.X + _crop.Width * uX;
			_zoomFocusSrcY = _crop.Y + _crop.Height * uY;
			_targetInnerScale = nextTarget;

			if (!(App.TryInst?.Config.AnimUi ?? true))
			{
				ApplyInnerZoomScale(nextTarget, ws);
			}
			else if (!_innerZoomTicking)
			{
				_innerZoomTicking = true;
				_innerZoomLastTicks = Stopwatch.GetTimestamp();
				CompositionTarget.Rendering += OnInnerZoomFrame;
			}
		}

		SyncMenuState();
		e.Handled = true;
	}

	private void AnimateClose()
	{
		if (_closing) return;
		if (_settlingMesh != null)
		{
			var m = _settlingMesh;
			_settlingMesh = null;
			m.FinishOrAbortImmediate(revealSticker: false);
			if (_cardUnit.Opacity < 0.05)
			{
				CloseImmediate();
				return;
			}
		}
		_closing = true;
		StopMorph();
		StopResetAnim();
		StopInnerZoomAnim();
		StopOuterZoomAnim(syncResting: false);
		StopHoverCheckTimer();
		CloseContextMenu();
		SetIslandsOpen(false, immediate: false);
		Active.Remove(this);
		_host?.MarkLayoutDirty();
		_host?.PollPassThrough(force: true);

		if (!(App.TryInst?.Config.AnimUi ?? true))
		{
			CloseImmediate();
			return;
		}

		_stage.IsHitTestVisible = false;
		Subpx.Begin(_cardUnit);
		var ease = Md3AccelEase.Shared;
		var dur = TimeSpan.FromMilliseconds(150);
		_wobbleSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.90, dur) { EasingFunction = ease });
		_wobbleSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.90, dur) { EasingFunction = ease });
		var fade = new DoubleAnimation(1.0, 0.0, dur) { EasingFunction = ease };
		fade.Completed += (_, _) => CloseImmediate();
		_cardUnit.BeginAnimation(UIElement.OpacityProperty, fade);
	}

	private void CloseImmediate()
	{
		_closing = true;
		var m = _settlingMesh;
		_settlingMesh = null;
		m?.FinishOrAbortImmediate(revealSticker: false);
		StopMorph();
		StopResetAnim();
		StopInnerZoomAnim();
		StopOuterZoomAnim(syncResting: false);
		StopHoverCheckTimer();
		CloseContextMenu();
		Active.Remove(this);
		_imgElem.Source = null;
		_hdrRaw?.Dispose();
		_hdrRaw = null;
		_host?.DetachItem(this);
	}
}
