using System;
using System.Windows;
using System.Windows.Input;

namespace ScreenSlop;

public partial class OverlayWin
{
    // 0=none, 1=dragNewSel, 2=moveSel, 3=resizeSel, 4=drawAnn, 5=moveAnn, 6=resizeAnn
    private int _dragMode;
    private int _downX, _downY;
    private PxRect _origSel;
    private int _resizeDir;
    private int _annHandle = -1;

    private void OnCanvasRightDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsActiveTop || _shot == null || _runningScroll || !ReferenceEquals(e.OriginalSource, HudCanvas)) return;
        var (px, py) = ToPx(e.GetPosition(HudCanvas));
        _curX = px; _curY = py;

        if (CancelScrollPickIfActive())
        {
            e.Handled = true;
            return;
        }

        if (IsPropNumFocused())
            Focus();

        if (InlineTxt.Visibility == Visibility.Visible)
        {
            CommitInlineText();
            Focus();
            Repaint();
            e.Handled = true;
            return;
        }

        if (_hasSel)
        {
            var prevSel = _sel;
            _hasSel = false;
            _sel = default;
            _selHwnd = IntPtr.Zero;
            _items.Clear();
            _undo.Clear();
            _redo.Clear();
            _active = null;
            _tool = ToolKind.None;
            HideToolbar();
            SyncSnapNow(prevSel);
            var hit = _shot.HitSnapWin(px, py);
            _hoverHwnd = hit.Hwnd;
            SetHoverTarget(hit.Bounds, animate: App.Inst.Config.AnimOverlay);
            Cursor = Cursors.Cross;
            Repaint();
        }
        else
        {
            Disengage();
        }
        e.Handled = true;
    }

    private async void OnCanvasLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsActiveTop || _shot == null || _runningScroll || !ReferenceEquals(e.OriginalSource, HudCanvas)) return;
        var (px, py) = ToPx(e.GetPosition(HudCanvas));
        _curX = px; _curY = py;

        if (_pickingScrollPt)
        {
            e.Handled = true;
            await ExecuteScrollCaptureAtAsync(px, py);
            return;
        }

        if (IsPropNumFocused())
            Focus();

        if (InlineTxt.Visibility == Visibility.Visible)
        {
            CommitInlineText();
            Focus();
            Repaint();
        }

        if (e.ClickCount == 2 && _hasSel)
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
            if (_tool == ToolKind.None && _sel.Contains(px, py))
            {
                await CopyAndCloseAsync();
                e.Handled = true;
                return;
            }
        }

        _downX = px; _downY = py;

        if (!_hasSel)
        {
            _dragMode = 1;
            _sel = default;
            HudCanvas.CaptureMouse();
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
                _dragMode = 6;
                HideToolbarTemp();
                HudCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        int ch = HitCropHandle(px, py);
        if (ch >= 0 && (_tool == ToolKind.None || !_sel.Contains(px, py) || NearCropEdge(px, py)))
        {
            _resizeDir = ch;
            _origSel = _sel;
            _dragMode = 3;
            HideToolbarTemp();
            HudCanvas.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (_sel.Contains(px, py))
        {
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].HitBody(px, py, HandleTolPx()))
                {
                    _active = _items[i];
                    SyncFromActive(_active);
                    PushUndo();
                    _dragMode = 5;
                    RefreshPropBar();
                    Repaint();
                    HudCanvas.CaptureMouse();
                    e.Handled = true;
                    return;
                }
            }
        }

        _active = null;
        RefreshPropBar();

        if (_tool != ToolKind.None && _sel.Contains(px, py))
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
                _dragMode = 4;
                HideToolbarTemp();
                HudCanvas.CaptureMouse();
                Repaint();
                e.Handled = true;
                return;
            }
        }

        if (_tool == ToolKind.None && _sel.Contains(px, py))
        {
            _origSel = _sel;
            _dragMode = 2;
            HideToolbarTemp();
            HudCanvas.CaptureMouse();
            e.Handled = true;
        }
        else if (_tool == ToolKind.None && !_sel.Contains(px, py))
        {
            _items.Clear();
            _undo.Clear();
            _redo.Clear();
            _hasSel = false;
            _selHwnd = IntPtr.Zero;
            _dragMode = 1;
            HideToolbar();
            HudCanvas.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnCanvasMove(object sender, MouseEventArgs e)
    {
        if (!IsActiveTop || _shot == null || _runningScroll) return;
        var (px, py) = ToPx(e.GetPosition(HudCanvas));
        _curX = px; _curY = py;

        if (_pickingScrollPt)
        {
            Cursor = Cursors.ScrollS;
            Repaint();
            return;
        }

        switch (_dragMode)
        {
            case 0:
                if (!_hasSel)
                {
                    var hit = _shot.HitSnapWin(px, py);
                    _hoverHwnd = hit.Hwnd;
                    SetHoverTarget(hit.Bounds, animate: App.Inst.Config.AnimOverlay);
                    Cursor = Cursors.Cross;
                }
                else
                {
                    UpdateHoverCursor(px, py);
                }
                Repaint();
                break;

            case 1:
                if (Math.Abs(px - _downX) >= 3 || Math.Abs(py - _downY) >= 3)
                {
                    StopSnapAnim();
                    _selHwnd = IntPtr.Zero;
                    _sel = PxRect.FromPts(_downX, _downY, px, py).Clamp(_shot.W, _shot.H);
                }
                Repaint();
                break;

            case 2:
                int nx = Math.Clamp(_origSel.X + (px - _downX), 0, _shot.W - _origSel.W);
                int ny = Math.Clamp(_origSel.Y + (py - _downY), 0, _shot.H - _origSel.H);
                _sel = new PxRect(nx, ny, _origSel.W, _origSel.H);
                Repaint();
                break;

            case 3:
                _sel = ApplyCropResize(_origSel, _resizeDir, px, py).Clamp(_shot.W, _shot.H);
                Repaint();
                break;

            case 4:
                if (_creating != null)
                {
                    int cx = Math.Clamp(px, _sel.X, _sel.R);
                    int cy = Math.Clamp(py, _sel.Y, _sel.B);
                    _creating.DragCreate(cx, cy);
                    Repaint();
                }
                break;

            case 5:
                if (_active != null)
                {
                    _active.MoveBy(px - _downX, py - _downY);
                    _downX = px; _downY = py;
                    Repaint();
                }
                break;

            case 6:
                if (_active != null)
                {
                    _active.MoveHandle(_annHandle, px, py);
                    Repaint();
                }
                break;
        }
    }

    private async void OnCanvasLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (!IsActiveTop || _shot == null || _dragMode == 0) return;
        int mode = _dragMode;
        _dragMode = 0;
        if (HudCanvas.IsMouseCaptured)
            HudCanvas.ReleaseMouseCapture();

        if (mode == 1)
        {
            if (_sel.W < 3 || _sel.H < 3)
            {
                _sel = _hover;
                _selHwnd = _hoverHwnd;
            }
            else
            {
                _selHwnd = _shot.ResolveWinForBox(_sel, IntPtr.Zero);
            }

            if (_sel.W >= 2 && _sel.H >= 2)
            {
                StopSnapAnim();
                _hasSel = true;
                if (!App.Inst.Config.EditAfterSelect)
                {
                    await FinishDirectAsync();
                    return;
                }
                ShowToolbar();
            }
        }
        else if (mode == 4)
        {
            if (_creating != null && _creating.IsDegenerate())
            {
                _items.Remove(_creating);
                if (_undo.Count > 0) _undo.Pop();
            }
            _creating = null;
            SyncUndoButtons();
            ShowToolbar();
        }
        else if (mode is 2 or 3 or 5 or 6)
        {
            if (mode is 2 or 3)
                _selHwnd = _shot.ResolveWinForBox(_sel, IntPtr.Zero);
            ShowToolbar();
        }

        Repaint();
    }

    protected override async void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!IsActiveTop || _shot == null || _runningScroll) return;

        Key k = e.Key == Key.System ? e.SystemKey : (e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key);
        ModifierKeys mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control);
        bool shift = mods.HasFlag(ModifierKeys.Shift);
        bool altOrWin = mods.HasFlag(ModifierKeys.Alt) || mods.HasFlag(ModifierKeys.Windows);

        if (InlineTxt.Visibility == Visibility.Visible && InlineTxt.IsKeyboardFocusWithin)
        {
            if (k == Key.Escape) { CancelInlineText(); Focus(); e.Handled = true; }
            else if (k == Key.Enter && ctrl) { CommitInlineText(); Focus(); Repaint(); e.Handled = true; }
            return;
        }

        if (HandlePropNumKeyDown(e, k, shift))
            return;

        if (k == Key.F3 && !altOrWin && !ctrl && _hasSel && !_pickingScrollPt)
        {
            PinAndClose();
            e.Handled = true;
            return;
        }

        // block Alt/Win chords & repeated screenshot hotkeys cleanly
        if (altOrWin || k is Key.Snapshot or (>= Key.F1 and <= Key.F24))
        {
            e.Handled = true;
            return;
        }

        if (ctrl)
        {
            if (k == Key.Z) { if (shift) DoRedo(); else DoUndo(); }
            else if (k == Key.Y) { DoRedo(); }
            else if (k == Key.S && _hasSel) { await SaveAsAndCloseAsync(); }
            // swallow all other Ctrl+* chords (including Ctrl+Shift+A!) so they never leak into tool keys
            e.Handled = true;
            return;
        }

        if (k == Key.Escape)
        {
            if (CancelScrollPickIfActive()) { e.Handled = true; return; }
            Disengage();
            e.Handled = true;
            return;
        }
        if (_pickingScrollPt) { e.Handled = true; return; }
        if (k == Key.Enter && _hasSel) { await CopyAndCloseAsync(); e.Handled = true; return; }

        if (k is Key.Delete or Key.Back && _active != null)
        {
            PushUndo();
            _items.Remove(_active);
            _active = null;
            RefreshPropBar();
            Repaint();
            e.Handled = true;
            return;
        }

        if (k == Key.C && (!_hasSel || _dragMode is 1 or 3))
        {
            var col = _shot.PixelAt(_curX, _curY);
            Exporter.CopyTextToClipboard($"#{col.R:X2}{col.G:X2}{col.B:X2}");
            e.Handled = true;
            return;
        }

        int step = shift ? 10 : 1;
        int dx = k == Key.Left ? -step : (k == Key.Right ? step : 0);
        int dy = k == Key.Up ? -step : (k == Key.Down ? step : 0);
        if ((dx != 0 || dy != 0) && _hasSel)
        {
            if (_active != null)
            {
                PushUndo();
                _active.MoveBy(dx, dy);
            }
            else
            {
                int nx = Math.Clamp(_sel.X + dx, 0, _shot.W - _sel.W);
                int ny = Math.Clamp(_sel.Y + dy, 0, _shot.H - _sel.H);
                _sel = new PxRect(nx, ny, _sel.W, _sel.H);
                PlaceToolbar(animate: true, minAnimDistDip: 16.0);
            }
            Repaint();
            e.Handled = true;
            return;
        }

        if (_hasSel)
        {
            if (k == Key.W) { GrabSelectedWindowContent(); e.Handled = true; return; }
            if (k == Key.G) { BeginScrollPickMode(); e.Handled = true; return; }

            ToolKind? tk = k switch
            {
                Key.R => ToolKind.Rect,
                Key.E => ToolKind.Ellipse,
                Key.A => ToolKind.Arrow,
                Key.L => ToolKind.Line,
                Key.P => ToolKind.Pen,
                Key.H => ToolKind.Marker,
                Key.T => ToolKind.Text,
                Key.M => ToolKind.Mosaic,
                _ => null
            };
            if (tk.HasValue) { SelectTool(tk.Value); e.Handled = true; }
        }
    }

    private AnnItem? CreateNewItem(int x, int y)
    {
        if (_shot == null) return null;
        double sc = _shot.MonAt(x, y).Scale;
        int sw = Math.Max(1, (int) Math.Round(_strokeW * sc));
        return _tool switch
        {
            ToolKind.Rect => new BoxAnn(false, x, y, _curColor, sw),
            ToolKind.Ellipse => new BoxAnn(true, x, y, _curColor, sw),
            ToolKind.Arrow => new LineAnn(true, x, y, _curColor, sw),
            ToolKind.Line => new LineAnn(false, x, y, _curColor, sw),
            ToolKind.Pen => new StrokeAnn(false, x, y, _curColor, sw),
            ToolKind.Marker => new StrokeAnn(true, x, y, _curColor, sw),
            ToolKind.Mosaic => new MosaicAnn(_mosKind, _mosRect, x, y,
                Math.Max(4, (int) Math.Round(_mosBrush * sc)),
                Math.Max(2, (int) Math.Round(_mosBlock * sc))),
            _ => null
        };
    }
}
