using System;

using ScreenSlop.Config;

namespace ScreenSlop.UI.Settings;

public partial class CapturePage : SettingsPage
{
	public CapturePage() => InitializeComponent();

	internal void ApplyLang()
	{
		HdrCapture.Text = Locale.Text("截屏", "Capture");
		TxtBtnRegion.Text = Locale.Text("区域截屏", "Region");
		TxtBtnFull.Text = Locale.Text("截取全屏", "Fullscreen");
		TxtBtnActive.Text = Locale.Text("当前窗口", "Active Window");
		LblDelay.Text = Locale.Text("面板触发截屏延迟", "Panel Capture Delay");
		ItmDelay0.Content = Locale.Text("无延迟", "No delay");
		ItmDelay3.Content = Locale.Text("3 秒", "3 seconds");
		ItmDelay5.Content = Locale.Text("5 秒", "5 seconds");
		LblFullScope.Text = Locale.Text("全屏截屏覆盖范围", "Fullscreen Scope");
		ItmScopeCur.Content = Locale.Text("鼠标所在显示器", "Cursor monitor");
		ItmScopeAll.Content = Locale.Text("全部显示器画面", "All monitors");
		LblExcludeSelf.Text = Locale.Text("使软件界面在截屏中不可见", "Hide App UI from Captures");
		LblCapCursor.Text = Locale.Text("捕获鼠标指针", "Capture Mouse Cursor");
	}

	internal void Init(AppConfig c)
	{
		CmbDelay.SelectedIndex = c.DelaySec switch { 3 => 1, 5 => 2, _ => 0 };
		CmbFullScope.SelectedIndex = c.FullAllMonitors ? 1 : 0;
		SwExcludeSelf.IsChecked = c.ExcludeSelf;
		SwCapCursor.IsChecked = c.CaptureCursor;

		BtnRegion.Click += (_, _) => _ = App.Inst.TriggerCaptureAsync(0, fromPanel: true);
		BtnFull.Click += (_, _) => _ = App.Inst.TriggerCaptureAsync(1, fromPanel: true);
		BtnActive.Click += (_, _) => _ = App.Inst.TriggerCaptureAsync(2, fromPanel: true);

		CmbDelay.SelectionChanged += (_, _) => SaveUi(c => c.DelaySec = CmbDelay.SelectedIndex switch { 1 => 3, 2 => 5, _ => 0 });
		CmbFullScope.SelectionChanged += (_, _) => SaveUi(c => c.FullAllMonitors = CmbFullScope.SelectedIndex == 1);
		SwExcludeSelf.Click += (_, _) => SaveUi(c =>
		{
			c.ExcludeSelf = SwExcludeSelf.IsChecked == true;
			App.Inst.ApplyCaptureExclusion();
		});
		SwCapCursor.Click += (_, _) => SaveUi(c => c.CaptureCursor = SwCapCursor.IsChecked == true);
	}
}
