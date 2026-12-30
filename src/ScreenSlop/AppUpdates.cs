using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;

using ScreenSlop.Capture;
using ScreenSlop.Config;
using ScreenSlop.UI;
using ScreenSlop.Updates;

namespace ScreenSlop;

public partial class App
{
	private enum UpdateState { Idle, Checking, Current, NotPublished, Available, Downloading, Busy, Failed, Invalid }

	private readonly DispatcherTimer _updateTimer = new();
	private CancellationTokenSource? _updateRequest;
	private UpdatePackage? _release;
	private UpdateState _updateState;
	private int _percent;
	internal bool UpdateOfferPending { get; private set; }
	private string? _offeredVersion;

	internal static bool Installed { get; } = string.Equals(
		Registry.GetValue(@"HKEY_CURRENT_USER\Software\ScreenSlop", "InstallDir", null) as string,
		Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase);

	private bool CaptureBusy => _spawning || TopOverlay != null || Exporter.HasPendingJobs ||
		ShotToastWin.HasActiveItems || ScrollEditWin.HasOpenWindows || StickerWin.HasStickers;

	internal bool Checking => _updateState == UpdateState.Checking;
	internal string UpdateAction => _updateState == UpdateState.Downloading
		? Locale.Text("取消", "Cancel")
		: _release != null ? Locale.Text("立即更新", "Update now") : Locale.Text("检查更新", "Check for updates");

	internal string UpdateStatus => _updateState switch
	{
		UpdateState.Checking => Locale.Text("正在检查更新…", "Checking for updates…"),
		UpdateState.Current => Locale.Text("已是最新版本", "You're up to date."),
		UpdateState.NotPublished => Locale.Text("暂未发布更新信息", "No update information has been published yet."),
		UpdateState.Available => Locale.Text($"发现新版本 {_release?.Version}", $"Version {_release?.Version} is available."),
		UpdateState.Downloading => Locale.Text($"正在下载 {_percent}%", $"Downloading {_percent}%"),
		UpdateState.Busy => Locale.Text("请先结束截图、保存任务并关闭预览和贴纸，再重试。", "Finish captures and close previews, editors and stickers before retrying."),
		UpdateState.Invalid => Locale.Text("更新包校验失败，已停止安装。", "Update verification failed. Installation stopped."),
		UpdateState.Failed => Locale.Text("更新失败，请检查网络和目录权限后重试。", "Update failed. Check your connection and folder permissions, then try again."),
		_ => Installed ? Locale.Text("安装版", "Installed") : Locale.Text("便携版", "Portable")
	};

	private void UpdateUi(UpdateState state)
	{
		_updateState = state;
		MainWin?.GeneralSettings.RefreshUpdates();
	}

	internal void ScheduleUpdates()
	{
		_updateTimer.Stop();
		UpdateOfferPending = false;
		if (!Config.CheckForUpdates) return;
		_updateTimer.Interval = TimeSpan.FromSeconds(20);
		_updateTimer.Start();
	}

	private async void OnUpdateTimer(object? sender, EventArgs e)
	{
		_updateTimer.Interval = TimeSpan.FromHours(24);
		if (_updateRequest == null && Config.CheckForUpdates && !Exiting)
			await CheckUpdatesAsync(automatic: true);
	}

	internal async Task UpdateClickedAsync()
	{
		if (_updateState == UpdateState.Downloading)
		{
			_updateRequest?.Cancel();
			return;
		}
		if (_updateRequest != null) return;
		if (_release == null) await CheckUpdatesAsync(automatic: false);
		else await OfferUpdateAsync();
	}

	private async Task CheckUpdatesAsync(bool automatic)
	{
		using var request = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		_updateRequest = request;
		UpdateUi(UpdateState.Checking);
		try
		{
			_release = await UpdatePackage.CheckAsync(request.Token);
			UpdateUi(_release == null ? UpdateState.Current : UpdateState.Available);
		}
		catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
		{
			UpdateUi(UpdateState.NotPublished);
			return;
		}
		catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or
			System.Text.Json.JsonException or InvalidDataException or FormatException)
		{
			UpdateUi(UpdateState.Failed);
			return;
		}
		finally { _updateRequest = null; }

		if (Exiting || _release == null) return;
		if (automatic)
		{
			if (!Config.CheckForUpdates || _offeredVersion == _release.Version) return;
			UpdateOfferPending = true;
			if (MainWin?.IsActive != true || CaptureBusy || MainWin.DialogHost.IsVisible)
			{
				NotifyUser(UpdateStatus);
				return;
			}
		}
		await OfferUpdateAsync();
	}

	internal void OfferOnActivate()
	{
		if (UpdateOfferPending && !CaptureBusy && MainWin is { IsActive: true } && !MainWin.DialogHost.IsVisible)
			_ = OfferUpdateAsync();
	}

	private async Task OfferUpdateAsync()
	{
		if (_release is not { } release || MainWin is not { IsActive: true } window ||
			_updateRequest != null || window.DialogHost.IsVisible) return;
		if (CaptureBusy) { UpdateUi(UpdateState.Busy); return; }
		UpdateOfferPending = false;
		_offeredVersion = release.Version;
		bool accepted = await window.ConfirmAsync(
			Locale.Text($"更新到 ScreenSlop {release.Version}？", $"Update to ScreenSlop {release.Version}?"),
			Locale.Text("下载完成后将自动重启 ScreenSlop。", "ScreenSlop will restart after the download."),
			Locale.Text("下载并更新", "Download and update"));
		if (!accepted || Exiting || MainWin != window) return;
		window.ShowUpdateProgress();
		if (CaptureBusy) { UpdateUi(UpdateState.Busy); return; }

		using var request = new CancellationTokenSource(TimeSpan.FromMinutes(10));
		_updateRequest = request;
		_percent = 0;
		UpdateUi(UpdateState.Downloading);
		string? file = null;
		try
		{
			var progress = new Progress<int>(value =>
			{
				if (_updateRequest != request) return;
				_percent = value;
				UpdateUi(UpdateState.Downloading);
			});
			file = await release.DownloadAsync(progress, request.Token);
			if (!await release.InstallAsync(file, !Installed, () => !Exiting && !CaptureBusy, request.Token))
			{
				UpdateUi(UpdateState.Busy);
				return;
			}
			file = null;
			RealExit();
		}
		catch (OperationCanceledException)
		{
			UpdateUi(request.IsCancellationRequested && _percent < 100 ? UpdateState.Available : UpdateState.Failed);
		}
		catch (InvalidDataException)
		{
			_release = null;
			UpdateUi(UpdateState.Invalid);
		}
		catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
		{
			_release = null;
			UpdateUi(UpdateState.Failed);
		}
		finally
		{
			_updateRequest = null;
			if (file != null) UpdatePackage.Discard(file);
		}
	}
}
