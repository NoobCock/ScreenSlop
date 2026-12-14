using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace ScreenSlop;

public partial class GeneralPage : SettingsPage
{
    private int[] _shotSizeSnaps = [120, 180, 240, 300, 360, 420, 480];
    private int _shotMinPx = Cfg.MinPreviewPx;
    private int _shotMaxPx = 540;
    private bool _syncingShotOpts;

    public GeneralPage() => InitializeComponent();

    internal void ApplyLang()
    {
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
        LblExcludeShotAnim.Text = L.S("截屏时隐藏完成动画预览", "Exclude Capture Animation from Captures");
        LblStartMin.Text = L.S("启动时最小化到系统托盘", "Start Minimized to System Tray");
        LblAutoStart.Text = L.S("开机自动启动", "Launch at Windows Startup");
    }

    internal void Init(Cfg c)
    {
        CmbLang.SelectedIndex = Math.Clamp(c.Lang, 0, 2);
        CmbTheme.SelectedIndex = Math.Clamp(c.Theme, 0, 2);
        SwAnimUi.IsChecked = c.AnimUi;
        SwAnimOverlay.IsChecked = c.AnimOverlay;
        CmbShotAnim.SelectedIndex = Math.Clamp(c.ShotAnim, 0, 2);
        CmbPreviewClick.SelectedIndex = Math.Clamp(c.PreviewClickAction, 0, 3);
        TxtExtEditor.Text = c.ExternalEditorPath;
        SwExcludeShotAnim.IsChecked = c.ExcludeShotAnim;
        SyncShotAnimSubUi();
        SwStartMin.IsChecked = c.StartMinimized;
        SwAutoStart.IsChecked = c.AutoStart;

        WireEvents();
    }

    private void WireEvents()
    {
        SwStartMin.Click += (_, _) => SaveUi(c => c.StartMinimized = SwStartMin.IsChecked == true);
        SwAutoStart.Click += (_, _) => SaveUi(c => { c.AutoStart = SwAutoStart.IsChecked == true; c.SyncAutoStart(); });
        CmbTheme.SelectionChanged += (_, _) => SaveUi(c => { c.Theme = CmbTheme.SelectedIndex; App.Inst.ApplyTheme(); });
        CmbLang.SelectionChanged += (_, _) => SaveUi(c => { c.Lang = CmbLang.SelectedIndex; App.Inst.ApplyLang(); });
        SwAnimUi.Click += (_, _) => SaveUi(c => { c.AnimUi = SwAnimUi.IsChecked == true; App.Inst.NotifyAnimChanged(); });
        SwAnimOverlay.Click += (_, _) => SaveUi(c => c.AnimOverlay = SwAnimOverlay.IsChecked == true);
        CmbShotAnim.SelectionChanged += (_, _) =>
        {
            int mode = Math.Clamp(CmbShotAnim.SelectedIndex, 0, 2);
            SaveUi(c => c.ShotAnim = mode);
            SyncShotAnimSubUi();
        };

        CmbShotPos.SelectionChanged += (_, _) =>
        {
            if (_syncingShotOpts) return;
            int pos = Math.Clamp(CmbShotPos.SelectedIndex, 0, 5);
            SaveUi(c =>
            {
                if (c.ShotAnim == 1) c.IosPos = pos;
                else if (c.ShotAnim == 2) c.PhotoPos = pos;
            });
        };

        SldShotSize.ValueChanged += (_, e) =>
        {
            if (_syncingShotOpts) return;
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
            if (_syncingShotOpts) return;
            int act = Math.Clamp(CmbPreviewClick.SelectedIndex, 0, 3);
            SaveUi(c => c.PreviewClickAction = act);
            Owner.SetSectionOpen(PnlExtEditor, act == 3, animate: true);
            ShotToastWin.RefreshActiveTooltips();
        };

        TxtExtEditor.TextChanged += (_, _) =>
        {
            if (_syncingShotOpts) return;
            SaveUi(c => c.ExternalEditorPath = TxtExtEditor.Text.Trim().Trim('"'));
        };

        BtnPickExtEditor.Click += (_, _) => PickExternalEditor();
        SwExcludeShotAnim.Click += (_, _) => SaveUi(c =>
        {
            c.ExcludeShotAnim = SwExcludeShotAnim.IsChecked == true;
            App.Inst.ApplyShotAnimExclusion();
        });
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

    internal void OnDisplayMetricsChanged()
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
            SwExcludeShotAnim.IsChecked = c.ExcludeShotAnim;
            _syncingShotOpts = false;
        }

        Owner.SetNestedSections(PnlShotAnimOpts, show, PnlExtEditor, showExt);
    }

    internal void SyncExternalEditorText(string path)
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
        if (dlg.ShowDialog(Owner) != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        TxtExtEditor.Text = dlg.FileName;
    }

    private void CommitShotSizeText()
    {
        if (_syncingShotOpts) return;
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
}
