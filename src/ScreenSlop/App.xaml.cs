using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenSlop;

// Standalone static binding source so VS XAML Designer (WpfSurface.exe, where Application.Current != ScreenSlop.App)
// never faceplants with InvalidCastException while parsing App.xaml style triggers.
public sealed class AnimGate : INotifyPropertyChanged
{
    public static readonly AnimGate Shared = new();
    private bool _enabled = true;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class App : Application, INotifyPropertyChanged
{
    private const int MaxIdleOverlays = 1;
    private static readonly Uri FluentDarkUri = new("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml", UriKind.Absolute);
    private static readonly Uri FluentLightUri = new("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Light.xaml", UriKind.Absolute);

    public static App Inst => (App) Current;
    public static App? TryInst => Current as App;
    public Cfg Config { get; private set; } = new();
    public MainWindow? MainWin { get; private set; }
    public IntPtr MsgHwnd { get; private set; }
    public (bool RegionOk, bool FullOk, bool ActiveOk) HkStatus { get; private set; } = (true, true, true);
    public bool Exiting { get; private set; }
    public bool IsDarkTheme { get; private set; } = true;

    public event PropertyChangedEventHandler? PropertyChanged;
    public bool AnimUiEnabled => Config.AnimUi;

    internal Tray? TrayIcon { get; private set; }

    private HwndSource? _msgHost;
    private readonly List<OverlayWin> _overlayStack = new();
    private readonly Stack<OverlayWin> _idleOverlays = new();
    private readonly HashSet<IntPtr> _openPopupHwnds = new();
    private DispatcherTimer? _idleTrimTimer;
    private bool _spawning;
    private bool _restorePanelOnEmpty;

    public OverlayWin? TopOverlay => _overlayStack.Count > 0 ? _overlayStack[^1] : null;
    public bool IsTopOverlay(OverlayWin ov) => _overlayStack.Count > 0 && ReferenceEquals(_overlayStack[^1], ov);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Unlock WPF DoubleAnimation / Storyboard from hardcoded 60Hz cap to real monitor VSync (e.g. 120/165/240/260Hz)
        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata(Win32.GetMaxDisplayRefreshHz()));
        SmoothScroll.Init();
        Config = Cfg.Load();
        AnimGate.Shared.Enabled = Config.AnimUi;
        L.Sync(Config.Lang);
        ApplyTheme();

        SystemEvents.UserPreferenceChanged += OnSysPrefChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        // Dedicated hidden 0x0 visual-less Win32 host owns Tray, Hotkeys, WakeMsg, and WM_DISPLAYCHANGE:
        // zero D3D swapchain, zero EnsureHandle() corruption on MainWindow!
        CreateMsgHost();
        TrayIcon = new Tray(MsgHwnd);
        RefreshHotkeys();

        // Preload configured SFX & warm winmm audio driver off-thread immediately so hotkey #1 has 0ms audio stall
        Sfx.Preload(Config.SfxShutter, Config.SfxDone);

        _idleTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _idleTrimTimer.Tick += (_, _) => RunIdleTrim();

        bool startHidden = Program.CmdArgs.Contains("--tray") || Config.StartMinimized;
        if (!startHidden)
            ShowMain();
    }

    private void CreateMsgHost()
    {
        var p = new HwndSourceParameters("ScreenSlopMsgHost")
        {
            PositionX = 0,
            PositionY = 0,
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int) Win32.WS_POPUP),
            ExtendedWindowStyle = (int) (Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE)
        };
        _msgHost = new HwndSource(p);
        MsgHwnd = _msgHost.Handle;
        _msgHost.AddHook(MsgWndProc);
    }

    private IntPtr MsgWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (Program.WakeMsg != 0 && msg == Program.WakeMsg)
        {
            Dispatcher.BeginInvoke(ShowMain);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_DISPLAYCHANGE)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (Config.ClampPreviewSizes(out _)) Config.Save();
                MainWin?.OnDisplayMetricsChanged();
            });
        }

        if (msg == Win32.WM_TRAY)
        {
            Dispatcher.BeginInvoke(() => TrayIcon?.HandleTrayMsg(lParam));
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_HOTKEY && (MainWin == null || !MainWin.IsRecordingHotkey))
        {
            handled = true;
            int hkId = wParam.ToInt32();
            int mode = hkId switch
            {
                Hk.ID_REGION => 0,
                Hk.ID_FULL => 1,
                Hk.ID_ACTIVE => 2,
                _ => -1
            };
            if (mode >= 0)
                Dispatcher.BeginInvoke(() => _ = TriggerCaptureAsync(mode, fromPanel: false));
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    public void RefreshHotkeys()
    {
        if (MsgHwnd == IntPtr.Zero) return;
        HkStatus = Hk.ApplyAll(MsgHwnd, Config);
        MainWin?.SyncHotkeyBadges();
    }

    public void NotifyActivity()
    {
        if (Exiting) return;
        var disp = Dispatcher;
        if (disp == null) return;
        if (!disp.CheckAccess())
        {
            disp.BeginInvoke(NotifyActivity);
            return;
        }
        if (_idleTrimTimer != null)
        {
            _idleTrimTimer.Stop();
            _idleTrimTimer.Start();
        }
    }

    private void RunIdleTrim()
    {
        _idleTrimTimer?.Stop();
        if (Exiting) return;

        if (_overlayStack.Count > 0 || ShotToastWin.HasActiveItems || Exporter.HasPendingJobs)
        {
            _idleTrimTimer?.Start();
            return;
        }

        // Release idle full-screen D3D9 swapchains + GDI/VirtualAlloc capture buffers back to Windows
        while (_idleOverlays.Count > 0)
            _idleOverlays.Pop().ForceClose();
        ShotToastWin.TrimIdle();
        Shot.TrimIdle();
        Sfx.TrimIdle(Config.SfxShutter, Config.SfxDone);

        // Flush WPF/WIC/D3D9 finalizable handles off the STA UI thread so dead native buffers actually return to Windows
        _ = Task.Run(() =>
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        });
    }

    private OverlayWin CreateWarmOverlay()
    {
        var ov = new OverlayWin();
        ov.WarmUp();
        ov.ApplyOverlayTheme(IsDarkTheme);
        ov.ApplyLang();
        return ov;
    }

    private OverlayWin RentOverlay()
        => _idleOverlays.Count > 0 ? _idleOverlays.Pop() : CreateWarmOverlay();

    private void OnSysPrefChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && Config.Theme == 0)
            Dispatcher.BeginInvoke(ApplyTheme);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Config.ClampPreviewSizes(out _)) Config.Save();
            MainWin?.OnDisplayMetricsChanged();
        });
    }

    public void NotifyAnimChanged()
    {
        AnimGate.Shared.Enabled = Config.AnimUi;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AnimUiEnabled)));
    }

    public void ApplyCaptureExclusion()
    {
        bool ex = Config.ExcludeSelf;
        if (MainWin != null && MainWin.Hwnd != IntPtr.Zero)
            Win32.SetExcludeFromCapture(MainWin.Hwnd, ex);

        ScrollEditWin.SyncAllCaptureAffinity(ex);

        foreach (IntPtr ph in _openPopupHwnds.ToArray())
        {
            if (Win32.IsWindowVisible(ph))
                Win32.SetExcludeFromCapture(ph, ex);
            else
                _openPopupHwnds.Remove(ph);
        }
    }

    public void ApplyShotAnimExclusion()
        => ShotToastWin.SyncCaptureAffinity(Config.ExcludeShotAnim);

    private readonly ConditionalWeakTable<Popup, object> _wiredPopups = new();
    private static readonly object PopupSentinel = new();

    public void AttachPopupExclusion(Popup pop)
    {
        if (!_wiredPopups.TryGetValue(pop, out _))
        {
            _wiredPopups.Add(pop, PopupSentinel);
            pop.Opened += (_, _) => ApplyPopupAffinity(pop);
            pop.Closed += (_, _) =>
            {
                if (pop.Child != null && PresentationSource.FromVisual(pop.Child) is HwndSource hs && hs.Handle != IntPtr.Zero)
                    _openPopupHwnds.Remove(hs.Handle);
            };
        }
        if (pop.IsOpen)
            ApplyPopupAffinity(pop);
    }

    private void ApplyPopupAffinity(Popup pop)
    {
        if (pop.Child == null) return;
        var ownerWin = Window.GetWindow(pop.PlacementTarget ?? pop);
        if (ownerWin is OverlayWin) return;

        if (PresentationSource.FromVisual(pop.Child) is HwndSource hs && hs.Handle != IntPtr.Zero)
        {
            _openPopupHwnds.Add(hs.Handle);
            Win32.SetExcludeFromCapture(hs.Handle, Config.ExcludeSelf);
        }
    }

    public void ApplyTheme()
    {
        int t = Config.Theme;
        ThemeMode mode = t switch
        {
            1 => ThemeMode.Light,
            2 => ThemeMode.Dark,
            _ => ThemeMode.System
        };

        if (ThemeMode != mode)
            ThemeMode = mode;

        IsDarkTheme = t switch
        {
            1 => false,
            2 => true,
            _ => IsSystemDark()
        };

        Uri wantDict = IsDarkTheme ? FluentDarkUri : FluentLightUri;
        var merged = Resources.MergedDictionaries;
        if (merged.Count == 0)
            merged.Add(new ResourceDictionary { Source = wantDict });
        else if (merged[0].Source != wantDict)
            merged[0] = new ResourceDictionary { Source = wantDict };

        Tray.EnableWin11DarkMenus(t);
        MainWin?.OnThemeChanged();
        foreach (var ov in _overlayStack) ov.ApplyOverlayTheme(IsDarkTheme);
        foreach (var ov in _idleOverlays) ov.ApplyOverlayTheme(IsDarkTheme);
        ScrollEditWin.ApplyAllThemes(IsDarkTheme);
        StickerWin.ApplyAllThemes(IsDarkTheme);
    }

    public void ApplyLang()
    {
        L.Sync(Config.Lang);
        MainWin?.ApplyLang();
        foreach (var ov in _overlayStack) ov.ApplyLang();
        foreach (var ov in _idleOverlays) ov.ApplyLang();
        ScrollEditWin.ApplyAllLang();
        StickerWin.ApplyAllLang();
    }

    private static bool IsSystemDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (k?.GetValue("AppsUseLightTheme") is int v)
                return v == 0;
        }
        catch { }
        return true;
    }

    public void ShowMain()
    {
        if (Exiting) return;
        if (MainWin == null)
        {
            var win = new MainWindow();
            if (TrayIcon != null)
                win.Icon = TrayIcon.IconImage;
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(MainWin, win))
                    MainWin = null;
                NotifyActivity();
            };
            MainWin = win;
            win.Show();
        }
        else
        {
            if (!MainWin.IsVisible) MainWin.Show();
            if (MainWin.WindowState == WindowState.Minimized)
                MainWin.WindowState = WindowState.Normal;
        }

        MainWin.Activate();
        if (MainWin.Hwnd != IntPtr.Zero)
            Win32.SetForegroundWindow(MainWin.Hwnd);
    }

    public void NotifyUser(string text) => TrayIcon?.Notify(text);

    public void RealExit()
    {
        if (Exiting) return;
        Exiting = true;
        _idleTrimTimer?.Stop();
        SystemEvents.UserPreferenceChanged -= OnSysPrefChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        if (MsgHwnd != IntPtr.Zero) Hk.UnbindAll(MsgHwnd);

        foreach (var ov in _overlayStack.ToArray()) ov.ForceClose();
        _overlayStack.Clear();
        while (_idleOverlays.Count > 0) _idleOverlays.Pop().ForceClose();
        ScrollEditWin.CloseAll();
        StickerWin.CloseAll();
        ShotToastWin.ShutdownPool();

        Exporter.WaitPendingJobs(3500);
        Shot.FreePool();
        TrayIcon?.Dispose();
        Sfx.Shutdown();
        MainWin?.Close();
        try { _msgHost?.Dispose(); } catch { }
        _msgHost = null;
        MsgHwnd = IntPtr.Zero;
        Shutdown();
    }

    private void PopOverlay(OverlayWin ov, Shot shot)
    {
        _overlayStack.Remove(ov);
        shot.Release();

        if (!Exiting && _idleOverlays.Count < MaxIdleOverlays)
            _idleOverlays.Push(ov);
        else
            ov.ForceClose();

        if (_overlayStack.Count > 0)
        {
            _overlayStack[^1].RestoreTopFocus();
        }
        else
        {
            NotifyActivity();
            if (_restorePanelOnEmpty)
            {
                _restorePanelOnEmpty = false;
                ShowMain();
            }
        }
    }

    public void ReopenInEditor(BitmapSource croppedBmp, PxRect globalRc)
    {
        if (_spawning) return;
        _spawning = true;
        try
        {
            int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
            int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

            bool fitsDesktop = globalRc.X >= vx && globalRc.Y >= vy &&
                               globalRc.R <= vx + vw && globalRc.B <= vy + vh &&
                               croppedBmp.PixelWidth <= vw && croppedBmp.PixelHeight <= vh;
            if (!fitsDesktop)
            {
                ScrollEditWin.OpenFromBitmap(croppedBmp, globalRc);
                return;
            }

            var excludeSnap = new HashSet<IntPtr>();
            foreach (var activeOv in _overlayStack)
                if (activeOv.Hwnd != IntPtr.Zero) excludeSnap.Add(activeOv.Hwnd);
            foreach (var idleOv in _idleOverlays)
                if (idleOv.Hwnd != IntPtr.Zero) excludeSnap.Add(idleOv.Hwnd);
            ShotToastWin.CollectSnapInfo(excludeSnap, null, 0, 0);
            StickerWin.CollectSnapInfo(excludeSnap, null, 0, 0);

            var nextOv = RentOverlay();
            if (nextOv.Hwnd != IntPtr.Zero)
                excludeSnap.Add(nextOv.Hwnd);

            var shot = Shot.Capture(excludeSnap);
            var localRc = new PxRect(globalRc.X - shot.Vx, globalRc.Y - shot.Vy, globalRc.W, globalRc.H).Clamp(shot.W, shot.H);
            shot.BlitCropped(croppedBmp, localRc);

            _overlayStack.Add(nextOv);
            nextOv.Engage(shot, () => PopOverlay(nextOv, shot), localRc);
        }
        finally
        {
            _spawning = false;
        }
    }

    // mode: 0 = stackable interactive region/window, 1 = direct fullscreen, 2 = direct active window
    public async Task TriggerCaptureAsync(int mode, bool fromPanel)
    {
        if (!fromPanel && mode is 1 or 2)
        {
            TriggerFastDirectHotkey(mode);
            return;
        }

        if (_spawning) return;
        _spawning = true;
        bool hidPanelNow = false;

        try
        {
            if (fromPanel && mode == 0 && MainWin is { IsVisible: true })
            {
                hidPanelNow = true;
                MainWin.Hide();
                await Task.Delay(130);
            }

            if (fromPanel && Config.DelaySec > 0)
                await Task.Delay(Config.DelaySec * 1000);

            IntPtr ownHwnd = MainWin?.Hwnd ?? IntPtr.Zero;
            IntPtr ignoreSelf = Config.ExcludeSelf ? ownHwnd : IntPtr.Zero;
            var prevTop = TopOverlay;

            if (mode == 0)
            {
                if (hidPanelNow) _restorePanelOnEmpty = true;

                var excludeSnap = new HashSet<IntPtr>();
                if ((hidPanelNow || Config.ExcludeSelf) && ownHwnd != IntPtr.Zero)
                    excludeSnap.Add(ownHwnd);
                foreach (var activeOv in _overlayStack)
                    if (activeOv.Hwnd != IntPtr.Zero) excludeSnap.Add(activeOv.Hwnd);
                foreach (var idleOv in _idleOverlays)
                    if (idleOv.Hwnd != IntPtr.Zero) excludeSnap.Add(idleOv.Hwnd);

                int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
                int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
                var priorityRects = new List<PxRect>();
                StickerWin.CollectSnapInfo(excludeSnap, priorityRects, vx, vy);
                ShotToastWin.CollectSnapInfo(excludeSnap, priorityRects, vx, vy);
                for (int i = _overlayStack.Count - 1; i >= 0; i--)
                    _overlayStack[i].CollectSnapTargets(priorityRects);

                var nextOv = RentOverlay();
                if (nextOv.Hwnd != IntPtr.Zero)
                    excludeSnap.Add(nextOv.Hwnd);

                var shot = Shot.Capture(excludeSnap, priorityRects, includeCursor: Config.CaptureCursor);
                Sfx.Play(Config.SfxShutter);

                _overlayStack.Add(nextOv);
                nextOv.Engage(shot, () => PopOverlay(nextOv, shot));
            }
            else
            {
                PxRect? ovBox = prevTop?.CurrentBox is { Empty: false } ob ? ob : null;
                var grab = Shot.GrabDirect(mode, Config.FullAllMonitors, ignoreSelf, ovBox, includeCursor: Config.CaptureCursor);
                Sfx.Play(Config.SfxShutter);
                _ = Exporter.DispatchFastGrabOutput(grab, Config);

                if (TopOverlay != null)
                    TopOverlay.RestoreTopFocus();
                else if (hidPanelNow)
                    ShowMain();
            }
        }
        finally
        {
            _spawning = false;
        }
    }

    private void TriggerFastDirectHotkey(int mode)
    {
        IntPtr ownHwnd = MainWin?.Hwnd ?? IntPtr.Zero;
        IntPtr ignoreSelf = Config.ExcludeSelf ? ownHwnd : IntPtr.Zero;
        PxRect? ovBox = TopOverlay?.CurrentBox is { Empty: false } ob ? ob : null;
        var grab = Shot.GrabDirect(mode, Config.FullAllMonitors, ignoreSelf, ovBox, includeCursor: Config.CaptureCursor);
        Sfx.Play(Config.SfxShutter);
        _ = Exporter.DispatchFastGrabOutput(grab, Config);

        if (TopOverlay != null)
            TopOverlay.RestoreTopFocus();
    }
}
