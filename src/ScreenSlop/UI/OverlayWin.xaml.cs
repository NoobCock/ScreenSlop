using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenSlop;

public enum ToolKind { None, Rect, Ellipse, Arrow, Line, Pen, Marker, Text, Mosaic }

public partial class OverlayWin : Window
{
    public IntPtr Hwnd { get; private set; }
    public bool IsEngaged { get; private set; }
    public PxRect CurrentBox => _hasSel ? _sel : _hover;

    private bool _forceClosing;
    private Shot? _shot;
    private Action? _onDone;

    private bool _hasSel;
    private PxRect _sel;
    private PxRect _hover;
    private int _curX, _curY;

    internal double _snapX, _snapY, _snapW, _snapH;
    internal bool _snapReady;
    private double _fromX, _fromY, _fromW, _fromH;
    private bool _snapTicking;
    private long _snapStartTicks;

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
    private readonly Stack<List<AnnItem>> _undo = new();
    private readonly Stack<List<AnnItem>> _redo = new();

    private AnnItem? _active;
    private AnnItem? _creating;
    private TextAnn? _editingTxt;
    private int _txtPxX, _txtPxY;

    public OverlayWin()
    {
        InitializeComponent();
        Surface.Owner = this;
        LoadPrefs();
        SetupToolbarUi();
    }

    public void WarmUp()
    {
        if (Hwnd != IntPtr.Zero) return;
        Hwnd = new WindowInteropHelper(this).EnsureHandle();

        var src = HwndSource.FromHwnd(Hwnd);
        src?.AddHook(OverlayWndProc);

        int corner = Win32.DWMWCP_DONOTROUND;
        Win32.DwmSetWindowAttribute(Hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        int backdrop = Win32.DWMSBT_NONE;
        Win32.DwmSetWindowAttribute(Hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

        long ex = Win32.GetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE).ToInt64();
        Win32.SetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex | Win32.WS_EX_TOOLWINDOW));

        // cloak BEFORE first Show() so D3D swapchain & XAML tree warm up 100% invisibly
        Win32.SetCloak(Hwnd, true);
        Left = 0; Top = 0; Width = 64; Height = 64;
        Show();
        UpdateLayout();
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        Hide();
    }

    public void Engage(Shot shot, Action onDone, PxRect initialSel = default)
    {
        WarmUp();
        LoadPrefs();
        ApplyLang();

        _shot = shot;
        _onDone = onDone;
        InitOverlayModeState();
        _hasSel = false;
        _sel = default;
        _dragMode = 0;
        _tool = ToolKind.None;
        _active = null;
        _creating = null;
        _editingTxt = null;
        _items.Clear();
        _undo.Clear();
        _redo.Clear();
        InlineTxt.Visibility = Visibility.Collapsed;
        HideToolbar();
        SyncUndoButtons();

        var (cx, cy) = shot.CursorPx();
        _curX = cx; _curY = cy;
        var initSnap = shot.HitSnapWin(cx, cy);
        _hover = initSnap.Bounds;
        _hoverHwnd = initSnap.Hwnd;
        SyncSnapNow(_hover);

        var preSel = initialSel.Clamp(shot.W, shot.H);
        if (preSel.W >= 2 && preSel.H >= 2)
        {
            _sel = preSel;
            _selHwnd = shot.ResolveWinForBox(preSel, IntPtr.Zero);
            _hasSel = true;
        }

        Cursor = Cursors.Cross;
        IsEngaged = true;

        // cloak -> Show + SetWindowPos -> synchronous D3D Render + DwmFlush -> uncloak = 0.0ms black flash
        Win32.SetCloak(Hwnd, true);
        Show();
        Win32.SetWindowPos(Hwnd, Win32.HWND_TOPMOST, shot.Vx, shot.Vy, shot.W, shot.H,
            Win32.SWP_SHOWWINDOW | Win32.SWP_NOACTIVATE);

        if (_hasSel)
            ShowToolbar();

        Surface.InvalidateVisual();
        UpdateLayout();
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        Win32.DwmFlush();

        Win32.SetCloak(Hwnd, false);
        GrabWin32Focus();
        Activate();
        Focus();
        ShotToastWin.RaiseActiveHostsAbove(Hwnd);
    }

    private void HideImmediate()
    {
        StopSnapAnim();
        if (HudCanvas.IsMouseCaptured)
            HudCanvas.ReleaseMouseCapture();
        InlineTxt.Visibility = Visibility.Collapsed;
        HideToolbar();
        Win32.SetCloak(Hwnd, true);
        Hide();
    }

    public void Disengage()
    {
        if (!IsEngaged) return;
        IsEngaged = false;

        StopSnapAnim();
        if (HudCanvas.IsMouseCaptured)
            HudCanvas.ReleaseMouseCapture();
        InlineTxt.Visibility = Visibility.Collapsed;
        HideToolbar();
        Win32.SetCloak(Hwnd, true);

        var cb = _onDone;
        _onDone = null;
        _shot = null;
        _active = null;
        _creating = null;
        _editingTxt = null;
        _items.Clear();
        _undo.Clear();
        _redo.Clear();

        // Render an empty frame BEFORE Hide() so WPF MIL immediately drops its retained native ref to _shot.Bmp
        Surface.InvalidateVisual();
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);

        Hide();
        if (Hwnd != IntPtr.Zero)
            Win32.SetWindowPos(Hwnd, IntPtr.Zero, 0, 0, 64, 64,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_HIDEWINDOW);

        cb?.Invoke();
    }

    private void SyncSnapNow(PxRect r)
    {
        StopSnapAnim();
        if (r.Empty) { _snapReady = false; return; }
        _snapX = r.X; _snapY = r.Y; _snapW = r.W; _snapH = r.H;
        _snapReady = true;
    }

    private void SetHoverTarget(PxRect next, bool animate)
    {
        if (next == _hover && _snapReady) return;
        _hover = next;
        if (!animate || !_snapReady || next.Empty)
        {
            SyncSnapNow(next);
            return;
        }
        StartSnapAnim();
    }

    private void StartSnapAnim()
    {
        _fromX = _snapX; _fromY = _snapY;
        _fromW = _snapW; _fromH = _snapH;
        _snapStartTicks = Stopwatch.GetTimestamp();
        if (_snapTicking) return;
        _snapTicking = true;
        CompositionTarget.Rendering += OnSnapFrame;
    }

    private void StopSnapAnim()
    {
        if (!_snapTicking) return;
        _snapTicking = false;
        CompositionTarget.Rendering -= OnSnapFrame;
    }

    private void OnSnapFrame(object? sender, EventArgs e)
    {
        if (!IsEngaged || _shot == null || _hasSel || (_dragMode == 1 && !_sel.Empty) || _hover.Empty)
        {
            StopSnapAnim();
            return;
        }

        double t = Math.Clamp((Stopwatch.GetTimestamp() - _snapStartTicks) / (Stopwatch.Frequency * 0.24), 0.0, 1.0);
        // Official MD3 Emphasized Decelerate: cubic-bezier(0.05, 0.7, 0.1, 1.0)
        double k = Md3EmphasizedEase.EvalDecel(t);

        _snapX = _fromX + (_hover.X - _fromX) * k;
        _snapY = _fromY + (_hover.Y - _fromY) * k;
        _snapW = _fromW + (_hover.W - _fromW) * k;
        _snapH = _fromH + (_hover.H - _fromH) * k;

        if (t >= 1.0)
        {
            _snapX = _hover.X; _snapY = _hover.Y;
            _snapW = _hover.W; _snapH = _hover.H;
            StopSnapAnim();
        }

        Repaint();
    }

    public void ForceClose()
    {
        _forceClosing = true;
        IsEngaged = false;
        StopSnapAnim();
        Close();
    }

    public void RestoreTopFocus()
    {
        if (!IsEngaged || Hwnd == IntPtr.Zero) return;
        Win32.SetWindowPos(Hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_SHOWWINDOW);
        GrabWin32Focus();
        Activate();
        if (InlineTxt.Visibility == Visibility.Visible)
            InlineTxt.Focus();
        else
            Focus();
        ShotToastWin.RaiseActiveHostsAbove(Hwnd);
        Repaint();
    }

    public void CollectSnapTargets(List<PxRect> dst)
    {
        if (!IsEngaged || _shot == null) return;
        double ws = WinScale();

        if (BarRoot.Visibility == Visibility.Visible)
        {
            if (PropBar.Visibility == Visibility.Visible && PropBar.ActualWidth > 4)
                AddElemRect(PropBar, ws, dst);
            if (MainBar.ActualWidth > 4)
                AddElemRect(MainBar, ws, dst);
        }

        if (_hasSel && !_sel.Empty)
            dst.Add(_sel);
    }

    private void AddElemRect(FrameworkElement el, double ws, List<PxRect> dst)
    {
        try
        {
            Point tl = el.TranslatePoint(new Point(0, 0), RootGrid);
            Point br = el.TranslatePoint(new Point(el.ActualWidth, el.ActualHeight), RootGrid);
            var r = PxRect.FromPts(
                (int) Math.Round(tl.X * ws),
                (int) Math.Round(tl.Y * ws),
                (int) Math.Round(br.X * ws),
                (int) Math.Round(br.Y * ws));
            if (!r.Empty) dst.Add(r);
        }
        catch { }
    }

    private bool IsActiveTop => IsEngaged && _shot != null && (App.Inst.TopOverlay == null || App.Inst.IsTopOverlay(this));

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.Inst.Exiting && !_forceClosing)
        {
            e.Cancel = true;
            Disengage();
            return;
        }
        base.OnClosing(e);
    }

    private void GrabWin32Focus()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        uint curTid = Win32.GetCurrentThreadId();
        uint fgTid = fg != IntPtr.Zero ? Win32.GetWindowThreadProcessId(fg, out _) : 0;
        bool attached = false;
        if (fgTid != 0 && fgTid != curTid)
            attached = Win32.AttachThreadInput(curTid, fgTid, true);
        Win32.BringWindowToTop(Hwnd);
        Win32.SetForegroundWindow(Hwnd);
        Win32.SetFocus(Hwnd);
        if (attached)
            Win32.AttachThreadInput(curTid, fgTid, false);
    }

    private IntPtr OverlayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_ERASEBKGND)
        {
            if (_shot != null && _shot.MemDc != IntPtr.Zero && wParam != IntPtr.Zero)
                Win32.BitBlt(wParam, 0, 0, _shot.W, _shot.H, _shot.MemDc, 0, 0, Win32.SRCCOPY);
            handled = true;
            return new IntPtr(1);
        }

        if (msg == Win32.WM_GETMINMAXINFO)
        {
            unsafe
            {
                var mmi = (Win32.MINMAXINFO*) lParam;
                mmi->ptMaxSize.X = 32767;
                mmi->ptMaxSize.Y = 32767;
                mmi->ptMaxTrackSize.X = 32767;
                mmi->ptMaxTrackSize.Y = 32767;
            }
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_WINDOWPOSCHANGED)
        {
            if (IsEngaged && ShotToastWin.HasActiveItems)
                ShotToastWin.RaiseActiveHostsAbove(hwnd);
        }

        if (msg == Win32.WM_DPICHANGED)
        {
            // swallow WM_DPICHANGED so multi-monitor virtual desktop span never shifts
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    internal double WinScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    }

    private (int X, int Y) ToPx(Point dip)
    {
        if (_shot == null) return (0, 0);
        double ws = WinScale();
        return (Math.Clamp((int) Math.Round(dip.X * ws), 0, _shot.W),
                Math.Clamp((int) Math.Round(dip.Y * ws), 0, _shot.H));
    }

    private void Repaint() => Surface.InvalidateVisual();

    private void LoadPrefs()
    {
        var c = App.Inst.Config;
        try
        {
            if (ColorConverter.ConvertFromString(c.ColorHex) is Color col)
                _curColor = col;
        }
        catch { }
        _strokeW = Math.Clamp(c.StrokeW, 1, 128);
        _fontSz = Math.Clamp(c.FontSz, 10, 128);
        _mosBrush = Math.Clamp(c.MosaicBrush, 4, 200);
        _mosBlock = Math.Clamp(c.MosaicBlock, 2, 128);
        _mosKind = (MosKind) Math.Clamp(c.MosaicKind, 0, 2);
        _mosRect = c.MosaicRectMode;
        SyncAllPropControls();
    }

    private void PushUndo()
    {
        _undo.Push(_items.Select(i => i.Clone()).ToList());
        _redo.Clear();
        SyncUndoButtons();
    }

    private void DoUndo()
    {
        CommitInlineText();
        if (_undo.Count == 0) return;
        _redo.Push(_items.Select(i => i.Clone()).ToList());
        _items.Clear();
        _items.AddRange(_undo.Pop());
        _active = null;
        SyncUndoButtons();
        RefreshPropBar();
        Repaint();
    }

    private void DoRedo()
    {
        CommitInlineText();
        if (_redo.Count == 0) return;
        _undo.Push(_items.Select(i => i.Clone()).ToList());
        _items.Clear();
        _items.AddRange(_redo.Pop());
        _active = null;
        SyncUndoButtons();
        RefreshPropBar();
        Repaint();
    }

    private async Task FinishDirectAsync()
    {
        if (_shot == null) return;
        CommitInlineText();
        var shot = _shot;
        var sel = _sel;
        var items = _items.ToList();
        HideImmediate();
        await Exporter.DirectOutputAsync(shot, sel, items, App.Inst.Config);
        Disengage();
    }

    private async Task CopyAndCloseAsync()
    {
        if (_shot == null || !_hasSel || _sel.Empty) return;
        CommitInlineText();
        var shot = _shot;
        var sel = _sel;
        var items = _items.ToList();
        HideImmediate();
        await Exporter.DirectOutputAsync(shot, sel, items, App.Inst.Config);
        Disengage();
    }

    private void PinAndClose()
    {
        if (_shot == null || !_hasSel || _sel.Empty) return;
        CommitInlineText();
        var bmp = Exporter.RenderIndependentBitmap(_shot, _sel, _items);
        var globalRc = new PxRect(_shot.Vx + _sel.X, _shot.Vy + _sel.Y, _sel.W, _sel.H);
        var meta = _shot.BuildMeta(_sel.W, _sel.H, _sel, _selHwnd);
        HideImmediate();
        Sfx.Play(App.Inst.Config.SfxDone);
        StickerWin.Spawn(bmp, globalRc, new Vector(0, -1), fromToast: false, meta: meta);
        Disengage();
    }

    private async Task QuickSaveAndCloseAsync()
    {
        if (_shot == null || !_hasSel || _sel.Empty) return;
        CommitInlineText();
        var shot = _shot;
        var sel = _sel;
        var items = _items.ToList();
        HideImmediate();

        await Exporter.QuickSaveOutputAsync(shot, sel, items, App.Inst.Config);
        Disengage();
    }

    private async Task SaveAsAndCloseAsync()
    {
        if (_shot == null || !_hasSel || _sel.Empty) return;
        CommitInlineText();

        Win32.SetWindowPos(Hwnd, Win32.HWND_NOTOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

        var cfg = App.Inst.Config;
        string defExt = cfg.DefaultExt;
        DateTime now = DateTime.Now;
        var meta = _shot.BuildMeta(_sel.W, _sel.H, _sel, _selHwnd);
        string initDir = NameFmt.ResolveDirectory(cfg, now, isPreview: true, out _, meta);
        string initName = NameFmt.ResolveFileName(cfg, now, cfg.AutoIncrement + 1, isPreview: true, out _, meta);
        if (!initName.EndsWith(defExt, StringComparison.OrdinalIgnoreCase))
            initName += defExt;

        var dlg = new SaveFileDialog
        {
            Title = L.S("另存截屏", "Save Screenshot As"),
            InitialDirectory = Directory.Exists(initDir) ? initDir : (Directory.Exists(cfg.SaveDir) ? cfg.SaveDir : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            FileName = initName,
            DefaultExt = defExt,
            FilterIndex = Math.Clamp(cfg.ImgFormat, 0, 4) + 1,
            Filter = L.S(
                "PNG 无损图像 (*.png)|*.png|JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP 图像 (*.webp)|*.webp|AVIF 图像 (*.avif)|*.avif|BMP 位图 (*.bmp)|*.bmp",
                "PNG Image (*.png)|*.png|JPEG Image (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP Image (*.webp)|*.webp|AVIF Image (*.avif)|*.avif|BMP Bitmap (*.bmp)|*.bmp")
        };

        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
        {
            Win32.SetWindowPos(Hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            return;
        }

        var shot = _shot;
        var sel = _sel;
        var items = _items.ToList();
        string path = dlg.FileName;
        HideImmediate();
        await Exporter.SaveAsOutputAsync(shot, sel, items, path, App.Inst.Config);
        Disengage();
    }
}
