using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ScreenSlop;

public partial class MainWindow
{
    private const double SearchCollapsedBtnW = 40.0;
    private const double SearchExpandedRailW = 168.0;
    private const double SearchExpandedFloatW = 236.0;

    private sealed record CardSlot(Border Card, Panel HomePanel, int HomeIndex, int PageIdx, string ExtraKeywords);

    private readonly List<CardSlot> _cardSlots = new();
    private readonly List<CardSlot> _lastMatches = new();
    private readonly List<Panel> _searchGroups = new();
    private readonly List<(Button Btn, TextBlock TitleTb, int PageIdx)> _searchCatHdrs = new();
    private readonly Dictionary<Border, int> _hlToks = new();

    private bool _searchOpen;
    private bool _inSearchView;
    private bool _suppressSearchEvt;
    private bool _suppressNavCheck;
    private int _searchBarTok;

    private static readonly string[][] CardKeywords =
    [
        // Page 0: Capture
        [
            "区域截屏 截取全屏 当前窗口 region fullscreen active window capture",
            "面板触发截屏延迟 倒计时 延时 delay timer countdown",
            "全屏截屏覆盖范围 多屏 显示器 屏幕 scope monitor display multi",
            "使软件界面在截屏中不可见 隐藏 自身 排除 hide app ui exclude self invisible capture",
            "捕获鼠标指针 光标 箭头 鼠标 cursor mouse pointer arrow capture"
        ],
        // Page 1: Annotations
        [
            "默认标注颜色 色板 调色 color palette swatch default",
            "默认笔画与图形粗细 线宽 画笔 线条 箭头 框选 stroke thickness width pen line",
            "默认文字字号 字体 大小 text font size",
            "默认马赛克模式 像素块 高斯模糊 涂抹模糊 作用方式 笔刷粗细 粒度 模糊度 强度 mosaic pixelate gaussian blur smudge brush strength block"
        ],
        // Page 2: Hotkeys
        [
            "快捷键 热键 区域 窗口 截屏 hotkey shortcut keybind region window",
            "快捷键 热键 直接截取全屏 PrtScn PrintScreen hotkey shortcut fullscreen",
            "快捷键 热键 截取当前活动窗口 Alt hotkey shortcut active window"
        ],
        // Page 3: Output & Save
        [
            "框选后进入原地标注 直接输出 编辑 annotate edit selection direct",
            "复制到剪贴板 自动复制 copy clipboard",
            "自动保存到默认目录 存盘 auto save folder",
            "输出图片格式 图片压缩质量 无损 png jpg jpeg webp avif bmp format quality lossless compression",
            "保存目录与命名规则 路径 子文件夹模式 文件名模式 占位符 变量 save folder directory path subfolder filename pattern variable %",
            "截屏触发音效 快门 声音 音频 shutter sound audio sfx",
            "截屏完成输出音效 提示音 声音 音频 complete done output sound audio sfx",
            "发送通知 气泡 弹窗 提示 notification toast notify"
        ],
        // Page 4: General
        [
            "界面语言 中文 英文 双语 language chinese english locale",
            "应用主题 深色 浅色 暗黑 夜间 模式 theme dark light mode",
            "主面板界面动画 过渡 特效 panel ui animation transition",
            "截屏界面动画 吸附 工具栏 overlay snap animation",
            "截屏完成动画模式 弹出目标位置 预览卡片尺寸 大小 点击预览卡片动作 默认查看器 内置编辑器 文件夹 外置编辑器 截屏时隐藏完成动画预览 排除 ios photo none toast preview card position size click viewer external editor exclude capture animation",
            "启动时最小化到系统托盘 后台 tray minimize background",
            "开机自动启动 自启 startup boot autostart launch"
        ]
    ];

    private void InitSearch()
    {
        _cardSlots.Clear();
        for (int p = 0; p < _views.Length; p++)
        {
            if (_views[p].Content is not Panel panel) continue;
            int cardOrd = 0;
            for (int i = 0; i < panel.Children.Count; i++)
            {
                if (panel.Children[i] is not Border bd) continue;
                string kw = p < CardKeywords.Length && cardOrd < CardKeywords[p].Length
                    ? CardKeywords[p][cardOrd]
                    : "";
                _cardSlots.Add(new CardSlot(bd, panel, i, p, kw));
                cardOrd++;
            }
        }

        BtnSearch.Click += (_, _) => OpenSearch();
        BtnSearchInner.Click += (_, _) => CloseSearch(animate: IsLoaded && App.Inst.Config.AnimUi);
        BtnCloseSearch.Click += (_, _) => CloseSearch(animate: IsLoaded && App.Inst.Config.AnimUi);

        TxtSearch.TextChanged += OnSearchTextChanged;
        TxtSearch.GotKeyboardFocus += (_, _) => SearchBarCard.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
        TxtSearch.LostKeyboardFocus += (_, _) =>
        {
            if (_searchOpen)
                SearchBarCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        };
        TxtSearch.PreviewKeyDown += OnSearchBoxKeyDown;

        foreach (var rb in _navs)
            rb.Click += OnNavClickedMaybeSameTab;

        PreviewKeyDown += OnWindowSearchPreviewKeyDown;
        PreviewMouseDown += OnWindowSearchPreviewMouseDown;
    }

    private void ApplySearchLang()
    {
        BtnSearch.ToolTip = L.S("搜索设置 (Ctrl+F)", "Search settings (Ctrl+F)");
        BtnSearchInner.ToolTip = L.S("收起搜索框", "Collapse search");
        BtnCloseSearch.ToolTip = L.S("关闭搜索 (Esc)", "Close search (Esc)");
        TxtSearchHint.Text = L.S("搜索设置...", "Search...");
        HdrSearch.Text = L.S("搜索结果", "Search Results");
        TxtSearchEmpty.Text = L.S("未找到匹配的设置项", "No matching settings found");

        string jumpTip = L.S("跳转至所在分页", "Jump to category page");
        foreach (var (btn, titleTb, pageIdx) in _searchCatHdrs)
        {
            titleTb.Text = _navTexts[pageIdx].Text;
            btn.ToolTip = jumpTip;
        }
    }

    private double TargetSearchWidth(bool navCollapsed)
        => navCollapsed ? SearchExpandedFloatW : SearchExpandedRailW;

    private void SyncSearchBarWidthOnCollapse(bool collapsed, bool animate)
    {
        if (!_searchOpen) return;
        double w = TargetSearchWidth(collapsed);
        if (!animate || !App.Inst.Config.AnimUi)
        {
            SearchBarCard.BeginAnimation(WidthProperty, null);
            SearchBarCard.Width = w;
            return;
        }
        SearchBarCard.BeginAnimation(
            WidthProperty,
            new DoubleAnimation(w, TimeSpan.FromMilliseconds(280)) { EasingFunction = Md3DecelEase.Shared });
    }

    private void OpenSearch()
    {
        CancelRec();
        _varFlyout.Hide(animate: false);

        int tok = ++_searchBarTok;
        bool wasOpen = _searchOpen;
        _searchOpen = true;

        BtnSearch.IsHitTestVisible = false;
        SearchBarCard.Visibility = Visibility.Visible;

        double targetW = TargetSearchWidth(_navCollapsed);
        bool animate = IsLoaded && App.Inst.Config.AnimUi;

        if (!animate)
        {
            BtnSearch.BeginAnimation(OpacityProperty, null);
            BtnSearch.Opacity = 0.0;
            SearchBarCard.BeginAnimation(WidthProperty, null);
            SearchBarCard.BeginAnimation(OpacityProperty, null);
            SearchInputBody.BeginAnimation(OpacityProperty, null);
            SearchBarCard.Width = targetW;
            SearchBarCard.Opacity = 1.0;
            SearchInputBody.Opacity = 1.0;
        }
        else if (!wasOpen)
        {
            var ease = Md3EmphasizedEase.Shared;
            var decel = Md3DecelEase.Shared;
            double fromW = SearchBarCard.ActualWidth > SearchCollapsedBtnW ? SearchBarCard.ActualWidth : SearchCollapsedBtnW;

            BtnSearch.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(90)) { EasingFunction = decel });
            SearchBarCard.BeginAnimation(OpacityProperty, null);
            SearchBarCard.Opacity = 1.0;
            SearchBarCard.BeginAnimation(WidthProperty, new DoubleAnimation(fromW, targetW, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });

            SearchInputBody.BeginAnimation(OpacityProperty, null);
            SearchInputBody.Opacity = 0.0;
            SearchInputBody.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200))
                {
                    BeginTime = TimeSpan.FromMilliseconds(55),
                    EasingFunction = decel
                });
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_searchBarTok != tok || !_searchOpen) return;
            TxtSearch.Focus();
            TxtSearch.SelectAll();
        }));
    }

    private void CloseSearch(bool animate)
    {
        bool hadView = _inSearchView;
        if (!_searchOpen && !hadView && string.IsNullOrEmpty(TxtSearch.Text))
            return;

        int tok = ++_searchBarTok;
        _searchOpen = false;

        _suppressSearchEvt = true;
        TxtSearch.Text = "";
        _suppressSearchEvt = false;
        TxtSearchHint.Visibility = Visibility.Visible;

        if (hadView)
            ExitSearchView(animate);

        BtnSearch.IsHitTestVisible = true;
        AnimateCollapseSearchBar(tok, animate && IsLoaded && App.Inst.Config.AnimUi);
    }

    private void CloseSearchBeforeNav()
    {
        int tok = ++_searchBarTok;
        _searchOpen = false;
        _inSearchView = false;

        _suppressSearchEvt = true;
        TxtSearch.Text = "";
        _suppressSearchEvt = false;
        TxtSearchHint.Visibility = Visibility.Visible;

        RestoreAllCardsHome();

        BtnSearch.IsHitTestVisible = true;
        AnimateCollapseSearchBar(tok, IsLoaded && App.Inst.Config.AnimUi && SearchBarCard.Visibility == Visibility.Visible);
    }

    private void AnimateCollapseSearchBar(int tok, bool doAnim)
    {
        if (!doAnim)
        {
            SearchBarCard.BeginAnimation(WidthProperty, null);
            SearchBarCard.BeginAnimation(OpacityProperty, null);
            SearchInputBody.BeginAnimation(OpacityProperty, null);
            SearchBarCard.Width = SearchCollapsedBtnW;
            SearchBarCard.Opacity = 0.0;
            SearchInputBody.Opacity = 0.0;
            SearchBarCard.Visibility = Visibility.Collapsed;
            SearchBarCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            BtnSearch.BeginAnimation(OpacityProperty, null);
            BtnSearch.Opacity = 1.0;
            return;
        }

        var ease = Md3EmphasizedEase.Shared;
        var decel = Md3DecelEase.Shared;
        double curW = SearchBarCard.ActualWidth > SearchCollapsedBtnW ? SearchBarCard.ActualWidth : TargetSearchWidth(_navCollapsed);

        // Keep capsule fully opaque while retracting horizontally; fade inner text first, then cross-fade into BtnSearch at landing
        var shrink = new DoubleAnimation(curW, SearchCollapsedBtnW, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease };
        shrink.Completed += (_, _) =>
        {
            if (_searchBarTok != tok || _searchOpen) return;
            SearchBarCard.BeginAnimation(WidthProperty, null);
            SearchBarCard.BeginAnimation(OpacityProperty, null);
            SearchInputBody.BeginAnimation(OpacityProperty, null);
            SearchBarCard.Width = SearchCollapsedBtnW;
            SearchBarCard.Opacity = 0.0;
            SearchInputBody.Opacity = 0.0;
            SearchBarCard.Visibility = Visibility.Collapsed;
            SearchBarCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        };

        SearchBarCard.BeginAnimation(WidthProperty, shrink);
        SearchInputBody.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = decel });

        var cardFadeOut = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(110))
        {
            BeginTime = TimeSpan.FromMilliseconds(190),
            EasingFunction = decel
        };
        SearchBarCard.BeginAnimation(OpacityProperty, cardFadeOut);

        var btnFadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(130))
        {
            BeginTime = TimeSpan.FromMilliseconds(170),
            EasingFunction = decel
        };
        BtnSearch.BeginAnimation(OpacityProperty, btnFadeIn);
    }

    private void OnNavClickedMaybeSameTab(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        int idx = Array.IndexOf(_navs, rb);
        if (idx < 0 || idx != _curIdx) return;
        if (!_inSearchView && !_searchOpen) return;

        bool wasView = _inSearchView;
        CloseSearchBeforeNav();
        if (wasView)
            SwitchPage(_curIdx, IsLoaded && App.Inst.Config.AnimUi, forceFromSearch: true);
    }

    private void OnWindowSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recSlot != 0) return;

        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            OpenSearch();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && (_searchOpen || _inSearchView) && !TxtSearch.IsKeyboardFocused)
        {
            CloseSearch(animate: IsLoaded && App.Inst.Config.AnimUi);
            e.Handled = true;
        }
    }

    private void OnWindowSearchPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_searchOpen || !string.IsNullOrWhiteSpace(TxtSearch.Text))
            return;

        if (e.OriginalSource is DependencyObject src &&
            (IsDescendantOf(src, SearchBarCard) || IsDescendantOf(src, BtnSearch)))
            return;

        CloseSearch(animate: IsLoaded && App.Inst.Config.AnimUi);
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseSearch(animate: IsLoaded && App.Inst.Config.AnimUi);
            Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && _lastMatches.Count > 0)
        {
            JumpToSettingCard(_lastMatches[0]);
            e.Handled = true;
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSearchEvt) return;
        string raw = TxtSearch.Text ?? "";
        TxtSearchHint.Visibility = string.IsNullOrEmpty(raw) ? Visibility.Visible : Visibility.Collapsed;
        UpdateSearchResults(raw);
    }

    private void UpdateSearchResults(string raw)
    {
        string q = raw.Trim();
        if (string.IsNullOrEmpty(q))
        {
            if (_inSearchView)
                ExitSearchView(animate: IsLoaded && App.Inst.Config.AnimUi);
            return;
        }

        CancelRec();
        _varFlyout.Hide(animate: false);

        string[] tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _lastMatches.Clear();

        foreach (var slot in _cardSlots)
        {
            string hay = BuildSlotHaystack(slot);
            bool allHit = true;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (hay.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) < 0)
                {
                    allHit = false;
                    break;
                }
            }
            if (allHit)
                _lastMatches.Add(slot);
        }

        bool firstEnter = !_inSearchView;
        RestoreAllCardsHome();
        EnterSearchView(animate: firstEnter && IsLoaded && App.Inst.Config.AnimUi);
        var catStyle = (Style) FindResource("SearchCatBtn");
        string jumpTip = L.S("跳转至所在分页", "Jump to category page");

        for (int p = 0; p < _views.Length; p++)
        {
            CardSlot? firstInCat = null;
            StackPanel? grp = null;

            foreach (var slot in _lastMatches)
            {
                if (slot.PageIdx != p) continue;
                firstInCat ??= slot;
                if (grp == null)
                {
                    var titleTb = new TextBlock
                    {
                        Text = _navTexts[p].Text,
                        FontSize = 12.5,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var chev = new TextBlock
                    {
                        FontFamily = (FontFamily) FindResource("FluentIcons"),
                        Text = "\uE76C",
                        FontSize = 10,
                        Margin = new Thickness(5, 1, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var row = new StackPanel { Orientation = Orientation.Horizontal };
                    row.Children.Add(titleTb);
                    row.Children.Add(chev);

                    var hdrBtn = new Button
                    {
                        Style = catStyle,
                        Content = row,
                        ToolTip = jumpTip
                    };
                    var jumpTarget = firstInCat;
                    hdrBtn.Click += (_, _) => JumpToSettingCard(jumpTarget);

                    _searchCatHdrs.Add((hdrBtn, titleTb, p));
                    SearchStack.Children.Add(hdrBtn);

                    grp = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
                    _searchGroups.Add(grp);
                    SearchStack.Children.Add(grp);
                }

                if (slot.Card.Parent is Panel oldP)
                    oldP.Children.Remove(slot.Card);
                ClearCardHighlight(slot.Card);
                grp.Children.Add(slot.Card);
            }
        }

        TxtSearchEmpty.Visibility = _lastMatches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SmoothScroll.Stop(ViewSearch);
        ViewSearch.ScrollToVerticalOffset(0);

        if (IsLoaded && App.Inst.Config.AnimUi && _lastMatches.Count > 0 && _lastMatches.Count <= 5)
        {
            foreach (var slot in _lastMatches)
                PulseCardHighlight(slot.Card, durationMs: 580);
        }
    }

    private void EnterSearchView(bool animate)
    {
        if (_inSearchView) return;
        _inSearchView = true;
        int tok = ++_animTok;

        _suppressNavCheck = true;
        foreach (var rb in _navs)
            rb.IsChecked = false;
        _suppressNavCheck = false;

        for (int i = 0; i < _views.Length; i++)
            ResetView(_views[i], visible: false);

        if (!animate)
        {
            NavPill.BeginAnimation(OpacityProperty, null);
            NavPill.Opacity = 0.0;
            ResetView(ViewSearch, visible: true);
            return;
        }

        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(340);

        NavPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });

        Panel.SetZIndex(ViewSearch, 1);
        ViewSearch.IsHitTestVisible = true;
        ViewSearch.Visibility = Visibility.Visible;
        ViewSearch.BeginAnimation(OpacityProperty, null);
        ViewSearch.Opacity = 0.28;
        ViewSearch.RenderTransformOrigin = new Point(0.5, 0.5);

        var sc = new ScaleTransform(0.98, 0.98);
        var tr = new TranslateTransform(0.0, 20.0);
        var tg = new TransformGroup();
        tg.Children.Add(sc);
        tg.Children.Add(tr);
        ViewSearch.RenderTransform = tg;

        sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.98, 1.0, dur) { EasingFunction = ease });
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.98, 1.0, dur) { EasingFunction = ease });
        var floatIn = new DoubleAnimation(20.0, 0.0, dur) { EasingFunction = ease };
        floatIn.Completed += (_, _) =>
        {
            if (_animTok == tok && _inSearchView)
                ResetView(ViewSearch, visible: true);
        };
        tr.BeginAnimation(TranslateTransform.YProperty, floatIn);
        ViewSearch.BeginAnimation(OpacityProperty, new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
    }

    private void ExitSearchView(bool animate)
    {
        if (!_inSearchView) return;
        _inSearchView = false;
        _lastMatches.Clear();
        RestoreAllCardsHome();

        _suppressNavCheck = true;
        _navs[_curIdx].IsChecked = true;
        _suppressNavCheck = false;

        SwitchPage(_curIdx, animate, forceFromSearch: true);
    }

    private void DetachSearchGroups()
    {
        foreach (var g in _searchGroups)
            g.Children.Clear();
        _searchGroups.Clear();
        _searchCatHdrs.Clear();
        SearchStack.Children.Clear();
    }

    private void RestoreAllCardsHome()
    {
        DetachSearchGroups();
        foreach (var slot in _cardSlots)
        {
            ClearCardHighlight(slot.Card);
            if (ReferenceEquals(slot.Card.Parent, slot.HomePanel))
                continue;
            if (slot.Card.Parent is Panel other)
                other.Children.Remove(slot.Card);

            int insertAt = Math.Min(slot.HomeIndex, slot.HomePanel.Children.Count);
            slot.HomePanel.Children.Insert(insertAt, slot.Card);
        }
    }

    private void JumpToSettingCard(CardSlot target)
    {
        bool animate = IsLoaded && App.Inst.Config.AnimUi;

        if (_navs[target.PageIdx].IsChecked != true)
        {
            _navs[target.PageIdx].IsChecked = true;
        }
        else
        {
            CloseSearchBeforeNav();
            SwitchPage(target.PageIdx, animate, forceFromSearch: true);
        }

        Focus();

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var sv = _views[target.PageIdx];
            sv.UpdateLayout();
            if (sv.Content is FrameworkElement content && target.Card.IsDescendantOf(content))
            {
                Point rel = target.Card.TranslatePoint(new Point(0, 0), content);
                double desired = Math.Max(0.0, rel.Y - Math.Max(24.0, (sv.ViewportHeight - target.Card.ActualHeight) * 0.32));
                SmoothScroll.ScrollTo(sv, desired, animate);
            }

            if (animate)
                PulseCardHighlight(target.Card, durationMs: 1050);
        }));
    }

    private void PulseCardHighlight(Border card, int durationMs)
    {
        Color acc = TryFindResource("AccentFillColorDefaultBrush") is SolidColorBrush ab
            ? ab.Color
            : Color.FromRgb(76, 194, 255);
        Color baseCol = TryFindResource("CardStrokeColorDefaultBrush") is SolidColorBrush bb
            ? bb.Color
            : Color.FromArgb(24, 255, 255, 255);

        int tok = _hlToks.TryGetValue(card, out int prev) ? prev + 1 : 1;
        _hlToks[card] = tok;

        var liveBrush = new SolidColorBrush(acc);
        card.BorderBrush = liveBrush;

        var anim = new ColorAnimation(acc, baseCol, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = Md3DecelEase.Shared
        };
        anim.Completed += (_, _) =>
        {
            if (_hlToks.TryGetValue(card, out int cur) && cur == tok)
                card.ClearValue(Border.BorderBrushProperty);
        };
        liveBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }

    private void ClearCardHighlight(Border card)
    {
        if (_hlToks.TryGetValue(card, out int prev))
            _hlToks[card] = prev + 1;
        card.ClearValue(Border.BorderBrushProperty);
    }

    private string BuildSlotHaystack(CardSlot slot)
    {
        var sb = new StringBuilder(256);
        sb.Append(_navTexts[slot.PageIdx].Text).Append(' ');
        sb.Append(slot.ExtraKeywords).Append(' ');
        CollectElementText(slot.Card, sb);
        return sb.ToString();
    }

    private static void CollectElementText(DependencyObject node, StringBuilder sb)
    {
        switch (node)
        {
            case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                sb.Append(tb.Text).Append(' ');
                return;
            case ComboBox cb:
                foreach (var it in cb.Items)
                {
                    if (it is ComboBoxItem cbi && cbi.Content is string cs && !string.IsNullOrWhiteSpace(cs))
                        sb.Append(cs).Append(' ');
                    else if (it is string s && !string.IsNullOrWhiteSpace(s))
                        sb.Append(s).Append(' ');
                }
                return;
            case ContentControl cc when cc.Content is string str && !string.IsNullOrWhiteSpace(str):
                sb.Append(str).Append(' ');
                return;
        }

        if (node is Panel pnl)
        {
            foreach (UIElement ch in pnl.Children)
                CollectElementText(ch, sb);
        }
        else if (node is Decorator dec && dec.Child != null)
        {
            CollectElementText(dec.Child, sb);
        }
        else if (node is ContentControl contentCtrl && contentCtrl.Content is DependencyObject dObj)
        {
            CollectElementText(dObj, sb);
        }
    }
}
