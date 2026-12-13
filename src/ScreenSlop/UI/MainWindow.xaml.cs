using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace ScreenSlop;

public partial class MainWindow : Window
{
    public IntPtr Hwnd { get; private set; }
    private IntPtr _savedImc;
    private int _recSlot; // 0=none, 1=region, 2=full, 3=active
    private bool _loading;

    private const double NavExpandedW = 188.0;
    private const double NavCollapsedW = 60.0;
    private static readonly int[] QualitySnaps = [1, 10, 20, 30, 40, 50, 60, 70, 75, 80, 85, 90, 95, 100];

    private readonly ScrollViewer[] _views;
    private readonly RadioButton[] _navs;
    private readonly TextBlock[] _navTexts;
    private readonly VarFlyout _varFlyout;
    private readonly Dictionary<FrameworkElement, int> _foldToks = new();
    private readonly Dictionary<FrameworkElement, bool> _foldOpen = new();
    private int[] _shotSizeSnaps = [120, 180, 240, 300, 360, 420, 480];
    private int _shotMinPx = Cfg.MinPreviewPx;
    private int _shotMaxPx = 540;
    private bool _navCollapsed;
    private bool _syncingShotOpts;
    private bool _syncingQuality;
    private int _curIdx;
    private int _animTok;

    public MainWindow()
    {
        InitializeComponent();
        _views = [ViewCapture, ViewAnnot, ViewHotkeys, ViewOutput, ViewGeneral];
        _navs = [NavCapture, NavAnnot, NavHotkeys, NavOutput, NavGeneral];
        _navTexts = [TxtNavCapture, TxtNavAnnot, TxtNavHotkeys, TxtNavOutput, TxtNavGeneral];
        _varFlyout = new VarFlyout(this);

        Loaded += (_, _) => MoveNavPill(_navs[_curIdx], animate: false);
        Deactivated += (_, _) => CancelRec();
        WireEvents();
        InitSearch();
        ApplyLang();
        LoadUi();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (Hwnd != IntPtr.Zero) return;
        Hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(Hwnd)?.AddHook(WndProc);
        Win32.SetExcludeFromCapture(Hwnd, App.Inst.Config.ExcludeSelf);
        RefreshHotkeys();
    }

    public void EnsureHwnd()
    {
        if (Hwnd == IntPtr.Zero)
            new WindowInteropHelper(this).EnsureHandle();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.Inst.Exiting)
        {
            e.Cancel = true;
            CancelRec();
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressNavCheck || _views == null || sender is not RadioButton rb) return;
        int idx = Array.IndexOf(_navs, rb);
        if (idx < 0) return;

        bool wasSearching = _inSearchView || _searchOpen;
        if (wasSearching)
            CloseSearchBeforeNav();
        else if (idx == _curIdx)
            return;

        CancelRec();
        _varFlyout.Hide(animate: false);
        SwitchPage(idx, IsLoaded && App.Inst.Config.AnimUi, forceFromSearch: wasSearching);
    }

    private void MoveNavPill(RadioButton target, bool animate)
    {
        animate = animate && App.Inst.Config.AnimUi;
        if (!target.IsLoaded || NavHost.ActualHeight <= 0)
            UpdateLayout();

        double h = target.ActualHeight > 0 ? target.ActualHeight : 36;
        double targetY = target.TranslatePoint(new Point(0, (h - NavPill.Height) * 0.5), NavHost).Y;

        if (!animate)
        {
            NavPillTrans.BeginAnimation(TranslateTransform.YProperty, null);
            NavPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            NavPillTrans.Y = targetY;
            NavPillScale.ScaleY = 1.0;
            return;
        }

        var ease = Md3EmphasizedEase.Shared;
        var slide = new DoubleAnimation(targetY, TimeSpan.FromMilliseconds(420)) { EasingFunction = ease };
        NavPillTrans.BeginAnimation(TranslateTransform.YProperty, slide);

        var stretch = new DoubleAnimationUsingKeyFrames();
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), ease));
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), ease));
        NavPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, stretch);
    }

    private void SwitchPage(int nextIdx, bool animate, bool forceFromSearch = false)
    {
        int prevIdx = _curIdx;
        _curIdx = nextIdx;
        int tok = ++_animTok;

        ResetView(ViewSearch, visible: false);
        NavPill.BeginAnimation(OpacityProperty, null);
        NavPill.Opacity = 1.0;
        MoveNavPill(_navs[nextIdx], animate);

        for (int i = 0; i < _views.Length; i++)
        {
            if (i != prevIdx && i != nextIdx)
                ResetView(_views[i], visible: false);
        }

        var oldV = _views[prevIdx];
        var newV = _views[nextIdx];

        if (!animate)
        {
            if (prevIdx != nextIdx) ResetView(oldV, visible: false);
            ResetView(newV, visible: true);
            return;
        }

        double dir = forceFromSearch ? -1.0 : (nextIdx >= prevIdx ? 1.0 : -1.0);
        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(420);

        if (prevIdx != nextIdx)
            ResetView(oldV, visible: false);

        Panel.SetZIndex(newV, 1);
        newV.IsHitTestVisible = true;
        newV.Visibility = Visibility.Visible;
        newV.BeginAnimation(OpacityProperty, null);
        newV.Opacity = 0.28;
        newV.RenderTransformOrigin = new Point(0.5, 0.5);

        var newSc = new ScaleTransform(0.975, 0.975);
        var newTr = new TranslateTransform(0.0, 27.0 * dir);
        var newTg = new TransformGroup();
        newTg.Children.Add(newSc);
        newTg.Children.Add(newTr);
        newV.RenderTransform = newTg;

        newSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.975, 1.0, dur) { EasingFunction = ease });
        newSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.975, 1.0, dur) { EasingFunction = ease });
        var floatIn = new DoubleAnimation(27.0 * dir, 0.0, dur) { EasingFunction = ease };
        floatIn.Completed += (_, _) =>
        {
            if (_animTok == tok && _curIdx == nextIdx)
                ResetView(newV, visible: true);
        };
        newTr.BeginAnimation(TranslateTransform.YProperty, floatIn);
        newV.BeginAnimation(OpacityProperty, new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
    }

    private static void ResetView(ScrollViewer v, bool visible)
    {
        v.BeginAnimation(OpacityProperty, null);
        v.Opacity = 1.0;
        v.RenderTransform = Transform.Identity;
        v.IsHitTestVisible = visible;
        v.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Panel.SetZIndex(v, visible ? 1 : 0);
    }

    private void ToggleNav()
    {
        _navCollapsed = !_navCollapsed;
        SaveUi(c => c.NavCollapsed = _navCollapsed);
        SetNavCollapsed(_navCollapsed, animate: IsLoaded && App.Inst.Config.AnimUi);
    }

    private void SetNavCollapsed(bool collapsed, bool animate)
    {
        double targetW = collapsed ? NavCollapsedW : NavExpandedW;
        double targetOp = collapsed ? 0.0 : 1.0;
        SyncNavTooltips();
        SyncSearchBarWidthOnCollapse(collapsed, animate);

        if (!animate)
        {
            NavRail.BeginAnimation(WidthProperty, null);
            NavRail.Width = targetW;
            foreach (var tb in _navTexts)
            {
                tb.BeginAnimation(OpacityProperty, null);
                tb.Opacity = targetOp;
            }
            return;
        }

        var ease = Md3EmphasizedEase.Shared;
        NavRail.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(340)) { EasingFunction = ease });

        var txtAnim = collapsed
            ? new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease }
            : new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { BeginTime = TimeSpan.FromMilliseconds(45), EasingFunction = ease };

        foreach (var tb in _navTexts)
            tb.BeginAnimation(OpacityProperty, txtAnim);
    }

    private void SyncNavTooltips()
    {
        BtnToggleNav.ToolTip = _navCollapsed
            ? L.S("展开导航栏", "Expand navigation")
            : L.S("收起导航栏", "Collapse navigation");

        for (int i = 0; i < _navs.Length; i++)
            _navs[i].ToolTip = _navCollapsed ? _navTexts[i].Text : null;
    }

    public void ApplyLang()
    {
        bool prevLoading = _loading;
        _loading = true;

        TxtNavCapture.Text = L.S("截屏", "Capture");
        TxtNavAnnot.Text = L.S("标注与工具", "Annotations");
        TxtNavHotkeys.Text = L.S("快捷键", "Hotkeys");
        TxtNavOutput.Text = L.S("输出与保存", "Output & Save");
        TxtNavGeneral.Text = L.S("外观与常规", "General");

        HdrCapture.Text = L.S("截屏", "Capture");
        TxtBtnRegion.Text = L.S("区域截屏", "Region");
        TxtBtnFull.Text = L.S("截取全屏", "Fullscreen");
        TxtBtnActive.Text = L.S("当前窗口", "Active Window");
        LblDelay.Text = L.S("面板触发截屏延迟", "Panel Capture Delay");
        ItmDelay0.Content = L.S("无延迟", "No delay");
        ItmDelay3.Content = L.S("3 秒", "3 seconds");
        ItmDelay5.Content = L.S("5 秒", "5 seconds");
        LblFullScope.Text = L.S("全屏截屏覆盖范围", "Fullscreen Scope");
        ItmScopeCur.Content = L.S("鼠标所在显示器", "Cursor monitor");
        ItmScopeAll.Content = L.S("全部显示器画面", "All monitors");
        LblExcludeSelf.Text = L.S("使软件界面在截屏中不可见", "Exclude App UI from Captures");
        LblCapCursor.Text = L.S("捕获鼠标指针", "Capture Mouse Cursor");

        ApplyAnnotLang();
        ApplySearchLang();

        HdrHotkeys.Text = L.S("快捷键", "Hotkeys");
        BtnResetHk.Content = L.S("恢复默认", "Reset Defaults");
        LblHkRegion.Text = L.S("区域 / 窗口截屏", "Region / Window Capture");
        LblHkFull.Text = L.S("直接截取全屏", "Fullscreen Capture");
        LblHkActive.Text = L.S("截取当前活动窗口", "Active Window Capture");

        string errTxt = L.S("已被占用", "In use");
        string errTip = L.S("该快捷键已被系统或其他软件占用", "Hotkey is already registered by Windows or another app");
        TxtErrRegion.Text = TxtErrFull.Text = TxtErrActive.Text = errTxt;
        BadgeErrRegion.ToolTip = BadgeErrFull.ToolTip = BadgeErrActive.ToolTip = errTip;
        BtnClrRegion.ToolTip = BtnClrFull.ToolTip = BtnClrActive.ToolTip = L.S("清除", "Clear");

        HdrOutput.Text = L.S("输出与保存", "Output & Save");
        LblEdit.Text = L.S("框选后进入原地标注", "Annotate After Selection");
        SubEdit.Text = L.S("关闭后框选松手立即执行下方自动输出动作", "When off, releasing selection outputs immediately");
        LblAutoCopy.Text = L.S("完成或直接输出时复制到剪贴板", "Copy to Clipboard on Finish");
        LblAutoSave.Text = L.S("完成或直接输出时自动保存到默认目录", "Auto-Save to Default Folder on Finish");
        LblImgFormat.Text = L.S("输出图片格式", "Image Format");
        LblImgQuality.Text = L.S("图片压缩质量", "Image Quality");
        SubImgQuality.Text = L.S("设为 100 时自动启用真无损模式", "Set to 100 for true lossless mode");
        LblSaveSection.Text = L.S("保存目录与命名规则", "Save Folder & Naming");
        LblSaveDir.Text = L.S("保存目录", "Save Folder");
        BtnPickDir.Content = L.S("浏览...", "Browse...");
        LblSubDirPat.Text = L.S("子文件夹模式", "Subfolder Pattern");
        LblFileNamePat.Text = L.S("文件名模式", "File Name Pattern");
        string varTip = L.S("插入命名参数", "Insert naming variable");
        BtnVarSubDir.ToolTip = varTip;
        BtnVarFileName.ToolTip = varTip;
        BtnOpenDir.Content = L.S("打开...", "Open...");
        BtnOpenDir.ToolTip = L.S("在资源管理器中打开输出目录", "Open output folder in File Explorer");

        LblSfxShutter.Text = L.S("截屏触发音效（快门）", "Capture Shutter Sound");
        LblSfxDone.Text = L.S("截屏完成输出音效", "Output Complete Sound");
        BtnPlayShutter.ToolTip = BtnPlayDone.ToolTip = L.S("试听", "Preview");
        BtnPickShutter.ToolTip = BtnPickDone.ToolTip = L.S("选择外部音频文件...", "Browse audio file...");

        LblNotify.Text = L.S("快速保存或直接截屏完成后发送通知", "Show Notification on Save or Direct Capture");

        HdrGeneral.Text = L.S("外观与常规", "General");
        LblLang.Text = L.S("界面语言", "Language");
        ItmLangSys.Content = L.S("跟随系统", "Follow System");
        LblTheme.Text = L.S("应用主题", "App Theme");
        ItmThemeSys.Content = L.S("跟随系统", "Follow System");
        ItmThemeLight.Content = L.S("浅色", "Light");
        ItmThemeDark.Content = L.S("深色", "Dark");
        LblAnimUi.Text = L.S("主面板界面动画", "Panel UI Animations");
        SubAnimUi.Text = L.S("包含分页切换、侧栏滑块、导航折叠与开关过渡动画", "Page transitions, sidebar indicator, collapse, and control animations");
        LblAnimOverlay.Text = L.S("截屏界面动画", "Capture Overlay Animations");
        SubAnimOverlay.Text = L.S("包含跨窗口自动吸附过渡与浮动工具栏淡入动画", "Window auto-snap glide and floating toolbar fade-in");
        LblShotAnim.Text = L.S("截屏完成动画模式", "Post-Capture Animation");
        LblShotPos.Text = L.S("弹出目标位置", "Target Position");
        ItmPosBL.Content = L.S("左下", "Bottom-Left");
        ItmPosBR.Content = L.S("右下", "Bottom-Right");
        ItmPosTL.Content = L.S("左上", "Top-Left");
        ItmPosTR.Content = L.S("右上", "Top-Right");
        ItmPosBC.Content = L.S("底部居中", "Bottom-Center");
        ItmPosTC.Content = L.S("顶部居中", "Top-Center");
        LblShotSize.Text = L.S("预览卡片尺寸", "Preview Size");
        LblPreviewClick.Text = L.S("点击预览卡片动作", "Preview Click Action");
        ItmClickViewer.Content = L.S("使用默认图片查看器", "Default Image Viewer");
        ItmClickBuiltIn.Content = L.S("使用内置编辑器", "Built-in Editor");
        ItmClickFolder.Content = L.S("在文件夹中显示", "Show in Folder");
        ItmClickExternal.Content = L.S("使用外置图片编辑器", "External Image Editor");
        LblExtEditor.Text = L.S("外置编辑器程序", "External Editor");
        BtnPickExtEditor.Content = L.S("浏览...", "Browse...");
        LblStartMin.Text = L.S("启动时最小化到系统托盘", "Start Minimized to System Tray");
        LblAutoStart.Text = L.S("开机自动启动", "Launch at Windows Startup");

        PopulateSfxCombo(CmbSfxShutter, App.Inst.Config.SfxShutter);
        PopulateSfxCombo(CmbSfxDone, App.Inst.Config.SfxDone);
        UpdateHkLabels();
        SyncNavTooltips();
        RefreshPathPreview();

        _loading = prevLoading;
    }

    private static void PopulateSfxCombo(ComboBox cmb, string currentSpec)
    {
        cmb.Items.Clear();
        var noneItem = new ComboBoxItem { Content = "None", Tag = "" };
        cmb.Items.Add(noneItem);

        int selIdx = 0;
        foreach (string preset in Sfx.Presets)
        {
            string label = Path.GetFileNameWithoutExtension(preset);
            cmb.Items.Add(new ComboBoxItem { Content = label, Tag = preset });
            if (preset.Equals(currentSpec, StringComparison.OrdinalIgnoreCase))
                selIdx = cmb.Items.Count - 1;
        }

        if (!string.IsNullOrWhiteSpace(currentSpec) && selIdx == 0)
        {
            string extName = Path.GetFileName(currentSpec);
            if (string.IsNullOrEmpty(extName)) extName = currentSpec;
            cmb.Items.Add(new ComboBoxItem
            {
                Content = extName,
                Tag = currentSpec,
                ToolTip = currentSpec
            });
            selIdx = cmb.Items.Count - 1;
        }

        cmb.SelectedIndex = selIdx;
    }

    private void LoadUi()
    {
        _loading = true;
        var c = App.Inst.Config;

        CmbDelay.SelectedIndex = c.DelaySec switch { 3 => 1, 5 => 2, _ => 0 };
        CmbFullScope.SelectedIndex = c.FullAllMonitors ? 1 : 0;
        SwExcludeSelf.IsChecked = c.ExcludeSelf;
        SwCapCursor.IsChecked = c.CaptureCursor;
        LoadAnnotDefaults(c);
        SwEdit.IsChecked = c.EditAfterSelect;
        SwAutoCopy.IsChecked = c.AutoCopy;
        SwAutoSave.IsChecked = c.AutoSave;
        CmbImgFormat.SelectedIndex = Math.Clamp(c.ImgFormat, 0, 4);
        SyncImgFormatSubUi();
        TxtSaveDir.Text = c.SaveDir;
        TxtSubDirPat.Text = c.SubDirPattern;
        TxtFileNamePat.Text = c.FileNamePattern;
        SwNotify.IsChecked = c.NotifyOnSave;
        CmbLang.SelectedIndex = Math.Clamp(c.Lang, 0, 2);
        CmbTheme.SelectedIndex = Math.Clamp(c.Theme, 0, 2);
        SwAnimUi.IsChecked = c.AnimUi;
        SwAnimOverlay.IsChecked = c.AnimOverlay;
        CmbShotAnim.SelectedIndex = Math.Clamp(c.ShotAnim, 0, 2);
        CmbPreviewClick.SelectedIndex = Math.Clamp(c.PreviewClickAction, 0, 3);
        TxtExtEditor.Text = c.ExternalEditorPath;
        SyncShotAnimSubUi();
        RefreshPathPreview();
        SwStartMin.IsChecked = c.StartMinimized;
        SwAutoStart.IsChecked = c.AutoStart;

        _navCollapsed = c.NavCollapsed;
        SetNavCollapsed(_navCollapsed, animate: false);

        PopulateSfxCombo(CmbSfxShutter, c.SfxShutter);
        PopulateSfxCombo(CmbSfxDone, c.SfxDone);
        UpdateHkLabels();
        _loading = false;
    }

    private void WireEvents()
    {
        BtnToggleNav.Click += (_, _) => ToggleNav();
        WireAnnotDefaults();

        BtnRegion.Click += (_, _) => _ = App.Inst.TriggerCaptureAsync(0, fromPanel: true);
        BtnFull.Click += (_, _) => _ = App.Inst.TriggerCaptureAsync(1, fromPanel: true);
        BtnActive.Click += (_, _) => _ = App.Inst.TriggerCaptureAsync(2, fromPanel: true);

        BtnHkRegion.Click += (_, _) => BeginRec(1);
        BtnHkFull.Click += (_, _) => BeginRec(2);
        BtnHkActive.Click += (_, _) => BeginRec(3);

        BtnClrRegion.Click += (_, _) => ClearHk(1);
        BtnClrFull.Click += (_, _) => ClearHk(2);
        BtnClrActive.Click += (_, _) => ClearHk(3);

        BtnResetHk.Click += (_, _) =>
        {
            CancelRec();
            var c = App.Inst.Config;
            c.HkRegion = new Bind { Mods = Win32.MOD_CONTROL | Win32.MOD_SHIFT, Vk = 'A' };
            c.HkFull = new Bind { Mods = 0, Vk = 0x2C };
            c.HkActive = new Bind { Mods = Win32.MOD_ALT, Vk = 0x2C };
            c.Save();
            RefreshHotkeys();
        };

        CmbDelay.SelectionChanged += (_, _) => SaveUi(c => c.DelaySec = CmbDelay.SelectedIndex switch { 1 => 3, 2 => 5, _ => 0 });
        CmbFullScope.SelectionChanged += (_, _) => SaveUi(c => c.FullAllMonitors = CmbFullScope.SelectedIndex == 1);
        SwExcludeSelf.Click += (_, _) => SaveUi(c =>
        {
            c.ExcludeSelf = SwExcludeSelf.IsChecked == true;
            App.Inst.ApplyCaptureExclusion();
        });
        SwCapCursor.Click += (_, _) => SaveUi(c => c.CaptureCursor = SwCapCursor.IsChecked == true);
        SwEdit.Click += (_, _) => SaveUi(c => c.EditAfterSelect = SwEdit.IsChecked == true);
        SwAutoCopy.Click += (_, _) => SaveUi(c => c.AutoCopy = SwAutoCopy.IsChecked == true);
        SwAutoSave.Click += (_, _) => SaveUi(c => c.AutoSave = SwAutoSave.IsChecked == true);

        CmbImgFormat.SelectionChanged += (_, _) =>
        {
            SaveUi(c => c.ImgFormat = Math.Clamp(CmbImgFormat.SelectedIndex, 0, 4));
            SyncImgFormatSubUi();
            RefreshPathPreview();
        };

        SldImgQuality.ValueChanged += (_, e) =>
        {
            if (_loading || _syncingQuality) return;
            double v = e.NewValue;
            foreach (int snap in QualitySnaps)
            {
                if (Math.Abs(v - snap) <= 1.8) { v = snap; break; }
            }
            int iv = Math.Clamp((int) Math.Round(v), 1, 100);
            _syncingQuality = true;
            if (Math.Abs(SldImgQuality.Value - iv) > 0.01) SldImgQuality.Value = iv;
            TxtImgQuality.Text = iv.ToString(CultureInfo.InvariantCulture);
            _syncingQuality = false;
            SaveUi(c => c.ImgQuality = iv);
        };

        TxtImgQuality.LostFocus += (_, _) => CommitQualityText();
        TxtImgQuality.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitQualityText();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        };
        SwNotify.Click += (_, _) => SaveUi(c => c.NotifyOnSave = SwNotify.IsChecked == true);
        SwStartMin.Click += (_, _) => SaveUi(c => c.StartMinimized = SwStartMin.IsChecked == true);
        SwAutoStart.Click += (_, _) => SaveUi(c => { c.AutoStart = SwAutoStart.IsChecked == true; c.SyncAutoStart(); });
        CmbTheme.SelectionChanged += (_, _) => SaveUi(c => { c.Theme = CmbTheme.SelectedIndex; App.Inst.ApplyTheme(); });
        CmbLang.SelectionChanged += (_, _) => SaveUi(c => { c.Lang = CmbLang.SelectedIndex; App.Inst.ApplyLang(); });
        SwAnimUi.Click += (_, _) => SaveUi(c => { c.AnimUi = SwAnimUi.IsChecked == true; App.Inst.NotifyAnimChanged(); });
        SwAnimOverlay.Click += (_, _) => SaveUi(c => c.AnimOverlay = SwAnimOverlay.IsChecked == true);
        CmbShotAnim.SelectionChanged += (_, _) =>
        {
            SaveUi(c => c.ShotAnim = Math.Clamp(CmbShotAnim.SelectedIndex, 0, 2));
            SyncShotAnimSubUi();
        };

        CmbShotPos.SelectionChanged += (_, _) =>
        {
            if (_loading || _syncingShotOpts) return;
            int pos = Math.Clamp(CmbShotPos.SelectedIndex, 0, 5);
            SaveUi(c =>
            {
                if (c.ShotAnim == 1) c.IosPos = pos;
                else if (c.ShotAnim == 2) c.PhotoPos = pos;
            });
        };

        SldShotSize.ValueChanged += (_, e) =>
        {
            if (_loading || _syncingShotOpts) return;
            double v = e.NewValue;
            double tol = Math.Max(6.0, (_shotMaxPx - _shotMinPx) * 0.014);
            foreach (int snap in _shotSizeSnaps)
            {
                if (Math.Abs(v - snap) <= tol) { v = snap; break; }
            }
            int iv = Math.Clamp((int) Math.Round(v), _shotMinPx, _shotMaxPx);
            _syncingShotOpts = true;
            if (Math.Abs(SldShotSize.Value - iv) > 0.01) SldShotSize.Value = iv;
            TxtShotSize.Text = iv.ToString(CultureInfo.InvariantCulture);
            _syncingShotOpts = false;
            ApplyShotSizeValue(iv);
        };

        TxtShotSize.LostFocus += (_, _) => CommitShotSizeText();
        TxtShotSize.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitShotSizeText();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        };

        CmbPreviewClick.SelectionChanged += (_, _) =>
        {
            if (_loading || _syncingShotOpts) return;
            int act = Math.Clamp(CmbPreviewClick.SelectedIndex, 0, 3);
            SaveUi(c => c.PreviewClickAction = act);
            SetSectionOpen(PnlExtEditor, act == 3, animate: true);
            ShotToastWin.RefreshActiveTooltips();
        };

        TxtExtEditor.TextChanged += (_, _) =>
        {
            if (_loading || _syncingShotOpts) return;
            SaveUi(c => c.ExternalEditorPath = TxtExtEditor.Text.Trim().Trim('"'));
        };

        BtnPickExtEditor.Click += (_, _) => PickExternalEditor();

        CmbSfxShutter.SelectionChanged += (_, _) =>
        {
            if (_loading || CmbSfxShutter.SelectedItem is not ComboBoxItem it) return;
            string spec = it.Tag as string ?? "";
            SaveUi(c => c.SfxShutter = spec);
            Sfx.Play(spec);
        };

        CmbSfxDone.SelectionChanged += (_, _) =>
        {
            if (_loading || CmbSfxDone.SelectedItem is not ComboBoxItem it) return;
            string spec = it.Tag as string ?? "";
            SaveUi(c => c.SfxDone = spec);
            Sfx.Play(spec);
        };

        BtnPlayShutter.Click += (_, _) => Sfx.Play(App.Inst.Config.SfxShutter);
        BtnPlayDone.Click += (_, _) => Sfx.Play(App.Inst.Config.SfxDone);

        BtnPickShutter.Click += (_, _) => PickExternalAudio(isDoneSlot: false);
        BtnPickDone.Click += (_, _) => PickExternalAudio(isDoneSlot: true);

        TxtSaveDir.TextChanged += (_, _) =>
        {
            if (_loading) return;
            SaveUi(c => c.SaveDir = TxtSaveDir.Text.Trim());
            RefreshPathPreview();
        };

        TxtSubDirPat.TextChanged += (_, _) =>
        {
            if (_loading) return;
            SaveUi(c => c.SubDirPattern = TxtSubDirPat.Text);
            RefreshPathPreview();
        };

        TxtFileNamePat.TextChanged += (_, _) =>
        {
            if (_loading) return;
            SaveUi(c => c.FileNamePattern = TxtFileNamePat.Text);
            RefreshPathPreview();
        };

        BtnVarSubDir.Click += (_, _) => _varFlyout.Toggle(BtnVarSubDir, TxtSubDirPat, NameFmt.SubDirCategories);
        BtnVarFileName.Click += (_, _) => _varFlyout.Toggle(BtnVarFileName, TxtFileNamePat, NameFmt.FileCategories);
        _varFlyout.AttachInputBox(TxtSubDirPat, BtnVarSubDir, NameFmt.SubDirCategories);
        _varFlyout.AttachInputBox(TxtFileNamePat, BtnVarFileName, NameFmt.FileCategories);

        BtnPickDir.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = L.S("选择默认保存目录", "Select Default Save Folder"),
                InitialDirectory = Directory.Exists(App.Inst.Config.SaveDir) ? App.Inst.Config.SaveDir : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
            };
            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
                TxtSaveDir.Text = dlg.FolderName;
        };

        BtnOpenDir.Click += (_, _) =>
        {
            try
            {
                var c = App.Inst.Config;
                string subDir = NameFmt.ResolveDirectory(c, DateTime.Now, isPreview: true, out _);
                string target = Directory.Exists(subDir) ? subDir : c.SaveDir;
                if (string.IsNullOrWhiteSpace(target))
                    target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenSlop");
                Directory.CreateDirectory(target);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            }
            catch { }
        };
    }

    private void RefreshPathPreview()
    {
        if (TxtPathPreview == null) return;
        var c = App.Inst.Config;
        string full = NameFmt.ResolvePreviewFullPath(c, c.DefaultExt);
        TxtPathPreview.Text = full;
        TxtPathPreview.ToolTip = full;
    }

    private void SetSectionOpen(FrameworkElement panel, bool open, bool animate)
    {
        bool hadState = _foldOpen.TryGetValue(panel, out bool prevOpen);
        _foldOpen[panel] = open;

        animate = animate && !_loading && IsLoaded && IsVisible && App.Inst.Config.AnimUi;
        if (!animate || (!hadState && open == (panel.Visibility == Visibility.Visible)))
        {
            _foldToks[panel] = (_foldToks.GetValueOrDefault(panel) + 1);
            panel.BeginAnimation(HeightProperty, null);
            panel.BeginAnimation(OpacityProperty, null);
            panel.Height = double.NaN;
            panel.Opacity = open ? 1.0 : 0.0;
            panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (hadState && prevOpen == open)
            return;

        int tok = _foldToks.GetValueOrDefault(panel) + 1;
        _foldToks[panel] = tok;

        var ease = Md3DecelEase.Shared;
        double curH = panel.Visibility == Visibility.Visible ? Math.Max(0.0, panel.ActualHeight) : 0.0;
        double curOp = panel.Visibility == Visibility.Visible ? panel.Opacity : 0.0;

        if (open)
        {
            panel.BeginAnimation(HeightProperty, null);
            panel.Height = double.NaN;
            panel.Visibility = Visibility.Visible;

            double availW = (panel.Parent as FrameworkElement)?.ActualWidth ?? 0.0;
            if (availW <= 1.0)
                availW = Math.Max(200.0, ActualWidth - (_navCollapsed ? NavCollapsedW : NavExpandedW) - 92.0);
            availW = Math.Max(40.0, availW - panel.Margin.Left - panel.Margin.Right);

            panel.Measure(new Size(availW, double.PositiveInfinity));
            double targetH = Math.Max(1.0, panel.DesiredSize.Height);

            panel.Height = curH;
            panel.Opacity = curOp;

            var hAnim = new DoubleAnimation(curH, targetH, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
            hAnim.Completed += (_, _) =>
            {
                if (_foldToks.GetValueOrDefault(panel) != tok || !_foldOpen.GetValueOrDefault(panel)) return;
                panel.BeginAnimation(HeightProperty, null);
                panel.Height = double.NaN;
            };
            panel.BeginAnimation(HeightProperty, hAnim);
            panel.BeginAnimation(OpacityProperty, new DoubleAnimation(curOp, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        }
        else
        {
            if (panel.Visibility != Visibility.Visible || curH <= 0.5)
            {
                panel.BeginAnimation(HeightProperty, null);
                panel.BeginAnimation(OpacityProperty, null);
                panel.Visibility = Visibility.Collapsed;
                panel.Height = double.NaN;
                panel.Opacity = 0.0;
                return;
            }

            var hAnim = new DoubleAnimation(curH, 0.0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease };
            hAnim.Completed += (_, _) =>
            {
                if (_foldToks.GetValueOrDefault(panel) != tok || _foldOpen.GetValueOrDefault(panel)) return;
                panel.BeginAnimation(HeightProperty, null);
                panel.BeginAnimation(OpacityProperty, null);
                panel.Visibility = Visibility.Collapsed;
                panel.Height = double.NaN;
                panel.Opacity = 0.0;
            };
            panel.BeginAnimation(HeightProperty, hAnim);
            panel.BeginAnimation(OpacityProperty, new DoubleAnimation(curOp, 0.0, TimeSpan.FromMilliseconds(175)) { EasingFunction = ease });
        }
    }

    private void SyncImgFormatSubUi()
    {
        if (PnlImgQuality == null) return;
        var c = App.Inst.Config;
        int fmt = Math.Clamp(CmbImgFormat.SelectedIndex, 0, 4);
        bool showQuality = fmt is 1 or 2 or 3;
        bool showLosslessHint = fmt is 2 or 3;

        int q = Math.Clamp(c.ImgQuality, 1, 100);
        _syncingQuality = true;
        SldImgQuality.Value = q;
        TxtImgQuality.Text = q.ToString(CultureInfo.InvariantCulture);
        _syncingQuality = false;

        bool outerAlreadyOpen = _foldOpen.GetValueOrDefault(PnlImgQuality, PnlImgQuality.Visibility == Visibility.Visible);
        if (!outerAlreadyOpen && showQuality)
        {
            // Pre-snap inner subtitle before measuring outer panel so PNG -> WebP unfolds to exact full height in one glide
            SetSectionOpen(WrapSubImgQuality, showLosslessHint, animate: false);
            SetSectionOpen(PnlImgQuality, true, animate: true);
        }
        else if (!showQuality)
        {
            SetSectionOpen(PnlImgQuality, false, animate: true);
        }
        else
        {
            SetSectionOpen(PnlImgQuality, true, animate: true);
            SetSectionOpen(WrapSubImgQuality, showLosslessHint, animate: true);
        }
    }

    private void CommitQualityText()
    {
        if (_loading || _syncingQuality) return;
        var c = App.Inst.Config;
        if (!int.TryParse(TxtImgQuality.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int q))
            q = c.ImgQuality;
        q = Math.Clamp(q, 1, 100);

        _syncingQuality = true;
        TxtImgQuality.Text = q.ToString(CultureInfo.InvariantCulture);
        SldImgQuality.Value = q;
        _syncingQuality = false;
        SaveUi(cfg => cfg.ImgQuality = q);
    }

    private void RefreshPreviewSizeBounds()
    {
        var c = App.Inst.Config;
        bool clamped = c.ClampPreviewSizes(out int maxPx);
        if (clamped)
            c.Save();

        int minPx = Math.Min(Cfg.MinPreviewPx, maxPx);
        _shotMinPx = minPx;
        _shotMaxPx = maxPx;

        _syncingShotOpts = true;
        SldShotSize.Minimum = minPx;
        SldShotSize.Maximum = maxPx;

        var ticks = new DoubleCollection();
        var snaps = new List<int>(8) { minPx };
        double span = maxPx - minPx;
        if (span >= 80)
        {
            for (int i = 1; i <= 4; i++)
            {
                int raw = (int) Math.Round((minPx + span * (i / 5.0)) / 10.0) * 10;
                raw = Math.Clamp(raw, minPx + 10, maxPx - 10);
                if (snaps[^1] != raw)
                {
                    ticks.Add(raw);
                    snaps.Add(raw);
                }
            }
        }
        if (snaps[^1] != maxPx)
            snaps.Add(maxPx);

        SldShotSize.Ticks = ticks;
        _shotSizeSnaps = snaps.ToArray();
        _syncingShotOpts = false;
    }

    public void OnDisplayMetricsChanged()
    {
        if (SldShotSize == null) return;
        RefreshPreviewSizeBounds();
        var c = App.Inst.Config;
        int mode = Math.Clamp(CmbShotAnim.SelectedIndex, 0, 2);
        if (mode is 1 or 2)
        {
            int sz = Math.Clamp(mode == 1 ? c.IosSize : c.PhotoSize, _shotMinPx, _shotMaxPx);
            _syncingShotOpts = true;
            SldShotSize.Value = sz;
            TxtShotSize.Text = sz.ToString(CultureInfo.InvariantCulture);
            _syncingShotOpts = false;
        }
    }

    private void SyncShotAnimSubUi()
    {
        if (PnlShotAnimOpts == null) return;
        RefreshPreviewSizeBounds();

        var c = App.Inst.Config;
        int mode = Math.Clamp(CmbShotAnim.SelectedIndex, 0, 2);
        bool show = mode is 1 or 2;
        int clickAct = Math.Clamp(c.PreviewClickAction, 0, 3);
        bool showExt = clickAct == 3;

        if (show)
        {
            int pos = Math.Clamp(mode == 1 ? c.IosPos : c.PhotoPos, 0, 5);
            int sz = Math.Clamp(mode == 1 ? c.IosSize : c.PhotoSize, _shotMinPx, _shotMaxPx);

            _syncingShotOpts = true;
            CmbShotPos.SelectedIndex = pos;
            SldShotSize.Value = sz;
            TxtShotSize.Text = sz.ToString(CultureInfo.InvariantCulture);
            CmbPreviewClick.SelectedIndex = clickAct;
            TxtExtEditor.Text = c.ExternalEditorPath;
            _syncingShotOpts = false;
        }

        bool outerAlreadyOpen = _foldOpen.GetValueOrDefault(PnlShotAnimOpts, PnlShotAnimOpts.Visibility == Visibility.Visible);
        if (!outerAlreadyOpen && show)
        {
            SetSectionOpen(PnlExtEditor, showExt, animate: false);
            SetSectionOpen(PnlShotAnimOpts, true, animate: true);
        }
        else if (!show)
        {
            SetSectionOpen(PnlShotAnimOpts, false, animate: true);
        }
        else
        {
            SetSectionOpen(PnlShotAnimOpts, true, animate: true);
            SetSectionOpen(PnlExtEditor, showExt, animate: true);
        }
    }

    public void SyncExternalEditorText(string path)
    {
        if (TxtExtEditor == null) return;
        _syncingShotOpts = true;
        TxtExtEditor.Text = path;
        _syncingShotOpts = false;
    }

    private void PickExternalEditor()
    {
        var dlg = new OpenFileDialog
        {
            Title = L.S("选择外置图片编辑器", "Select External Image Editor"),
            Filter = L.S(
                "可执行程序 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
                "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All Files (*.*)|*.*")
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        TxtExtEditor.Text = dlg.FileName;
    }

    private void CommitShotSizeText()
    {
        if (_loading || _syncingShotOpts) return;
        RefreshPreviewSizeBounds();
        var c = App.Inst.Config;
        int cur = c.ShotAnim == 1 ? c.IosSize : c.PhotoSize;
        if (!int.TryParse(TxtShotSize.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            v = cur;
        v = Math.Clamp(v, _shotMinPx, _shotMaxPx);

        _syncingShotOpts = true;
        TxtShotSize.Text = v.ToString(CultureInfo.InvariantCulture);
        SldShotSize.Value = v;
        _syncingShotOpts = false;
        ApplyShotSizeValue(v);
    }

    private void ApplyShotSizeValue(int sz)
    {
        SaveUi(c =>
        {
            if (c.ShotAnim == 1) c.IosSize = sz;
            else if (c.ShotAnim == 2) c.PhotoSize = sz;
        });
    }

    private void PickExternalAudio(bool isDoneSlot)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.S("选择音效文件", "Select Sound File"),
            Filter = L.S(
                "音频文件 (*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac)|*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac|所有文件 (*.*)|*.*",
                "Audio Files (*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac)|*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac|All Files (*.*)|*.*")
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        string path = dlg.FileName;
        _loading = true;
        if (isDoneSlot)
        {
            App.Inst.Config.SfxDone = path;
            PopulateSfxCombo(CmbSfxDone, path);
        }
        else
        {
            App.Inst.Config.SfxShutter = path;
            PopulateSfxCombo(CmbSfxShutter, path);
        }
        App.Inst.Config.Save();
        _loading = false;

        Sfx.Play(path);
    }

    private void SaveUi(Action<Cfg> mut)
    {
        if (_loading) return;
        var c = App.Inst.Config;
        mut(c);
        c.Save();
    }

    private void BeginRec(int slot)
    {
        if (_recSlot == slot) { CancelRec(); return; }
        _recSlot = slot;
        Hk.UnbindAll(Hwnd);
        if (Hwnd != IntPtr.Zero)
        {
            var prev = Win32.ImmAssociateContext(Hwnd, IntPtr.Zero);
            if (prev != IntPtr.Zero) _savedImc = prev;
        }
        UpdateHkLabels();
    }

    private void CancelRec()
    {
        if (_recSlot == 0) return;
        _recSlot = 0;
        if (Hwnd != IntPtr.Zero && _savedImc != IntPtr.Zero)
            Win32.ImmAssociateContext(Hwnd, _savedImc);
        RefreshHotkeys();
    }

    private void ClearHk(int slot)
    {
        _recSlot = 0;
        var c = App.Inst.Config;
        if (slot == 1) c.HkRegion = new Bind();
        else if (slot == 2) c.HkFull = new Bind();
        else if (slot == 3) c.HkActive = new Bind();
        c.Save();
        RefreshHotkeys();
    }

    public void RefreshHotkeys()
    {
        if (Hwnd == IntPtr.Zero) return;
        var (rOk, fOk, aOk) = Hk.ApplyAll(Hwnd, App.Inst.Config);
        BadgeErrRegion.Visibility = rOk ? Visibility.Collapsed : Visibility.Visible;
        BadgeErrFull.Visibility = fOk ? Visibility.Collapsed : Visibility.Visible;
        BadgeErrActive.Visibility = aOk ? Visibility.Collapsed : Visibility.Visible;
        UpdateHkLabels();
    }

    private void UpdateHkLabels()
    {
        var c = App.Inst.Config;
        string recPrompt = L.S("请按键 (Esc 取消)...", "Press keys (Esc to cancel)...");
        BtnHkRegion.Content = _recSlot == 1 ? recPrompt : c.HkRegion.Label();
        BtnHkFull.Content = _recSlot == 2 ? recPrompt : c.HkFull.Label();
        BtnHkActive.Content = _recSlot == 3 ? recPrompt : c.HkActive.Label();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (Program.WakeMsg != 0 && msg == Program.WakeMsg)
        {
            Dispatcher.BeginInvoke(() => App.Inst.ShowMain());
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_DISPLAYCHANGE)
        {
            Dispatcher.BeginInvoke(OnDisplayMetricsChanged);
        }

        if (msg == Win32.WM_TRAY)
        {
            Dispatcher.BeginInvoke(() => App.Inst.TrayIcon?.HandleTrayMsg(lParam));
            handled = true;
            return IntPtr.Zero;
        }

        if (_recSlot != 0)
        {
            bool isDown = msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
            bool isSnapUp = msg is Win32.WM_KEYUP or Win32.WM_SYSKEYUP && ((uint) wParam.ToInt64() & 0xFF) == 0x2C;

            if (isDown || isSnapUp)
            {
                uint vk = (uint) wParam.ToInt64() & 0xFF;
                if (vk == 0xE5) vk = Win32.ImmGetVirtualKey(hwnd) & 0xFF;
                if (vk == 0x1B)
                {
                    CancelRec();
                    handled = true;
                    return IntPtr.Zero;
                }
                if (Bind.TryFromVk(vk, out var b))
                {
                    int slot = _recSlot;
                    _recSlot = 0;
                    if (_savedImc != IntPtr.Zero)
                        Win32.ImmAssociateContext(Hwnd, _savedImc);
                    var c = App.Inst.Config;
                    if (slot == 1) c.HkRegion = b;
                    else if (slot == 2) c.HkFull = b;
                    else if (slot == 3) c.HkActive = b;
                    c.Save();
                    RefreshHotkeys();
                    handled = true;
                    return IntPtr.Zero;
                }
            }
        }

        if (msg == Win32.WM_HOTKEY && _recSlot == 0)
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
                Dispatcher.BeginInvoke(() => _ = App.Inst.TriggerCaptureAsync(mode, fromPanel: false));
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }
}
