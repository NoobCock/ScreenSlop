using System;

namespace ScreenSlop;

public partial class CapturePage : SettingsPage
{
    public CapturePage() => InitializeComponent();

    internal void ApplyLang()
    {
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
        LblExcludeSelf.Text = L.S("使软件界面在截屏中不可见", "Hide App UI from Captures");
        LblCapCursor.Text = L.S("捕获鼠标指针", "Capture Mouse Cursor");
    }

    internal void Init(Cfg c)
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
