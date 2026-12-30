using ScreenSlop.Config;
using ScreenSlop.Updates;

namespace ScreenSlop.UI.Settings;

public partial class GeneralPage : SettingsPage
{
	public GeneralPage() => InitializeComponent();

	internal void ApplyLang()
	{
		HdrGeneral.Text = Locale.Text("常规", "General");
		LblStartMin.Text = Locale.Text("启动时最小化到系统托盘", "Start Minimized to System Tray");
		LblAutoStart.Text = Locale.Text("开机自动启动", "Launch at Windows Startup");
		LblCheckUpdates.Text = Locale.Text("自动检查更新", "Automatically check for updates");
		RefreshUpdates();
	}

	internal void Init(AppConfig c)
	{
		SwStartMin.IsChecked = c.StartMinimized;
		SwAutoStart.IsChecked = c.AutoStart;
		SwCheckUpdates.IsChecked = c.CheckForUpdates;
		TxtVersion.Text = $"ScreenSlop {UpdatePackage.Current}";

		BtnUpdate.Click += async (_, _) => await App.Inst.UpdateClickedAsync();
		SwCheckUpdates.Click += (_, _) =>
		{
			SaveUi(c => c.CheckForUpdates = SwCheckUpdates.IsChecked == true);
			App.Inst.ScheduleUpdates();
		};
		SwStartMin.Click += (_, _) => SaveUi(c => c.StartMinimized = SwStartMin.IsChecked == true);
		SwAutoStart.Click += (_, _) => SaveUi(c => { c.AutoStart = SwAutoStart.IsChecked == true; c.SyncAutoStart(); });
	}

	internal void RefreshUpdates()
	{
		var app = App.Inst;
		TxtUpdateStatus.Text = app.UpdateStatus;
		BtnUpdate.Content = app.UpdateAction;
		BtnUpdate.IsEnabled = !app.Checking;
	}
}
