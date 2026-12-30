using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

using ScreenSlop.Config;
using ScreenSlop.Native;

namespace ScreenSlop.UI;

public partial class MainWindow : Window
{
	public IntPtr Hwnd { get; private set; }
	public bool IsRecordingHotkey => HotkeySettings.IsRecordingHotkey;

	private const double NavExpandedW = 188.0;
	private const double NavCollapsedW = 60.0;

	private readonly ScrollViewer[] _views;
	private readonly RadioButton[] _navs;
	private readonly TextBlock[] _navTexts;
	private bool _navCollapsed;
	private int _curIdx;
	private int _animTok;

	public MainWindow()
	{
		InitializeComponent();
		_views = [ViewCapture, ViewAnnot, ViewHotkeys, ViewOutput, ViewAppearance, ViewGeneral];
		_navs = [NavCapture, NavAnnot, NavHotkeys, NavOutput, NavAppearance, NavGeneral];
		_navTexts = [TxtNavCapture, TxtNavAnnot, TxtNavHotkeys, TxtNavOutput, TxtNavAppearance, TxtNavGeneral];

		var c = App.Inst.Config;
		CaptureSettings.Init(c);
		AnnotationSettings.Init(c);
		HotkeySettings.Init(c);
		OutputSettings.Init(c);
		AppearanceSettings.Init(c);
		GeneralSettings.Init(c);

		Loaded += (_, _) => MoveNavPill(_navs[_curIdx], animate: false);
		Activated += (_, _) => CaptureSettings.RefreshHdrVisibility(animate: true);
		Activated += (_, _) => Dispatcher.InvokeAsync(App.Inst.OfferOnActivate);
		Deactivated += (_, _) => HotkeySettings.CancelRec();
		BtnToggleNav.Click += (_, _) => ToggleNav();
		InitSearch();
		ApplyLang();
		_navCollapsed = c.NavCollapsed;
		SetNavCollapsed(_navCollapsed, animate: false);
	}

	public void SyncHotkeyBadges() => HotkeySettings.SyncHotkeyBadges();
	internal void ShowUpdateProgress()
	{
		if (!GeneralSettings.BtnUpdate.IsVisible)
		{
			if (NavGeneral.IsChecked == true) OnNavClickedMaybeSameTab(NavGeneral, new RoutedEventArgs());
			else NavGeneral.IsChecked = true;
		}
		Dispatcher.InvokeAsync(() => GeneralSettings.BtnUpdate.BringIntoView());
	}

	public void OnDisplayMetricsChanged()
	{
		AppearanceSettings.OnDisplayMetricsChanged();
		CaptureSettings.RefreshHdrVisibility(animate: true);
	}
	internal void SyncImgFormatFromConfig() => OutputSettings.SyncImgFormatFromConfig();
	internal void SyncHdrModeFromConfig() => CaptureSettings.SyncHdrModeFromConfig();
	public void SyncGestureExternalText(int gestureIdx, string path) => AppearanceSettings.SyncGestureExternalText(gestureIdx, path);
	public void OnThemeChanged() => AnnotationSettings.ApplyTheme();

	private void CancelPageInput()
	{
		HotkeySettings.CancelRec();
		OutputSettings.HideVariables();
	}

	public void ApplyLang()
	{
		TxtNavCapture.Text = Locale.Text("截屏", "Capture");
		TxtNavAnnot.Text = Locale.Text("标注与工具", "Annotations");
		TxtNavHotkeys.Text = Locale.Text("快捷键", "Hotkeys");
		TxtNavOutput.Text = Locale.Text("输出与保存", "Output & Save");
		TxtNavAppearance.Text = Locale.Text("外观", "Appearance");
		TxtNavGeneral.Text = Locale.Text("常规", "General");

		CaptureSettings.ApplyLang();
		AnnotationSettings.ApplyLang();
		HotkeySettings.ApplyLang();
		OutputSettings.ApplyLang();
		AppearanceSettings.ApplyLang();
		GeneralSettings.ApplyLang();
		ApplySearchLang();
		SyncNavTooltips();
	}

	protected override void OnSourceInitialized(EventArgs e)
	{
		base.OnSourceInitialized(e);
		if (Hwnd != IntPtr.Zero) return;
		Hwnd = new WindowInteropHelper(this).Handle;
		HwndSource.FromHwnd(Hwnd)?.AddHook(HotkeySettings.WndProc);
		Win32.SetExcludeFromCapture(Hwnd, App.Inst.Config.ExcludeSelf);
		SyncHotkeyBadges();
	}

	protected override void OnClosing(CancelEventArgs e)
	{
		_confirmation?.TrySetResult(false);
		CancelPageInput();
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

		CancelPageInput();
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
		if (nextIdx == 0)
			CaptureSettings.RefreshHdrVisibility(animate: false);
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
		Subpx.Begin(newV);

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
		if (!visible) SmoothScroll.Stop(v);
		v.BeginAnimation(OpacityProperty, null);
		v.Opacity = 1.0;
		v.RenderTransform = Transform.Identity;
		Subpx.End(v);
		v.IsHitTestVisible = visible;
		v.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
		Panel.SetZIndex(v, visible ? 1 : 0);
	}

	private void ToggleNav()
	{
		_navCollapsed = !_navCollapsed;
		var c = App.Inst.Config;
		c.NavCollapsed = _navCollapsed;
		c.Save();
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

		SmoothScroll.Stop(_inSearchView ? ViewSearch : _views[_curIdx]);
		var ease = Md3EmphasizedEase.Shared;
		// Keep layout rounding and live glyphs unchanged through the last frame.
		double startW = NavRail.Width;
		NavRail.Width = targetW;
		NavRail.BeginAnimation(WidthProperty, new DoubleAnimation(startW, targetW, TimeSpan.FromMilliseconds(340))
		{
			EasingFunction = ease,
			FillBehavior = FillBehavior.Stop
		});

		var txtAnim = collapsed
			? new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease }
			: new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { BeginTime = TimeSpan.FromMilliseconds(45), EasingFunction = ease };

		foreach (var tb in _navTexts)
			tb.BeginAnimation(OpacityProperty, txtAnim);
	}

	private void SyncNavTooltips()
	{
		BtnToggleNav.ToolTip = _navCollapsed
			? Locale.Text("展开导航栏", "Expand navigation")
			: Locale.Text("收起导航栏", "Collapse navigation");

		for (int i = 0; i < _navs.Length; i++)
			_navs[i].ToolTip = _navCollapsed ? _navTexts[i].Text : null;
	}
}
