using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace ScreenSlop;

public partial class GeneralPage : SettingsPage
{
    private sealed class GestureRowUi
    {
        public required int Index;
        public required TextBlock Label;
        public required ComboBox Combo;
        public required ComboBoxItem[] ActionItems;
        public required Border ExtWrap;
        public required TextBlock ExtLabel;
        public required TextBox ExtBox;
        public required Button ExtBrowseBtn;
    }

    private static readonly ToastAct[] ActionOrder =
    [
        ToastAct.None,
        ToastAct.Dismiss,
        ToastAct.PinSticker,
        ToastAct.BuiltInEditor,
        ToastAct.DefaultViewer,
        ToastAct.ShowInFolder,
        ToastAct.ExternalProgram,
        ToastAct.CopyImage,
        ToastAct.QuickSave,
        ToastAct.SaveAs
    ];

    private readonly List<GestureRowUi> _gestureRows = new(7);
    private int[] _shotSizeSnaps = [120, 180, 240, 300, 360, 420, 480];
    private int _shotMinPx = Cfg.MinPreviewPx;
    private int _shotMaxPx = 540;
    private bool _syncingShotOpts;

    public GeneralPage()
    {
        InitializeComponent();
        BuildGestureRowsUi();
    }

    private void BuildGestureRowsUi()
    {
        PnlGestureRows.Children.Clear();
        _gestureRows.Clear();

        for (int i = 0; i < 7; i++)
        {
            int idx = i;

            var rowGrid = new Grid { Margin = new Thickness(0, 0, 0, i == 6 ? 2 : 8) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var ico = new GestureIcon(idx)
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(-2, 0, 10, 0)
            };

            var lbl = new TextBlock
            {
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");

            leftStack.Children.Add(ico);
            leftStack.Children.Add(lbl);
            rowGrid.Children.Add(leftStack);

            var cmb = new ComboBox
            {
                Width = 208,
                VerticalAlignment = VerticalAlignment.Center
            };
            var items = new ComboBoxItem[ActionOrder.Length];
            for (int a = 0; a < ActionOrder.Length; a++)
            {
                var cbi = new ComboBoxItem { Tag = ActionOrder[a] };
                items[a] = cbi;
                cmb.Items.Add(cbi);
            }
            Grid.SetColumn(cmb, 1);
            rowGrid.Children.Add(cmb);

            // Collapsible per-gesture external executable row
            var extGrid = new Grid { Margin = new Thickness(26, 0, 0, 10) };
            extGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            extGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            extGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var extLbl = new TextBlock
            {
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            extLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            extGrid.Children.Add(extLbl);

            var extBox = new TextBox
            {
                Height = 30,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(8, 0, 8, 0),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                FontSize = 12
            };
            Grid.SetColumn(extBox, 1);
            extGrid.Children.Add(extBox);

            var extBtn = new Button
            {
                Height = 30,
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(11, 0, 11, 0)
            };
            Grid.SetColumn(extBtn, 2);
            extGrid.Children.Add(extBtn);

            var extWrap = new Border
            {
                Visibility = Visibility.Collapsed,
                ClipToBounds = true,
                Child = extGrid
            };

            var ui = new GestureRowUi
            {
                Index = idx,
                Label = lbl,
                Combo = cmb,
                ActionItems = items,
                ExtWrap = extWrap,
                ExtLabel = extLbl,
                ExtBox = extBox,
                ExtBrowseBtn = extBtn
            };

            cmb.SelectionChanged += (_, _) =>
            {
                if (_syncingShotOpts) return;
                int sel = Math.Clamp(cmb.SelectedIndex, 0, ActionOrder.Length - 1);
                ToastAct chosen = ActionOrder[sel];
                SaveUi(c =>
                {
                    c.SetGestureAct(idx, chosen);
                    if (chosen == ToastAct.ExternalProgram &&
                        string.IsNullOrWhiteSpace(c.GetGestureExt(idx)) &&
                        !string.IsNullOrWhiteSpace(c.ExternalEditorPath))
                    {
                        c.SetGestureExt(idx, c.ExternalEditorPath);
                        _syncingShotOpts = true;
                        extBox.Text = c.GetGestureExt(idx);
                        _syncingShotOpts = false;
                    }
                });
                Owner.SetSectionOpen(extWrap, chosen == ToastAct.ExternalProgram, animate: true);
                ShotToastWin.RefreshActiveTooltips();
            };

            extBox.TextChanged += (_, _) =>
            {
                if (_syncingShotOpts) return;
                SaveUi(c => c.SetGestureExt(idx, extBox.Text));
            };

            extBtn.Click += (_, _) => PickExternalProgramForGesture(ui);

            _gestureRows.Add(ui);
            PnlGestureRows.Children.Add(rowGrid);
            PnlGestureRows.Children.Add(extWrap);
        }
    }

    private static string GestureTitle(int idx) => idx switch
    {
        0 => L.S("左键点击", "Left Click"),
        1 => L.S("右键点击", "Right Click"),
        2 => L.S("中键点击", "Middle Click"),
        3 => L.S("向上拉动", "Pull Up"),
        4 => L.S("向下拉动", "Pull Down"),
        5 => L.S("向左拉动", "Pull Left"),
        _ => L.S("向右拉动", "Pull Right")
    };

    private static string ActionTitle(ToastAct act) => act switch
    {
        ToastAct.None => L.S("无动作", "None"),
        ToastAct.Dismiss => L.S("关闭预览", "Dismiss"),
        ToastAct.PinSticker => L.S("转为磁贴", "Pin as Sticker"),
        ToastAct.BuiltInEditor => L.S("使用内置编辑器", "Built-in Editor"),
        ToastAct.DefaultViewer => L.S("使用默认图片查看器", "Default Image Viewer"),
        ToastAct.ShowInFolder => L.S("在文件夹中显示", "Show in Folder"),
        ToastAct.ExternalProgram => L.S("使用外置程序打开", "Open with External App"),
        ToastAct.CopyImage => L.S("复制到剪贴板", "Copy to Clipboard"),
        ToastAct.QuickSave => L.S("快速保存", "Quick Save"),
        ToastAct.SaveAs => L.S("另存为...", "Save As..."),
        _ => L.S("无动作", "None")
    };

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
        LblExcludeShotAnim.Text = L.S("截屏时隐藏完成动画预览", "Exclude Capture Animation from Captures");
        LblGestureHdr.Text = L.S("预览卡片手势动作", "Preview Card Gestures");
        LblStartMin.Text = L.S("启动时最小化到系统托盘", "Start Minimized to System Tray");
        LblAutoStart.Text = L.S("开机自动启动", "Launch at Windows Startup");

        string extLblTxt = L.S("外置程序", "Program");
        string browseTxt = L.S("浏览...", "Browse...");
        foreach (var g in _gestureRows)
        {
            g.Label.Text = GestureTitle(g.Index);
            g.ExtLabel.Text = extLblTxt;
            g.ExtBrowseBtn.Content = browseTxt;
            for (int a = 0; a < ActionOrder.Length; a++)
                g.ActionItems[a].Content = ActionTitle(ActionOrder[a]);
        }

        ShotToastWin.RefreshActiveTooltips();
    }

    internal void Init(Cfg c)
    {
        CmbLang.SelectedIndex = Math.Clamp(c.Lang, 0, 2);
        CmbTheme.SelectedIndex = Math.Clamp(c.Theme, 0, 2);
        SwAnimUi.IsChecked = c.AnimUi;
        SwAnimOverlay.IsChecked = c.AnimOverlay;
        CmbShotAnim.SelectedIndex = Math.Clamp(c.ShotAnim, 0, 2);
        SwExcludeShotAnim.IsChecked = c.ExcludeShotAnim;
        SyncGestureControls(c, animateSections: false);
        SyncShotAnimSubUi(animate: false);
        SwStartMin.IsChecked = c.StartMinimized;
        SwAutoStart.IsChecked = c.AutoStart;

        WireEvents();
    }

    private void SyncGestureControls(Cfg c, bool animateSections)
    {
        _syncingShotOpts = true;
        foreach (var g in _gestureRows)
        {
            ToastAct act = c.GetGestureAct(g.Index);
            int sel = Array.IndexOf(ActionOrder, act);
            g.Combo.SelectedIndex = sel >= 0 ? sel : 0;
            g.ExtBox.Text = c.GetGestureExt(g.Index);
        }
        _syncingShotOpts = false;

        foreach (var g in _gestureRows)
        {
            bool showExt = c.GetGestureAct(g.Index) == ToastAct.ExternalProgram;
            Owner.SetSectionOpen(g.ExtWrap, showExt, animate: animateSections);
        }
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
            SyncShotAnimSubUi(animate: true);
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

    private void SyncShotAnimSubUi(bool animate)
    {
        if (PnlShotAnimOpts == null) return;
        RefreshPreviewSizeBounds();

        var c = App.Inst.Config;
        int mode = Math.Clamp(CmbShotAnim.SelectedIndex, 0, 2);
        bool show = mode is 1 or 2;

        if (show)
        {
            int pos = Math.Clamp(mode == 1 ? c.IosPos : c.PhotoPos, 0, 5);
            int sz = Math.Clamp(mode == 1 ? c.IosSize : c.PhotoSize, _shotMinPx, _shotMaxPx);

            _syncingShotOpts = true;
            CmbShotPos.SelectedIndex = pos;
            SldShotSize.Value = sz;
            TxtShotSize.Text = sz.ToString(CultureInfo.InvariantCulture);
            SwExcludeShotAnim.IsChecked = c.ExcludeShotAnim;
            _syncingShotOpts = false;

            SyncGestureControls(c, animateSections: false);
        }

        Owner.SetSectionOpen(PnlShotAnimOpts, show, animate: animate);
    }

    internal void SyncGestureExternalText(int gestureIdx, string path)
    {
        if (gestureIdx < 0 || gestureIdx >= _gestureRows.Count) return;
        _syncingShotOpts = true;
        _gestureRows[gestureIdx].ExtBox.Text = path;
        _syncingShotOpts = false;
    }

    private void PickExternalProgramForGesture(GestureRowUi row)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.S("选择外置程序", "Select External Program"),
            Filter = L.S(
                "可执行程序 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
                "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All Files (*.*)|*.*")
        };
        if (dlg.ShowDialog(Owner) != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        row.ExtBox.Text = dlg.FileName;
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
