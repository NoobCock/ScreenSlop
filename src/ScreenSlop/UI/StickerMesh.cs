using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ScreenSlop;

// 260Hz hardware D3D9 17x17 spring-vortex deformable sticker sheet hosted directly on ShotToastWin's resident monitor surface:
//   Phase 1 (Dragging): grabbed region leads cursor (tacky peel below threshold -> 1:1 full-screen follow above threshold),
//                       trailing sheet lags & curls with vortex torque and lateral streamline pinch.
//   Phase 2 (Settling): C1-continuous handoff (exact per-vertex position & velocity preserved) into underdamped traveling-wave
//                       jelly expansion toward final sticker bounds, then zero-twitch uncloak of pre-rendered StickerWin.
//   Phase 3 (Reverting): smooth spring return to the original toast card if released below threshold.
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

    // 0 = dragging, 1 = settling to sticker, 2 = reverting to toast
    private int _phase;
    private long _lastTicks;
    private double _phaseElapsed;
    private bool _active;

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

    public static BitmapSource BakeCardTexture(BitmapSource screenshot, double cardW, double cardH, int borderDip, double dpiScale)
    {
        double ws = Math.Max(0.5, dpiScale);
        int pxW = Math.Clamp((int) Math.Round(cardW * ws), 32, 2048);
        int pxH = Math.Clamp((int) Math.Round(cardH * ws), 32, 2048);

        double dipW = pxW / ws;
        double dipH = pxH / ws;
        double pad = Math.Max(0, borderDip);
        double vw = Math.Max(8.0, dipW - (pad > 0 ? (pad + 1.0) * 2.0 : 2.0));
        double vh = Math.Max(8.0, dipH - (pad > 0 ? (pad + 1.0) * 2.0 : 2.0));
        double outerRad = pad > 0 ? Math.Clamp(Math.Min(vw, vh) * 0.12 + pad * 0.75, 4.0, 11.0) : 2.0;
        double innerRad = pad > 0 ? Math.Max(1.5, outerRad - pad - 0.5) : 1.5;

        var img = new Image
        {
            Source = screenshot,
            Width = vw,
            Height = vh,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var inner = new Border
        {
            Width = vw,
            Height = vh,
            Clip = new RectangleGeometry(new Rect(0, 0, vw, vh), innerRad, innerRad),
            Child = img
        };

        var outer = new Border
        {
            Width = dipW,
            Height = dipH,
            Padding = new Thickness(pad),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(outerRad),
            Background = pad > 0 ? new SolidColorBrush(Color.FromRgb(252, 252, 254)) : Brushes.Transparent,
            BorderBrush = pad > 0
                ? new SolidColorBrush(Color.FromArgb(72, 0, 0, 0))
                : new SolidColorBrush(Color.FromArgb(92, 132, 142, 158)),
            Child = inner
        };

        outer.Measure(new Size(dipW, dipH));
        outer.Arrange(new Rect(0, 0, dipW, dipH));

        var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * ws, 96.0 * ws, PixelFormats.Pbgra32);
        rtb.Render(outer);
        rtb.Freeze();
        return rtb;
    }

    public void StartDrag()
    {
        if (_active) return;
        _phase = 0;
        _phaseElapsed = 0;
        _hostCanvas.Children.Add(_vp);
        _lastTicks = Stopwatch.GetTimestamp();
        _active = true;
        CompositionTarget.Rendering += OnFrame;
    }

    public void UpdateDrag(double leadDxDip, double leadDyDip, double threshDip)
    {
        _leadOffset = new Point(leadDxDip, leadDyDip);
        double dist = Math.Sqrt(leadDxDip * leadDxDip + leadDyDip * leadDyDip);
        // Subtle organic breathing scale as sticker peels free from corner
        _pullScale = 1.0 + 0.14 * Math.Clamp((dist - threshDip * 0.35) / Math.Max(16.0, threshDip * 2.2), 0.0, 1.0);
    }

    public void ReleaseToSticker(Rect targetLocalDip, StickerWin cloakedTarget, Vector clickImpulse, Action onFinished)
    {
        _targetDip = targetLocalDip;
        _cloakedSticker = cloakedTarget;
        _onFinished = onFinished;
        _phase = 1;
        _phaseElapsed = 0;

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
                _vx[i] = rx * 2.6 + clickImpulse.X * 190.0 * wave;
                _vy[i] = ry * 2.6 + clickImpulse.Y * 190.0 * wave;
            }
            _hostCanvas.Children.Add(_vp);
            _lastTicks = Stopwatch.GetTimestamp();
            _active = true;
            CompositionTarget.Rendering += OnFrame;
        }
    }

    public void RevertToOrigin(Action onReverted)
    {
        _targetDip = _originDip;
        _onReverted = onReverted;
        _phase = 2;
        _phaseElapsed = 0;
    }

    public void AbortImmediate() => FinishOrAbortImmediate(revealSticker: false);

    public void FinishOrAbortImmediate(bool revealSticker)
    {
        var sticker = _cloakedSticker;
        StopLoop();
        _cloakedSticker = null;
        _onFinished = null;
        _onReverted = null;
        if (revealSticker && sticker != null)
            sticker.RevealFromCloak();
    }

    private void StopLoop()
    {
        if (_active)
        {
            _active = false;
            CompositionTarget.Rendering -= OnFrame;
        }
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

        double maxErr = 0.0;
        double maxSpd = 0.0;
        for (int s = 0; s < steps; s++)
            StepJellySettle(h, out maxErr, out maxSpd);
        FlushPositions();

        double maxDur = _phase == 1 ? 0.72 : 0.42;
        if ((_phaseElapsed >= 0.16 && maxErr < 0.22 && maxSpd < 6.0) || _phaseElapsed >= maxDur)
        {
            SnapVerticesToRect(_targetDip);
            FlushPositions();

            int finishedPhase = _phase;
            var sticker = _cloakedSticker;
            var finCb = _onFinished;
            var revCb = _onReverted;
            _cloakedSticker = null;
            _onFinished = null;
            _onReverted = null;

            if (finishedPhase == 1 && sticker != null)
                sticker.RevealFromCloak();

            StopLoop();
            if (finishedPhase == 1) finCb?.Invoke();
            else revCb?.Invoke();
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
        double swirlBase = Math.Clamp((_leadVel.X * 0.00032) + ((_uGrab - 0.5) * distFactor * 0.36), -0.42, 0.42);
        double pinchStrength = 0.24 * Math.Max(velFactor, distFactor * 0.65);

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

                // Streamline peel necking: trailing sheet narrows gently toward the pull axis like peeled vinyl
                double lat = rx * perpX + ry * perpY;
                double pinch = lat * pinchStrength * dNorm;
                rx -= perpX * pinch;
                ry -= perpY * pinch;

                double tx = grabScreenX + rx;
                double ty = grabScreenY + ry;

                // Grab point tracks finger crisply (omega=54, near-critically damped); trailing corners lag & wobble softly (omega=19, underdamped)
                double omega = 54.0 - 35.0 * Math.Pow(dNorm, 0.75);
                double zeta = 0.86 - 0.44 * dNorm;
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

    private void StepJellySettle(double h, out double maxErr, out double maxSpd)
    {
        maxErr = 0.0;
        maxSpd = 0.0;
        bool toSticker = _phase == 1;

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
                // Traveling wave dispersion: grab zone arrives slightly faster than outer corners -> authentic wobbly sticker slap!
                double omega = toSticker ? (30.0 - 9.5 * dNorm) : (36.0 - 8.0 * dNorm);
                double zeta = toSticker ? 0.36 : 0.62;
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
            _positions[i] = new Point3D(_px[i], -_py[i], 0.0);
    }
}
