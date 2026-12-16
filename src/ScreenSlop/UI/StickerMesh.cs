using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

using ScreenSlop.Capture;

namespace ScreenSlop.UI;

// 17x17 spring-vortex mesh for toast-to-sticker peel & jelly settle
internal sealed class StickerMesh
{
	private const int Div = 16;
	private const int GridN = Div + 1;
	private const int VertCount = GridN * GridN;

	private readonly Canvas _hostCanvas;
	private readonly Viewport3D _vp;
	private readonly MeshGeometry3D _mesh;
	private readonly Point3DCollection _positions;

	private readonly double[] _px = new double[VertCount];
	private readonly double[] _py = new double[VertCount];
	private readonly double[] _vx = new double[VertCount];
	private readonly double[] _vy = new double[VertCount];
	private readonly double[] _grabDist = new double[VertCount];

	private Rect _originDip;
	private Rect _targetDip;
	private double _uGrab = 0.5;
	private double _vGrab = 0.5;

	private Point _leadOffset;
	private Vector _leadVel;
	private Point _prevLeadOffset;
	private double _pullScale = 1.0;
	private readonly double _jelly = App.Inst.Config.JellyStrength / 100.0;

	// 0 = dragging, 1 = settling to sticker, 2 = reverting to toast, 3 = waiting for sticker HWND D3D9 present
	private const double ControlsRevealSec = 0.65;
	private int _phase;
	private int _handoffFrames;
	private long _lastTicks;
	private double _phaseElapsed;
	private bool _active;
	private bool _controlsRevealed;
	private Clock? _keepAliveClock;

	private StickerWin? _cloakedSticker;
	private Action? _onReverted;
	private Action? _onFinished;

	public StickerMesh(Canvas hostCanvas, BitmapSource stickerTex, Rect initialCardDip, double uGrab, double vGrab)
	{
		_hostCanvas = hostCanvas;
		_originDip = initialCardDip;
		_uGrab = Math.Clamp(uGrab, 0.05, 0.95);
		_vGrab = Math.Clamp(vGrab, 0.05, 0.95);

		double hostW = Math.Max(64, hostCanvas.Width);
		double hostH = Math.Max(64, hostCanvas.Height);

		_positions = new Point3DCollection(VertCount);
		var uvs = new PointCollection(VertCount);
		var indices = new Int32Collection(Div * Div * 6);

		for (int r = 0; r < GridN; r++)
		{
			double v = r / (double) Div;
			for (int c = 0; c < GridN; c++)
			{
				double u = c / (double) Div;
				int idx = r * GridN + c;

				double x = initialCardDip.X + u * initialCardDip.Width;
				double y = initialCardDip.Y + v * initialCardDip.Height;
				_px[idx] = x;
				_py[idx] = y;

				double du = u - _uGrab;
				double dv = v - _vGrab;
				_grabDist[idx] = Math.Sqrt(du * du + dv * dv);

				_positions.Add(new Point3D(x, -y, 0));
				uvs.Add(new Point(u, v));
			}
		}

		for (int r = 0; r < Div; r++)
		{
			for (int c = 0; c < Div; c++)
			{
				int i0 = r * GridN + c;
				int i1 = i0 + 1;
				int i2 = i0 + GridN;
				int i3 = i2 + 1;
				indices.Add(i0); indices.Add(i2); indices.Add(i1);
				indices.Add(i1); indices.Add(i2); indices.Add(i3);
			}
		}

		_mesh = new MeshGeometry3D
		{
			Positions = _positions,
			TextureCoordinates = uvs,
			TriangleIndices = indices
		};

		var brush = new ImageBrush(stickerTex)
		{
			ViewportUnits = BrushMappingMode.Absolute,
			Viewport = new Rect(0, 0, 1, 1),
			Stretch = Stretch.Fill
		};
		RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.Linear);

		var mat = new DiffuseMaterial(brush);
		var grp = new Model3DGroup();
		grp.Children.Add(new AmbientLight(Colors.White));
		grp.Children.Add(new GeometryModel3D(_mesh, mat) { BackMaterial = mat });

		_vp = new Viewport3D
		{
			Width = hostW,
			Height = hostH,
			IsHitTestVisible = false,
			ClipToBounds = false,
			Camera = new OrthographicCamera(
				new Point3D(hostW * 0.5, -hostH * 0.5, 100.0),
				new Vector3D(0, 0, -1),
				new Vector3D(0, 1, 0),
				hostW)
		};
		_vp.Children.Add(new ModelVisual3D { Content = grp });
		Panel.SetZIndex(_vp, 9999);
	}

	public static BitmapSource BakeCardTexture(BitmapSource screenshot, double exactDipW, double exactDipH, int borderDip, double dpiScale)
	{
		double ws = Math.Max(0.5, dpiScale);
		int pxW = Math.Clamp((int) Math.Round(exactDipW * ws), 16, 4096);
		int pxH = Math.Clamp((int) Math.Round(exactDipH * ws), 16, 4096);

		double pad = Math.Max(0, borderDip);
		double ex = pad > 0 ? (pad + 1.0) * 2.0 : 2.0;
		double vw = Math.Max(8.0, exactDipW - ex);
		double vh = Math.Max(8.0, exactDipH - ex);
		StickerWin.CalcCardRadii(vw, vh, pad, out double outerRad, out double innerRad);

		var img = new Image
		{
			Source = screenshot,
			Width = vw,
			Height = vh,
			Stretch = Stretch.Fill,
			SnapsToDevicePixels = false
		};
		RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

		var inner = new Canvas
		{
			Width = vw,
			Height = vh,
			Clip = new RectangleGeometry(new Rect(0, 0, vw, vh), innerRad, innerRad),
			Background = new SolidColorBrush(Color.FromRgb(22, 24, 29)),
			SnapsToDevicePixels = false
		};
		inner.Children.Add(img);

		var outer = new Border
		{
			Width = exactDipW,
			Height = exactDipH,
			Padding = new Thickness(pad),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(outerRad),
			Background = pad > 0 ? StickerWin.CardPadBgBrush : Brushes.Transparent,
			BorderBrush = pad > 0 ? StickerWin.CardPadBorderBrush : StickerWin.CardFramelessBorderBrush,
			Child = inner,
			SnapsToDevicePixels = false
		};

		outer.Measure(new Size(exactDipW, exactDipH));
		outer.Arrange(new Rect(0, 0, exactDipW, exactDipH));

		var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * (pxW / exactDipW), 96.0 * (pxH / exactDipH), PixelFormats.Pbgra32);
		rtb.Render(outer);
		rtb.Freeze();
		return rtb;
	}

	private void EnsureKeepAliveClock()
	{
		_keepAliveClock ??= new ParallelTimeline(TimeSpan.Zero, TimeSpan.FromSeconds(1))
		{
			RepeatBehavior = RepeatBehavior.Forever
		}.CreateClock();
	}

	public void StartDrag()
	{
		if (_active) return;
		_phase = 0;
		_phaseElapsed = 0;
		_hostCanvas.Children.Add(_vp);
		_lastTicks = Stopwatch.GetTimestamp();
		_active = true;
		EnsureKeepAliveClock();
		CompositionTarget.Rendering += OnFrame;
	}

	public void UpdateDrag(double leadDxDip, double leadDyDip, double threshDip)
	{
		_leadOffset = new Point(leadDxDip, leadDyDip);
		double dist = Math.Sqrt(leadDxDip * leadDxDip + leadDyDip * leadDyDip);
		// Subtle organic breathing scale as sticker peels free from corner
		_pullScale = 1.0 + 0.14 * Math.Clamp((dist - threshDip * 0.35) / Math.Max(16.0, threshDip * 2.2), 0.0, 1.0);
	}

	public Point ScreenPxToCanvasDip(int screenX, int screenY)
		=> _hostCanvas.PointFromScreen(new Point(screenX, screenY));

	public Rect ScreenRectToCanvasDip(PxRect globalPx)
	{
		Point p0 = _hostCanvas.PointFromScreen(new Point(globalPx.X, globalPx.Y));
		Point p1 = _hostCanvas.PointFromScreen(new Point(globalPx.R, globalPx.B));
		return new Rect(
			Math.Min(p0.X, p1.X),
			Math.Min(p0.Y, p1.Y),
			Math.Max(1.0, Math.Abs(p1.X - p0.X)),
			Math.Max(1.0, Math.Abs(p1.Y - p0.Y)));
	}

	public bool TryGetHostScreenBounds(out int l, out int t, out int r, out int b)
	{
		try
		{
			if (PresentationSource.FromVisual(_hostCanvas) != null)
			{
				Point p0 = _hostCanvas.PointToScreen(new Point(0, 0));
				Point p1 = _hostCanvas.PointToScreen(new Point(_hostCanvas.Width, _hostCanvas.Height));
				l = (int) Math.Round(Math.Min(p0.X, p1.X));
				t = (int) Math.Round(Math.Min(p0.Y, p1.Y));
				r = (int) Math.Round(Math.Max(p0.X, p1.X));
				b = (int) Math.Round(Math.Max(p0.Y, p1.Y));
				return r - l >= 64 && b - t >= 64;
			}
		}
		catch { }
		l = t = r = b = 0;
		return false;
	}

	public void RegrabOnSticker(Point grabMeshDip)
	{
		_uGrab = Math.Clamp((grabMeshDip.X - _targetDip.X) / Math.Max(1.0, _targetDip.Width), 0.05, 0.95);
		_vGrab = Math.Clamp((grabMeshDip.Y - _targetDip.Y) / Math.Max(1.0, _targetDip.Height), 0.05, 0.95);
		for (int r = 0; r < GridN; r++)
		{
			double v = r / (double) Div;
			for (int c = 0; c < GridN; c++)
			{
				double u = c / (double) Div;
				double du = u - _uGrab, dv = v - _vGrab;
				_grabDist[r * GridN + c] = Math.Sqrt(du * du + dv * dv);
			}
		}
		_originDip = new Rect(
			grabMeshDip.X - _uGrab * _targetDip.Width,
			grabMeshDip.Y - _vGrab * _targetDip.Height,
			_targetDip.Width,
			_targetDip.Height);
		_leadOffset = default;
		_prevLeadOffset = default;
		_leadVel = default;
		_pullScale = 1.0;
		_phase = 0;
		_phaseElapsed = 0;
		_controlsRevealed = false;
		_lastTicks = Stopwatch.GetTimestamp();
	}

	public void UpdateStickerRedrag(double leadDxDip, double leadDyDip)
	{
		_leadOffset = new Point(leadDxDip, leadDyDip);
		_pullScale = 1.0;
	}

	public void ReleaseFromStickerRedrag(Rect newTargetLocalDip)
	{
		_targetDip = newTargetLocalDip;
		_phase = 1;
		_phaseElapsed = 0;
		_controlsRevealed = false;
		_lastTicks = Stopwatch.GetTimestamp();
	}

	public void ReleaseToSticker(Rect targetLocalDip, StickerWin cloakedTarget, Vector clickImpulse, Action onFinished)
	{
		_targetDip = targetLocalDip;
		_cloakedSticker = cloakedTarget;
		_onFinished = onFinished;
		_phase = 1;
		_phaseElapsed = 0;
		_controlsRevealed = false;
		cloakedTarget.BindSettlingMesh(this);

		if (!_active)
		{
			// Triggered via click (no prior drag): inject radial + directional jelly ripple impulse!
			double cx = _originDip.X + _originDip.Width * 0.5;
			double cy = _originDip.Y + _originDip.Height * 0.5;
			for (int i = 0; i < VertCount; i++)
			{
				double rx = _px[i] - cx;
				double ry = _py[i] - cy;
				double wave = 1.0 - Math.Clamp(_grabDist[i], 0.0, 1.0) * 0.55;
				_vx[i] = (rx * 2.6 + clickImpulse.X * 190.0 * wave) * _jelly;
				_vy[i] = (ry * 2.6 + clickImpulse.Y * 190.0 * wave) * _jelly;
			}
			_hostCanvas.Children.Add(_vp);
			_lastTicks = Stopwatch.GetTimestamp();
			_active = true;
			EnsureKeepAliveClock();
			CompositionTarget.Rendering += OnFrame;
		}
	}

	public Rect GetLiveBoundsDip()
	{
		double minX = double.MaxValue, minY = double.MaxValue;
		double maxX = double.MinValue, maxY = double.MinValue;
		for (int i = 0; i < VertCount; i++)
		{
			double x = _px[i], y = _py[i];
			if (x < minX) minX = x;
			if (x > maxX) maxX = x;
			if (y < minY) minY = y;
			if (y > maxY) maxY = y;
		}
		return new Rect(minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY));
	}

	public Rect RegrabInFlight(Point grabRootDip, out double uGrab, out double vGrab)
	{
		Rect cur = GetLiveBoundsDip();
		_originDip = cur;
		uGrab = Math.Clamp((grabRootDip.X - cur.X) / Math.Max(1.0, cur.Width), 0.05, 0.95);
		vGrab = Math.Clamp((grabRootDip.Y - cur.Y) / Math.Max(1.0, cur.Height), 0.05, 0.95);
		_uGrab = uGrab;
		_vGrab = vGrab;
		for (int r = 0; r < GridN; r++)
		{
			double v = r / (double) Div;
			for (int c = 0; c < GridN; c++)
			{
				double u = c / (double) Div;
				double du = u - _uGrab, dv = v - _vGrab;
				_grabDist[r * GridN + c] = Math.Sqrt(du * du + dv * dv);
			}
		}
		_leadOffset = default;
		_prevLeadOffset = default;
		_leadVel = default;
		_pullScale = 1.0;
		_onReverted = null;
		_phase = 0;
		_phaseElapsed = 0;
		_lastTicks = Stopwatch.GetTimestamp();
		return cur;
	}

	public void RevertToOrigin(Action onReverted, Rect? overrideOriginDip = null)
	{
		_targetDip = overrideOriginDip ?? _originDip;
		_onReverted = onReverted;
		_phase = 2;
		_phaseElapsed = 0;
	}

	public void AbortImmediate() => FinishOrAbortImmediate(revealSticker: false);

	public void FinishOrAbortImmediate(bool revealSticker)
	{
		var sticker = _cloakedSticker;
		var finCb = _onFinished;
		StopLoop();
		_cloakedSticker = null;
		_onFinished = null;
		_onReverted = null;
		sticker?.ClearSettlingMesh(this);
		if (revealSticker && sticker != null)
			sticker.RevealFromCloak();
		finCb?.Invoke();
	}

	private void StopLoop()
	{
		if (_active)
		{
			_active = false;
			CompositionTarget.Rendering -= OnFrame;
		}
		_keepAliveClock?.Controller?.Remove();
		_keepAliveClock = null;
		_hostCanvas.Children.Remove(_vp);
	}

	private void OnFrame(object? sender, EventArgs e)
	{
		if (!_active) return;

		long now = Stopwatch.GetTimestamp();
		double dt = (now - _lastTicks) / (double) Stopwatch.Frequency;
		_lastTicks = now;
		if (dt <= 0.0) return;
		if (dt > 0.032) dt = 0.032; // clamp huge frame hitch so springs never explode
		_phaseElapsed += dt;

		// Sub-step at <= 4ms for unconditionally stable high-stiffness spring integration across 60Hz..360Hz displays
		int steps = Math.Max(1, (int) Math.Ceiling(dt / 0.004));
		double h = dt / steps;

		if (_phase == 0)
		{
			Vector rawVel = (_leadOffset - _prevLeadOffset) / dt;
			_prevLeadOffset = _leadOffset;
			double alpha = 1.0 - Math.Exp(-24.0 * dt);
			_leadVel += (rawVel - _leadVel) * alpha;

			for (int s = 0; s < steps; s++)
				StepDragVortex(h);
			FlushPositions();
			return;
		}

		if (_phase == 3)
		{
			if (--_handoffFrames <= 0)
			{
				var finCb = _onFinished;
				_cloakedSticker = null;
				_onFinished = null;
				_onReverted = null;
				StopLoop();
				finCb?.Invoke();
			}
			return;
		}

		double maxErr = 0.0;
		double maxSpd = 0.0;
		for (int s = 0; s < steps; s++)
			StepJellySettle(h, out maxErr, out maxSpd);
		FlushPositions();

		if (_phase == 1 && !_controlsRevealed && _phaseElapsed >= ControlsRevealSec)
		{
			_controlsRevealed = true;
			_cloakedSticker?.RevealControlsWhileSettling();
		}

		bool settled = _phaseElapsed >= 0.16 && maxErr < 0.03 && maxSpd < 0.15;
		bool revertTimeout = _phase == 2 && _phaseElapsed >= 0.42 * Math.Clamp(Math.Max(1.0, Math.Abs(_jelly)), 1.0, 4.0);
		if (settled || revertTimeout)
		{
			SnapVerticesToRect(_targetDip);
			FlushPositions();

			if (_phase == 1 && _cloakedSticker != null)
			{
				// Stage real sticker window first and keep mesh on screen for 2 MIL render frames so cross-HWND swap never blinks blank
				_cloakedSticker.RevealFromCloak(fadeShadow: true);
				_cloakedSticker = null;
				_phase = 3;
				_handoffFrames = 2;
				EnsureKeepAliveClock();
				return;
			}

			var revCb = _onReverted;
			_cloakedSticker = null;
			_onFinished = null;
			_onReverted = null;
			StopLoop();
			revCb?.Invoke();
		}
	}

	private void StepDragVortex(double h)
	{
		double baseW = _originDip.Width * _pullScale;
		double baseH = _originDip.Height * _pullScale;
		double grabScreenX = _originDip.X + _uGrab * _originDip.Width + _leadOffset.X;
		double grabScreenY = _originDip.Y + _vGrab * _originDip.Height + _leadOffset.Y;

		double spd = _leadVel.Length;
		double dirX = spd > 1.0 ? _leadVel.X / spd : 0.0;
		double dirY = spd > 1.0 ? _leadVel.Y / spd : -1.0;
		double perpX = -dirY;
		double perpY = dirX;

		// Swirl & streamline necking intensity scales smoothly with live drag speed + pull distance
		double pullDist = Math.Sqrt(_leadOffset.X * _leadOffset.X + _leadOffset.Y * _leadOffset.Y);
		double velFactor = Math.Clamp(spd / 1400.0, 0.0, 1.0);
		double distFactor = Math.Clamp(pullDist / 140.0, 0.0, 1.0);

		// Signed angular vortex curl from lateral offset of grab point + horizontal sweep velocity
		double absJ = Math.Abs(_jelly);
		double swirlBase = Math.Clamp((_leadVel.X * 0.00032) + ((_uGrab - 0.5) * distFactor * 0.36), -0.42, 0.42) * _jelly;
		double pinchStrength = 0.24 * Math.Max(velFactor, distFactor * 0.65) * _jelly;
		double lagJ = Math.Min(absJ, 1.42);
		double wobJ = Math.Min(absJ, 1.85);
		double extraWhip = _jelly > 1.0 ? (_jelly - 1.0) * 0.045 : (_jelly < 0.0 ? _jelly * 0.055 : 0.0);

		for (int r = 0; r < GridN; r++)
		{
			double v = r / (double) Div;
			for (int c = 0; c < GridN; c++)
			{
				double u = c / (double) Div;
				int idx = r * GridN + c;

				double relX = (u - _uGrab) * baseW;
				double relY = (v - _vGrab) * baseH;
				double dNorm = Math.Clamp(_grabDist[idx] / 1.25, 0.0, 1.0);

				// Vortex swirl curl increases non-linearly toward trailing edges
				double theta = swirlBase * dNorm * (0.6 + 0.4 * dNorm);
				double cosT = Math.Cos(theta);
				double sinT = Math.Sin(theta);
				double rx = relX * cosT - relY * sinT;
				double ry = relX * sinT + relY * cosT;

				// Streamline peel necking: positive narrows toward pull axis, negative flares outward
				double lat = rx * perpX + ry * perpY;
				double pinch = lat * pinchStrength * dNorm;
				rx -= perpX * pinch;
				ry -= perpY * pinch;

				double whipScale = extraWhip * dNorm;
				double tx = grabScreenX + rx - Math.Clamp(_leadVel.X * whipScale, -24000.0, 24000.0);
				double ty = grabScreenY + ry - Math.Clamp(_leadVel.Y * whipScale, -24000.0, 24000.0);

				// Grab point tracks finger crisply; trailing corners lag & wobble (capped below instability so huge custom values stay finite)
				double omega = Math.Max(4.5, 54.0 - 35.0 * lagJ * Math.Pow(dNorm, 0.75));
				double zeta = Math.Max(0.03, 0.86 - 0.44 * wobJ * dNorm);
				double k = omega * omega;
				double damp = 2.0 * zeta * omega;

				double ax = k * (tx - _px[idx]) - damp * _vx[idx];
				double ay = k * (ty - _py[idx]) - damp * _vy[idx];

				_vx[idx] += ax * h;
				_vy[idx] += ay * h;
				_px[idx] += _vx[idx] * h;
				_py[idx] += _vy[idx] * h;
			}
		}
	}

	// 0% -> critically damped, 100% -> stock zeta, >100% / <0% -> progressively bouncier while staying positive
	private double Bounce(double z)
	{
		double a = Math.Abs(_jelly);
		return a <= 1.0 ? 1.0 + (z - 1.0) * a : Math.Max(0.004, z / a);
	}

	private void StepJellySettle(double h, out double maxErr, out double maxSpd)
	{
		maxErr = 0.0;
		maxSpd = 0.0;
		bool toSticker = _phase == 1;
		double dispJ = Math.Clamp(_jelly, -2.0, 2.0);

		for (int r = 0; r < GridN; r++)
		{
			double v = r / (double) Div;
			for (int c = 0; c < GridN; c++)
			{
				double u = c / (double) Div;
				int idx = r * GridN + c;

				double tx = _targetDip.X + u * _targetDip.Width;
				double ty = _targetDip.Y + v * _targetDip.Height;

				double dNorm = Math.Clamp(_grabDist[idx] / 1.25, 0.0, 1.0);
				// Traveling wave dispersion: positive lags outer corners, negative whips outer corners in first
				double omega = toSticker ? Math.Clamp(30.0 - 9.5 * dispJ * dNorm, 8.0, 62.0) : Math.Clamp(36.0 - 8.0 * dispJ * dNorm, 10.0, 62.0);
				double zeta = Bounce(toSticker ? 0.36 : 0.62);
				double k = omega * omega;
				double damp = 2.0 * zeta * omega;

				double errX = tx - _px[idx];
				double errY = ty - _py[idx];

				double ax = k * errX - damp * _vx[idx];
				double ay = k * errY - damp * _vy[idx];

				_vx[idx] += ax * h;
				_vy[idx] += ay * h;
				_px[idx] += _vx[idx] * h;
				_py[idx] += _vy[idx] * h;

				double absErr = Math.Abs(errX) + Math.Abs(errY);
				if (absErr > maxErr) maxErr = absErr;
				double spd = Math.Abs(_vx[idx]) + Math.Abs(_vy[idx]);
				if (spd > maxSpd) maxSpd = spd;
			}
		}
	}

	private void SnapVerticesToRect(Rect rc)
	{
		for (int r = 0; r < GridN; r++)
		{
			double v = r / (double) Div;
			for (int c = 0; c < GridN; c++)
			{
				double u = c / (double) Div;
				int idx = r * GridN + c;
				_px[idx] = rc.X + u * rc.Width;
				_py[idx] = rc.Y + v * rc.Height;
				_vx[idx] = 0;
				_vy[idx] = 0;
			}
		}
	}

	private void FlushPositions()
	{
		for (int i = 0; i < VertCount; i++)
		{
			double x = double.IsFinite(_px[i]) ? _px[i] : _targetDip.X;
			double y = double.IsFinite(_py[i]) ? _py[i] : _targetDip.Y;
			_positions[i] = new Point3D(x, -y, 0.0);
		}
	}
}
