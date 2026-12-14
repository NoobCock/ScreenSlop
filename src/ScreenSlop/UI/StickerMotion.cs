using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ScreenSlop;

internal sealed partial class StickerWin
{
    private bool _morphing;
    private long _morphStartTicks;
    private Rect _morphStartDip;
    private Rect _morphEndDip;
    private bool _morphVertical;
    private double _morphTiltSign;

    private bool _innerZoomTicking;
    private long _innerZoomLastTicks;
    private double _targetInnerScale;
    private double _zoomFocusSrcX, _zoomFocusSrcY;
    private double _zoomAnchorUx, _zoomAnchorUy;
    private double _zoomFixedViewPxW, _zoomFixedViewPxH;

    private bool _outerZoomTicking;
    private long _outerZoomLastTicks;
    private double _targetOuterScale;
    private double _curOuterCardX, _curOuterCardY;
    private double _targetOuterCardX, _targetOuterCardY;

    private bool _resetTicking;
    private long _resetStartTicks;
    private double _resetScale0;
    private double _resetCardX0, _resetCardY0, _resetCardX1, _resetCardY1;
    private double _resetViewW0, _resetViewH0, _resetOffX0, _resetOffY0;

    private void PresentDirectWithWobble(PxRect startGlobalPx, Vector pullVec, bool fromToast)
    {
        var centerPt = new Win32.POINT
        {
            X = startGlobalPx.Empty ? 200 : startGlobalPx.X + startGlobalPx.W / 2,
            Y = startGlobalPx.Empty ? 200 : startGlobalPx.Y + startGlobalPx.H / 2
        };
        IntPtr hMon = Win32.MonitorFromPoint(centerPt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        bool hasMon = hMon != IntPtr.Zero && Win32.GetMonitorInfo(hMon, ref mi);

        double monScale = 1.0;
        if (hMon != IntPtr.Zero && Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            monScale = dpiX / 96.0;

        int workL = hasMon ? mi.rcWork.Left : 0;
        int workT = hasMon ? mi.rcWork.Top : 0;
        int workW = hasMon ? Math.Max(320, mi.rcWork.W) : Math.Max(320, Win32.GetSystemMetrics(Win32.SM_CXSCREEN));
        int workH = hasMon ? Math.Max(240, mi.rcWork.H) : Math.Max(240, Win32.GetSystemMetrics(Win32.SM_CYSCREEN));

        if (fromToast && hasMon)
        {
            ComputeToastStickerPlacement(_imgPxW, _imgPxH, _borderDip, centerPt, mi, monScale, out _scale, out var targetRc);
            _cardPxX = targetRc.X;
            _cardPxY = targetRc.Y;
        }
        else
        {
            int frameExtraPx = (int) Math.Round(FrameExtraDip() * monScale);
            double maxFit = Math.Min(1.0, Math.Min((workW * 0.90) / _imgPxW, (workH * 0.90) / _imgPxH));
            _scale = Math.Clamp(maxFit, MinZoom, 1.0);
            int halfFrame = frameExtraPx / 2;
            _cardPxX = startGlobalPx.Empty ? workL + 60 : startGlobalPx.X - halfFrame;
            _cardPxY = startGlobalPx.Empty ? workT + 60 : startGlobalPx.Y - halfFrame;
        }

        _host = GetOrCreateStage(_pinTop, _cardPxX + 32, _cardPxY + 32);
        _host.AttachItem(this);

        double ws = WinScale();
        ApplyCardVisualMetrics(ws);

        bool doAnim = (App.TryInst?.Config.AnimUi ?? true) && !startGlobalPx.Empty;
        if (!doAnim)
        {
            SyncRestingLayoutAndWindow();
            _host.UpdateLayout();
            _host.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            _host.EnsureUncloaked();
            return;
        }

        int endWpx = Math.Max(16, (int) Math.Round(_cardUnit.Width * ws));
        int endHpx = Math.Max(16, (int) Math.Round(_cardUnit.Height * ws));
        EnsureStageBounds(
            Math.Min(startGlobalPx.X, _cardPxX),
            Math.Min(startGlobalPx.Y, _cardPxY),
            Math.Max(startGlobalPx.R, _cardPxX + endWpx) - Math.Min(startGlobalPx.X, _cardPxX),
            Math.Max(startGlobalPx.B, _cardPxY + endHpx) - Math.Min(startGlobalPx.Y, _cardPxY),
            ws);

        _morphStartDip = new Rect(
            (startGlobalPx.X - _winPxX) / ws,
            (startGlobalPx.Y - _winPxY) / ws,
            Math.Max(12.0, startGlobalPx.W / ws),
            Math.Max(12.0, startGlobalPx.H / ws));

        _morphEndDip = new Rect(
            (_cardPxX - _winPxX) / ws,
            (_cardPxY - _winPxY) / ws,
            _cardUnit.Width,
            _cardUnit.Height);

        Canvas.SetLeft(_cardUnit, _morphEndDip.X);
        Canvas.SetTop(_cardUnit, _morphEndDip.Y);

        _morphVertical = Math.Abs(pullVec.Y) >= Math.Abs(pullVec.X);
        _morphTiltSign = Math.Abs(pullVec.X) > 0.15 ? Math.Sign(pullVec.X) : (pullVec.Y < 0 ? 1.0 : -1.0);

        Subpx.Begin(_cardUnit);
        _morphStartTicks = Stopwatch.GetTimestamp();
        _morphing = true;
        ApplyMorphFrame(0.0);
        _host.UpdateLayout();
        _host.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        _host.EnsureUncloaked();
        CompositionTarget.Rendering += OnMorphFrame;
    }

    private void OnMorphFrame(object? sender, EventArgs e)
    {
        if (!_morphing || _closing)
        {
            StopMorph();
            return;
        }

        double t = Math.Clamp((Stopwatch.GetTimestamp() - _morphStartTicks) / (Stopwatch.Frequency * 0.50), 0.0, 1.0);
        if (t >= 1.0)
        {
            StopMorph();
            SyncRestingLayoutAndWindow();
            return;
        }

        ApplyMorphFrame(t);
    }

    private void ApplyMorphFrame(double t)
    {
        double k = Md3EmphasizedEase.EvalDecel(t);

        double startCx = _morphStartDip.X + _morphStartDip.Width * 0.5;
        double startCy = _morphStartDip.Y + _morphStartDip.Height * 0.5;
        double endCx = _morphEndDip.X + _morphEndDip.Width * 0.5;
        double endCy = _morphEndDip.Y + _morphEndDip.Height * 0.5;

        double baseSx = (_morphStartDip.Width + (_morphEndDip.Width - _morphStartDip.Width) * k) / Math.Max(1.0, _morphEndDip.Width);
        double baseSy = (_morphStartDip.Height + (_morphEndDip.Height - _morphStartDip.Height) * k) / Math.Max(1.0, _morphEndDip.Height);

        double env = Math.Exp(-5.6 * t) * (1.0 - t);
        double wave = Math.Sin(t * Math.PI * 3.5);
        double stretch = 1.0 + 0.095 * env * wave;
        double squash = 1.0 - 0.072 * env * wave;

        _wobbleSc.ScaleX = baseSx * (_morphVertical ? squash : stretch);
        _wobbleSc.ScaleY = baseSy * (_morphVertical ? stretch : squash);
        _wobbleRot.Angle = _morphTiltSign * 2.6 * env * Math.Sin(t * Math.PI * 2.7);
        _wobbleTr.X = (startCx - endCx) * (1.0 - k);
        _wobbleTr.Y = (startCy - endCy) * (1.0 - k);
    }

    private void StopMorph()
    {
        if (!_morphing) return;
        _morphing = false;
        CompositionTarget.Rendering -= OnMorphFrame;
        _wobbleSc.ScaleX = 1.0;
        _wobbleSc.ScaleY = 1.0;
        _wobbleRot.Angle = 0.0;
        _wobbleTr.X = 0.0;
        _wobbleTr.Y = 0.0;
        Subpx.End(_cardUnit);
    }

    private void OnInnerZoomFrame(object? sender, EventArgs e)
    {
        if (!_innerZoomTicking || _closing)
        {
            StopInnerZoomAnim();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _innerZoomLastTicks) / (double) Stopwatch.Frequency, 0.0005, 0.04);
        _innerZoomLastTicks = now;

        double alpha = 1.0 - Math.Exp(-26.0 * dt);
        double next = _scale + (_targetInnerScale - _scale) * alpha;

        if (Math.Abs(_targetInnerScale - next) < 0.0012)
        {
            ApplyInnerZoomScale(_targetInnerScale, WinScale());
            StopInnerZoomAnim();
            return;
        }

        ApplyInnerZoomScale(next, WinScale());
    }

    private void ApplyInnerZoomScale(double nextScale, double ws)
    {
        double nextCropW = Math.Min(_imgPxW, _zoomFixedViewPxW / nextScale);
        double nextCropH = Math.Min(_imgPxH, _zoomFixedViewPxH / nextScale);
        double nextCropX = Math.Clamp(_zoomFocusSrcX - nextCropW * _zoomAnchorUx, 0.0, Math.Max(0.0, _imgPxW - nextCropW));
        double nextCropY = Math.Clamp(_zoomFocusSrcY - nextCropH * _zoomAnchorUy, 0.0, Math.Max(0.0, _imgPxH - nextCropH));

        _scale = nextScale;
        _crop = new Rect(nextCropX, nextCropY, nextCropW, nextCropH);
        ApplyCardVisualMetrics(ws);
    }

    private void StopInnerZoomAnim()
    {
        if (!_innerZoomTicking) return;
        _innerZoomTicking = false;
        CompositionTarget.Rendering -= OnInnerZoomFrame;
    }

    private void OnOuterZoomFrame(object? sender, EventArgs e)
    {
        if (!_outerZoomTicking || _closing)
        {
            StopOuterZoomAnim(syncResting: false);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _outerZoomLastTicks) / (double) Stopwatch.Frequency, 0.0005, 0.04);
        _outerZoomLastTicks = now;

        double ws = WinScale();
        double alpha = 1.0 - Math.Exp(-24.0 * dt);

        double nextScale = _scale + (_targetOuterScale - _scale) * alpha;
        double nextX = _curOuterCardX + (_targetOuterCardX - _curOuterCardX) * alpha;
        double nextY = _curOuterCardY + (_targetOuterCardY - _curOuterCardY) * alpha;

        double frameExPx = FrameExtraDip() * ws;
        double nextW = Math.Max(8.0 * ws, _crop.Width * nextScale) + frameExPx;
        double targetW = Math.Max(8.0 * ws, _crop.Width * _targetOuterScale) + frameExPx;

        if (Math.Abs(_targetOuterScale - nextScale) < 0.0006 &&
            Math.Abs(targetW - nextW) < 0.08 &&
            Math.Abs(_targetOuterCardX - nextX) < 0.06 &&
            Math.Abs(_targetOuterCardY - nextY) < 0.06)
        {
            _scale = _targetOuterScale;
            _curOuterCardX = _targetOuterCardX;
            _curOuterCardY = _targetOuterCardY;
            _cardPxX = (int) _targetOuterCardX;
            _cardPxY = (int) _targetOuterCardY;

            _outerZoomTicking = false;
            CompositionTarget.Rendering -= OnOuterZoomFrame;

            ApplyOuterZoomVisualFrame(ws, _curOuterCardX, _curOuterCardY);
            return;
        }

        _scale = nextScale;
        _curOuterCardX = nextX;
        _curOuterCardY = nextY;
        _cardPxX = (int) Math.Round(nextX);
        _cardPxY = (int) Math.Round(nextY);
        ApplyOuterZoomVisualFrame(ws, nextX, nextY);
    }

    private void ApplyOuterZoomVisualFrame(double ws, double cardXpx, double cardYpx)
    {
        ApplyCardVisualMetrics(ws);
        double cardLeftDip = (cardXpx - _winPxX) / ws;
        double cardTopDip = (cardYpx - _winPxY) / ws;
        Canvas.SetLeft(_cardUnit, cardLeftDip);
        Canvas.SetTop(_cardUnit, cardTopDip);
        PositionSideIslands(ws, cardLeftDip, cardTopDip, Math.Max(16, (int) Math.Round(_cardUnit.Width * ws)));
    }

    private void StopOuterZoomAnim(bool syncResting)
    {
        if (_outerZoomTicking)
        {
            _outerZoomTicking = false;
            CompositionTarget.Rendering -= OnOuterZoomFrame;
            _cardPxX = (int) Math.Round(_curOuterCardX);
            _cardPxY = (int) Math.Round(_curOuterCardY);
            _curOuterCardX = _cardPxX;
            _curOuterCardY = _cardPxY;
        }

        if (syncResting && !_closing)
            SyncRestingLayoutAndWindow();
    }

    internal void StartSmoothResetTo100()
    {
        double ws = WinScale();
        double frameExPx = FrameExtraDip() * ws;

        double curViewW = Math.Max(1.0, _crop.Width * _scale);
        double curViewH = Math.Max(1.0, _crop.Height * _scale);
        double curCardW = curViewW + frameExPx;
        double curCardH = curViewH + frameExPx;

        double curX = _resetTicking || _outerZoomTicking ? _curOuterCardX : _cardPxX;
        double curY = _resetTicking || _outerZoomTicking ? _curOuterCardY : _cardPxY;
        double cx = curX + curCardW * 0.5;
        double cy = curY + curCardH * 0.5;

        double targetCardW = _imgPxW + frameExPx;
        double targetCardH = _imgPxH + frameExPx;
        double targetX = Math.Round(cx - targetCardW * 0.5);
        double targetY = Math.Round(cy - targetCardH * 0.5);

        RefreshMonitorWorkBoundsCache((int) Math.Round(cx), (int) Math.Round(cy));
        if (_hasCachedWork)
        {
            int marginPx = (int) Math.Round(8.0 * ws);
            int workW = Math.Max(64, _cachedWorkR - _cachedWorkL);
            int workH = Math.Max(64, _cachedWorkB - _cachedWorkT);
            if (targetCardW <= workW - marginPx * 2)
                targetX = Math.Clamp(targetX, _cachedWorkL + marginPx, _cachedWorkR - targetCardW - marginPx);
            if (targetCardH <= workH - marginPx * 2)
                targetY = Math.Clamp(targetY, _cachedWorkT + marginPx, _cachedWorkB - targetCardH - marginPx);
        }

        bool alreadyAt100 =
            Math.Abs(_scale - 1.0) < 0.0008 &&
            Math.Abs(_crop.X) < 0.25 &&
            Math.Abs(_crop.Y) < 0.25 &&
            Math.Abs(_crop.Width - _imgPxW) < 0.25 &&
            Math.Abs(_crop.Height - _imgPxH) < 0.25 &&
            Math.Abs(curX - targetX) < 0.5 &&
            Math.Abs(curY - targetY) < 0.5;

        if (alreadyAt100 || !(App.TryInst?.Config.AnimUi ?? true))
        {
            StopResetAnim();
            _crop = new Rect(0, 0, _imgPxW, _imgPxH);
            _scale = 1.0;
            _cardPxX = (int) targetX;
            _cardPxY = (int) targetY;
            SyncRestingLayoutAndWindow();
            return;
        }

        EnsureStageBounds(targetX, targetY, targetCardW, targetCardH, ws);

        _resetScale0 = _scale;
        _resetCardX0 = curX;
        _resetCardY0 = curY;
        _resetCardX1 = targetX;
        _resetCardY1 = targetY;
        _resetViewW0 = curViewW;
        _resetViewH0 = curViewH;
        _resetOffX0 = _crop.X * _scale;
        _resetOffY0 = _crop.Y * _scale;
        _resetStartTicks = Stopwatch.GetTimestamp();

        if (!_resetTicking)
        {
            _resetTicking = true;
            CompositionTarget.Rendering += OnResetAnimFrame;
        }
    }

    private void OnResetAnimFrame(object? sender, EventArgs e)
    {
        if (!_resetTicking || _closing)
        {
            StopResetAnim();
            return;
        }

        double t = Math.Clamp((Stopwatch.GetTimestamp() - _resetStartTicks) / (Stopwatch.Frequency * 0.30), 0.0, 1.0);
        double ws = WinScale();

        if (t >= 1.0)
        {
            StopResetAnim();
            _crop = new Rect(0, 0, _imgPxW, _imgPxH);
            _scale = 1.0;
            _curOuterCardX = _resetCardX1;
            _curOuterCardY = _resetCardY1;
            _cardPxX = (int) _resetCardX1;
            _cardPxY = (int) _resetCardY1;
            SyncRestingLayoutAndWindow();
            SyncMenuState();
            return;
        }

        double k = Md3EmphasizedEase.EvalDecel(t);

        double nextScale = Math.Max(MinZoom, _resetScale0 + (1.0 - _resetScale0) * k);
        double nextViewW = _resetViewW0 + (_imgPxW - _resetViewW0) * k;
        double nextViewH = _resetViewH0 + (_imgPxH - _resetViewH0) * k;
        double nextOffX = _resetOffX0 * (1.0 - k);
        double nextOffY = _resetOffY0 * (1.0 - k);

        double cropW = Math.Clamp(nextViewW / nextScale, 1.0, _imgPxW);
        double cropH = Math.Clamp(nextViewH / nextScale, 1.0, _imgPxH);
        double cropX = Math.Clamp(nextOffX / nextScale, 0.0, Math.Max(0.0, _imgPxW - cropW));
        double cropY = Math.Clamp(nextOffY / nextScale, 0.0, Math.Max(0.0, _imgPxH - cropH));

        double nextX = _resetCardX0 + (_resetCardX1 - _resetCardX0) * k;
        double nextY = _resetCardY0 + (_resetCardY1 - _resetCardY0) * k;

        _scale = nextScale;
        _crop = new Rect(cropX, cropY, cropW, cropH);
        _curOuterCardX = nextX;
        _curOuterCardY = nextY;
        _cardPxX = (int) Math.Round(nextX);
        _cardPxY = (int) Math.Round(nextY);

        ApplyOuterZoomVisualFrame(ws, nextX, nextY);
    }

    private void StopResetAnim()
    {
        if (!_resetTicking) return;
        _resetTicking = false;
        CompositionTarget.Rendering -= OnResetAnimFrame;
        _cardPxX = (int) Math.Round(_curOuterCardX);
        _cardPxY = (int) Math.Round(_curOuterCardY);
    }
}
