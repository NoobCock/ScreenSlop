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

// 11x11 elastic membrane physics evaluated via separable bicubic Catmull-Rom onto a 49x49 smooth render mesh
internal sealed class StickerMesh
{
	private const int PhysDiv = 10;
	private const int PhysN = PhysDiv + 1;
	private const int PhysVerts = PhysN * PhysN;

	private const int RendDiv = 48;
	private const int RendN = RendDiv + 1;
	private const int RendVerts = RendN * RendN;

	private readonly struct CubicTap
	{
		public readonly int I0, I1, I2, I3;
		public readonly double W0, W1, W2, W3;

		public CubicTap(int i0, int i1, int i2, int i3, double w0, double w1, double w2, double w3)
		{
			I0 = i0; I1 = i1; I2 = i2; I3 = i3;
			W0 = w0; W1 = w1; W2 = w2; W3 = w3;
		}
	}

	private static readonly CubicTap[] Basis = BuildCatmullRomBasis();

	private readonly Canvas _hostCanvas;
	private readonly Viewport3D _vp;
	private readonly MeshGeometry3D _mesh;
	private readonly Point3DCollection _positions;

	private readonly double[] _px = new double[PhysVerts];
	private readonly double[] _py = new double[PhysVerts];
	private readonly double[] _vx = new double[PhysVerts];
	private readonly double[] _vy = new double[PhysVerts];
	private readonly double[] _dx = new double[PhysVerts];
	private readonly double[] _dy = new double[PhysVerts];
	private readonly double[] _grabDist = new double[PhysVerts];
	private readonly double[] _midX = new double[PhysN * RendN];
	private readonly double[] _midY = new double[PhysN * RendN];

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

	private static CubicTap[] BuildCatmullRomBasis()
	{
		var taps = new CubicTap[RendN];
		for (int k = 0; k < RendN; k++)
		{
			double s = (k * PhysDiv) / (double) RendDiv;
			int seg = Math.Min(PhysDiv - 1, (int) Math.Floor(s));
			double t = s - seg;
			double t2 = t * t;
			double t3 = t2 * t;

			double wm1 = 0.5 * (-t + 2.0 * t2 - t3);
			double w0 = 0.5 * (2.0 - 5.0 * t2 + 3.0 * t3);
			double w1 = 0.5 * (t + 4.0 * t2 - 3.0 * t3);
			double w2 = 0.5 * (-t2 + t3);

			if (seg == 0)
			{
				// Fold reflected ghost node p[-1] = 2*p[0] - p[1] directly into weights
				taps[k] = new CubicTap(0, 1, 2, 3, w0 + 2.0 * wm1, w1 - wm1, w2, 0.0);
			}
			else if (seg == PhysDiv - 1)
			{
				// Fold reflected ghost node p[N] = 2*p[N-1] - p[N-2] directly into weights
				taps[k] = new CubicTap(PhysN - 4, PhysN - 3, PhysN - 2, PhysN - 1, 0.0, wm1, w0 - w2, w1 + 2.0 * w2);
			}
			else
			{
				taps[k] = new CubicTap(seg - 1, seg, seg + 1, seg + 2, wm1, w0, w1, w2);
			}
		}
		return taps;
	}

	public StickerMesh(Canvas hostCanvas, BitmapSource stickerTex, Rect initialCardDip, double uGrab, double vGrab)
	{
		_hostCanvas = hostCanvas;
		_originDip = initialCardDip;
		_uGrab = Math.Clamp(uGrab, 0.05, 0.95);
		_vGrab = Math.Clamp(vGrab, 0.05, 0.95);

		double hostW = Math.Max(64, hostCanvas.Width);
		double hostH = Math.Max(64, hostCanvas.Height);

		for (int r = 0; r < PhysN; r++)
		{
			double v = r / (double) PhysDiv;
			for (int c = 0; c < PhysN; c++)
			{
				double u = c / (double) PhysDiv;
				int idx = r * PhysN + c;
				_px[idx] = initialCardDip.X + u * initialCardDip.Width;
				_py[idx] = initialCardDip.Y + v * initialCardDip.Height;
			}
		}
		RebuildGrabDist();

		_positions = new Point3DCollection(RendVerts);
		var uvs = new PointCollection(RendVerts);
		var indices = new Int32Collection(RendDiv * RendDiv * 6);

		for (int r = 0; r < RendN; r++)
		{
			double v = r / (double) RendDiv;
			for (int c = 0; c < RendN; c++)
			{
				double u = c / (double) RendDiv;
				double x = initialCardDip.X + u * initialCardDip.Width;
				double y = initialCardDip.Y + v * initialCardDip.Height;
				_positions.Add(new Point3D(x, -y, 0.0));
				uvs.Add(new Point(u, v));
			}
		}

		for (int r = 0; r < RendDiv; r++)
		{
			for (int c = 0; c < RendDiv; c++)
			{
				int i0 = r * RendN + c;
				int i1 = i0 + 1;
				int i2 = i0 + RendN;
				int i3 = i2 + 1;
				if (((r + c) & 1) == 0)
				{
					indices.Add(i0); indices.Add(i2); indices.Add(i1);
					indices.Add(i1); indices.Add(i2); indices.Add(i3);
				}
				else
				{
					indices.Add(i0); indices.Add(i2); indices.Add(i3);
					indices.Add(i0); indices.Add(i3); indices.Add(i1);
				}
			}
		}

		uvs.Freeze();
		indices.Freeze();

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

	private void RebuildGrabDist()
	{
		for (int r = 0; r < PhysN; r++)
		{
			double v = r / (double) PhysDiv;
			for (int c = 0; c < PhysN; c++)
			{
				double u = c / (double) PhysDiv;
				double du = u - _uGrab;
				double dv = v - _vGrab;
				double dSmooth = Math.Sqrt(du * du + dv * dv + 0.04) - 0.2;
				_grabDist[r * PhysN + c] = Math.Clamp(dSmooth / 0.95, 0.0, 1.0);
			}
		}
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
		RebuildGrabDist();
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
			double cx = _originDip.X + _originDip.Width * 0.5;
			double cy = _originDip.Y + _originDip.Height * 0.5;
			for (int i = 0; i < PhysVerts; i++)
			{
				double rx = _px[i] - cx;
				double ry = _py[i] - cy;
				double wave = 1.0 - _grabDist[i] * 0.55;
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
		for (int i = 0; i < PhysVerts; i++)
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
		RebuildGrabDist();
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
		if (dt > 0.032) dt = 0.032;
		_phaseElapsed += dt;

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

		double pullDist = Math.Sqrt(_leadOffset.X * _leadOffset.X + _leadOffset.Y * _leadOffset.Y);
		double velFactor = Math.Clamp(spd / 1400.0, 0.0, 1.0);
		double distFactor = Math.Clamp(pullDist / 140.0, 0.0, 1.0);

		double absJ = Math.Abs(_jelly);
		double swirlBase = Math.Clamp((_leadVel.X * 0.00032) + ((_uGrab - 0.5) * distFactor * 0.36), -0.42, 0.42) * _jelly;
		double rawPinch = 0.24 * Math.Max(velFactor, distFactor * 0.65) * _jelly;
		double pinchStrength = rawPinch >= 0.0 ? 0.72 * Math.Tanh(rawPinch / 0.72) : rawPinch;
		double lagJ = Math.Min(absJ, 1.42);
		double wobJ = Math.Min(absJ, 1.85);
		double extraWhip = _jelly > 1.0 ? (_jelly - 1.0) * 0.045 : (_jelly < 0.0 ? _jelly * 0.055 : 0.0);

		for (int r = 0; r < PhysN; r++)
		{
			double v = r / (double) PhysDiv;
			for (int c = 0; c < PhysN; c++)
			{
				double u = c / (double) PhysDiv;
				int idx = r * PhysN + c;

				double relX = (u - _uGrab) * baseW;
				double relY = (v - _vGrab) * baseH;
				double dNorm = _grabDist[idx];

				double theta = swirlBase * dNorm * (0.6 + 0.4 * dNorm);
				double cosT = Math.Cos(theta);
				double sinT = Math.Sin(theta);
				double rx = relX * cosT - relY * sinT;
				double ry = relX * sinT + relY * cosT;

				double lat = rx * perpX + ry * perpY;
				double pinch = lat * pinchStrength * dNorm;
				rx -= perpX * pinch;
				ry -= perpY * pinch;

				double whipScale = extraWhip * dNorm;
				double tx = grabScreenX + rx - Math.Clamp(_leadVel.X * whipScale, -24000.0, 24000.0);
				double ty = grabScreenY + ry - Math.Clamp(_leadVel.Y * whipScale, -24000.0, 24000.0);

				_dx[idx] = _px[idx] - tx;
				_dy[idx] = _py[idx] - ty;
			}
		}

		const double kMem = 150.0;
		for (int r = 0; r < PhysN; r++)
		{
			for (int c = 0; c < PhysN; c++)
			{
				int idx = r * PhysN + c;
				double dNorm = _grabDist[idx];

				double sumX = 0.0, sumY = 0.0;
				int nb = 0;
				if (c > 0) { sumX += _dx[idx - 1]; sumY += _dy[idx - 1]; nb++; }
				if (c < PhysDiv) { sumX += _dx[idx + 1]; sumY += _dy[idx + 1]; nb++; }
				if (r > 0) { sumX += _dx[idx - PhysN]; sumY += _dy[idx - PhysN]; nb++; }
				if (r < PhysDiv) { sumX += _dx[idx + PhysN]; sumY += _dy[idx + PhysN]; nb++; }
				double lapX = (sumX / nb) - _dx[idx];
				double lapY = (sumY / nb) - _dy[idx];

				double omega = Math.Max(4.5, 54.0 - 35.0 * lagJ * dNorm);
				double zeta = Math.Max(0.03, 0.86 - 0.44 * wobJ * dNorm);
				double k = omega * omega;
				double damp = 2.0 * zeta * omega;

				double ax = -k * _dx[idx] + kMem * lapX - damp * _vx[idx];
				double ay = -k * _dy[idx] + kMem * lapY - damp * _vy[idx];

				_vx[idx] += ax * h;
				_vy[idx] += ay * h;
				_px[idx] += _vx[idx] * h;
				_py[idx] += _vy[idx] * h;
			}
		}
	}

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
		double zeta = Bounce(toSticker ? 0.36 : 0.62);

		for (int r = 0; r < PhysN; r++)
		{
			double v = r / (double) PhysDiv;
			for (int c = 0; c < PhysN; c++)
			{
				double u = c / (double) PhysDiv;
				int idx = r * PhysN + c;
				_dx[idx] = _px[idx] - (_targetDip.X + u * _targetDip.Width);
				_dy[idx] = _py[idx] - (_targetDip.Y + v * _targetDip.Height);
			}
		}

		const double kMem = 110.0;
		for (int r = 0; r < PhysN; r++)
		{
			for (int c = 0; c < PhysN; c++)
			{
				int idx = r * PhysN + c;
				double dNorm = _grabDist[idx];

				double sumX = 0.0, sumY = 0.0;
				int nb = 0;
				if (c > 0) { sumX += _dx[idx - 1]; sumY += _dy[idx - 1]; nb++; }
				if (c < PhysDiv) { sumX += _dx[idx + 1]; sumY += _dy[idx + 1]; nb++; }
				if (r > 0) { sumX += _dx[idx - PhysN]; sumY += _dy[idx - PhysN]; nb++; }
				if (r < PhysDiv) { sumX += _dx[idx + PhysN]; sumY += _dy[idx + PhysN]; nb++; }
				double lapX = (sumX / nb) - _dx[idx];
				double lapY = (sumY / nb) - _dy[idx];

				double omega = toSticker ? Math.Clamp(30.0 - 9.5 * dispJ * dNorm, 8.0, 62.0) : Math.Clamp(36.0 - 8.0 * dispJ * dNorm, 10.0, 62.0);
				double k = omega * omega;
				double damp = 2.0 * zeta * omega;

				double ax = -k * _dx[idx] + kMem * lapX - damp * _vx[idx];
				double ay = -k * _dy[idx] + kMem * lapY - damp * _vy[idx];

				_vx[idx] += ax * h;
				_vy[idx] += ay * h;
				_px[idx] += _vx[idx] * h;
				_py[idx] += _vy[idx] * h;

				double absErr = Math.Abs(_dx[idx]) + Math.Abs(_dy[idx]);
				if (absErr > maxErr) maxErr = absErr;
				double spd = Math.Abs(_vx[idx]) + Math.Abs(_vy[idx]);
				if (spd > maxSpd) maxSpd = spd;
			}
		}
	}

	private void SnapVerticesToRect(Rect rc)
	{
		for (int r = 0; r < PhysN; r++)
		{
			double v = r / (double) PhysDiv;
			for (int c = 0; c < PhysN; c++)
			{
				double u = c / (double) PhysDiv;
				int idx = r * PhysN + c;
				_px[idx] = rc.X + u * rc.Width;
				_py[idx] = rc.Y + v * rc.Height;
				_vx[idx] = 0;
				_vy[idx] = 0;
			}
		}
	}

	private void FlushPositions()
	{
		// Pass 1: horizontal Catmull-Rom interpolation (11 -> 49 columns per physics row)
		for (int r = 0; r < PhysN; r++)
		{
			int rowBase = r * PhysN;
			int midBase = r * RendN;
			for (int c = 0; c < RendN; c++)
			{
				ref readonly var b = ref Basis[c];
				int i0 = rowBase + b.I0, i1 = rowBase + b.I1, i2 = rowBase + b.I2, i3 = rowBase + b.I3;
				_midX[midBase + c] = b.W0 * _px[i0] + b.W1 * _px[i1] + b.W2 * _px[i2] + b.W3 * _px[i3];
				_midY[midBase + c] = b.W0 * _py[i0] + b.W1 * _py[i1] + b.W2 * _py[i2] + b.W3 * _py[i3];
			}
		}

		// Pass 2: vertical Catmull-Rom interpolation (11 -> 49 rows) with single detached mesh upload
		_mesh.Positions = null;
		for (int r = 0; r < RendN; r++)
		{
			ref readonly var b = ref Basis[r];
			int r0 = b.I0 * RendN, r1 = b.I1 * RendN, r2 = b.I2 * RendN, r3 = b.I3 * RendN;
			int outBase = r * RendN;
			for (int c = 0; c < RendN; c++)
			{
				double x = b.W0 * _midX[r0 + c] + b.W1 * _midX[r1 + c] + b.W2 * _midX[r2 + c] + b.W3 * _midX[r3 + c];
				double y = b.W0 * _midY[r0 + c] + b.W1 * _midY[r1 + c] + b.W2 * _midY[r2 + c] + b.W3 * _midY[r3 + c];
				if (!double.IsFinite(x)) x = _targetDip.X;
				if (!double.IsFinite(y)) y = _targetDip.Y;
				_positions[outBase + c] = new Point3D(x, -y, 0.0);
			}
		}
		_mesh.Positions = _positions;
	}
}
