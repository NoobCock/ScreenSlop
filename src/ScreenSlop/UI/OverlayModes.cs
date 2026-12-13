using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace ScreenSlop;

public partial class OverlayWin
{
    private IntPtr _selHwnd;
    private IntPtr _hoverHwnd;
    private bool _pickingScrollPt;
    private bool _runningScroll;

    private void InitOverlayModeState()
    {
        _selHwnd = IntPtr.Zero;
        _hoverHwnd = IntPtr.Zero;
        _pickingScrollPt = false;
        _runningScroll = false;
    }

    private IntPtr ResolveCurrentTargetWindow()
    {
        if (_shot == null || !_hasSel || _sel.Empty)
            return IntPtr.Zero;
        return _shot.ResolveWinForBox(_sel, _selHwnd);
    }

    private void SyncCaptureModeButtons()
    {
        bool canGrabWin = !_pickingScrollPt && ResolveCurrentTargetWindow() != IntPtr.Zero;
        BtGrabWin.IsEnabled = canGrabWin;
        ShpGrabWin.Opacity = canGrabWin ? 1.0 : 0.35;

        bool canScroll = _hasSel && _sel.W >= 24 && _sel.H >= 40;
        BtScroll.IsEnabled = canScroll;
        ShpScroll.Opacity = canScroll ? 1.0 : 0.35;
        SetToolVisual(BtScroll, _pickingScrollPt, shp: ShpScroll);
    }

    internal void GrabSelectedWindowContent()
    {
        if (_shot == null || !_hasSel || _sel.Empty || _runningScroll)
            return;

        CancelScrollPickIfActive();
        CommitInlineText();

        IntPtr targetHwnd = ResolveCurrentTargetWindow();
        if (targetHwnd == IntPtr.Zero)
            return;

        if (!Shot.TryGrabWindowUnoccluded(targetHwnd, _shot, out byte[] bgra, out int w, out int h, out PxRect globalExtRc))
            return;

        // If the window sits inside the virtual desktop, replace in-place on the overlay; if hanging off-screen, open in standalone editor so zero pixels clip
        if (globalExtRc.X >= _shot.Vx && globalExtRc.Y >= _shot.Vy &&
            globalExtRc.R <= _shot.Vx + _shot.W && globalExtRc.B <= _shot.Vy + _shot.H)
        {
            _items.Clear();
            _undo.Clear();
            _redo.Clear();
            _active = null;
            _creating = null;
            _tool = ToolKind.None;
            SyncUndoButtons();

            var localRc = new PxRect(globalExtRc.X - _shot.Vx, globalExtRc.Y - _shot.Vy, w, h);
            _shot.BlitRaw(bgra, w, h, localRc);
            _sel = localRc;
            _selHwnd = targetHwnd;
            _hasSel = true;
            ShowToolbar();
            SyncCaptureModeButtons();
            Repaint();
            Focus();
            return;
        }

        var mon = _shot.MonAt(Math.Clamp(_sel.X + _sel.W / 2, 0, _shot.W - 1), Math.Clamp(_sel.Y + _sel.H / 2, 0, _shot.H - 1));
        var fullWinShot = Shot.FromStandaloneBgra(bgra, w, h, globalExtRc.X, globalExtRc.Y, mon.Scale, mon.Handle);
        Disengage();
        ScrollEditWin.Open(fullWinShot, mon.Handle);
    }

    internal void BeginScrollPickMode()
    {
        if (_shot == null || !_hasSel || _sel.W < 24 || _sel.H < 40 || _runningScroll)
            return;

        if (_pickingScrollPt)
        {
            CancelScrollPickIfActive();
            return;
        }

        CommitInlineText();
        _active = null;
        _tool = ToolKind.None;
        _pickingScrollPt = true;
        HideToolbarTemp();
        Cursor = Cursors.ScrollS;
        Repaint();
        Focus();
    }

    internal bool CancelScrollPickIfActive()
    {
        if (!_pickingScrollPt) return false;
        _pickingScrollPt = false;
        ShowToolbar();
        SyncCaptureModeButtons();
        UpdateHoverCursor(_curX, _curY);
        Repaint();
        return true;
    }

    internal async Task ExecuteScrollCaptureAtAsync(int shotPxX, int shotPxY)
    {
        if (_shot == null || !_hasSel || _sel.Empty || _runningScroll) return;

        _pickingScrollPt = false;
        _runningScroll = true;

        var globalSel = new PxRect(_shot.Vx + _sel.X, _shot.Vy + _sel.Y, _sel.W, _sel.H);
        int wheelGlobalX = _shot.Vx + shotPxX;
        int wheelGlobalY = _shot.Vy + shotPxY;
        var hostMon = _shot.MonAt(Math.Clamp(_sel.X + _sel.W / 2, 0, _shot.W - 1),
                                  Math.Clamp(_sel.Y + _sel.H / 2, 0, _shot.H - 1));
        double monScale = hostMon.Scale;
        IntPtr hMon = hostMon.Handle;

        HideToolbar();
        Win32.SetCloak(Hwnd, true);
        Hide();

        ScrollCap.Result? res = null;
        try
        {
            res = await ScrollCap.RunAsync(globalSel, wheelGlobalX, wheelGlobalY);
        }
        finally
        {
            _runningScroll = false;
        }

        // Release full-screen capture overlay completely, then pop open the standalone scrollable & zoomable editor window!
        Disengage();

        if (res is { W: > 0, H: > 0 } ok)
        {
            var stitchedShot = Shot.FromStandaloneBgra(ok.Bgra, ok.W, ok.H, globalSel.X, globalSel.Y, monScale, hMon);
            ScrollEditWin.Open(stitchedShot, hMon);
        }
    }
}
