using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

using ScreenSlop.Config;
using ScreenSlop.Native;
using ScreenSlop.UI;

namespace ScreenSlop.UI.Settings;

public partial class OutputPage : SettingsPage
{
	private static readonly int[] QualitySnaps = [1, 10, 20, 30, 40, 50, 60, 70, 75, 80, 85, 90, 95, 100];
	private bool _syncingFormat;
	private bool _syncingQuality;
	private bool _syncingSfx;
	private VarFlyout _varFlyout = null!;

	public OutputPage() => InitializeComponent();

	internal void ApplyLang()
	{
		HdrOutput.Text = Locale.Text("输出与保存", "Output & Save");
		LblEdit.Text = Locale.Text("框选后进入原地标注", "Annotate After Selection");
		LblAutoCopy.Text = Locale.Text("完成或直接输出时复制到剪贴板", "Copy to Clipboard on Finish");
		LblAutoSave.Text = Locale.Text("完成或直接输出时自动保存到默认目录", "Auto-Save to Default Folder on Finish");
		LblImgFormat.Text = Locale.Text("输出图片格式", "Image Format");
		LblImgQuality.Text = Locale.Text("图片压缩质量", "Image Quality");
		SubImgQuality.Text = Locale.Text("设为 100 时自动启用真无损模式", "Set to 100 for true lossless mode");
		LblSaveSection.Text = Locale.Text("保存目录与命名规则", "Save Folder & Naming");
		LblSaveDir.Text = Locale.Text("保存目录", "Save Folder");
		BtnPickDir.Content = Locale.Text("浏览...", "Browse...");
		LblSubDirPat.Text = Locale.Text("子文件夹模式", "Subfolder Pattern");
		LblFileNamePat.Text = Locale.Text("文件名模式", "File Name Pattern");
		string varTip = Locale.Text("插入命名参数", "Insert naming variable");
		BtnVarSubDir.ToolTip = varTip;
		BtnVarFileName.ToolTip = varTip;
		BtnOpenDir.Content = Locale.Text("打开...", "Open...");
		BtnOpenDir.ToolTip = Locale.Text("在资源管理器中打开输出目录", "Open output folder in File Explorer");

		LblSfxShutter.Text = Locale.Text("截屏触发音效（快门）", "Capture Shutter Sound");
		LblSfxDone.Text = Locale.Text("截屏完成输出音效", "Output Complete Sound");
		LblShutterVol.Text = LblDoneVol.Text = Locale.Text("音效音量", "Sound Volume");
		BtnPlayShutter.ToolTip = BtnPlayDone.ToolTip = Locale.Text("试听", "Preview");
		BtnPickShutter.ToolTip = BtnPickDone.ToolTip = Locale.Text("选择外部音频文件...", "Browse audio file...");

		LblNotify.Text = Locale.Text("快速保存或直接截屏完成后发送通知", "Show Notification on Save or Direct Capture");

		RefreshPathPreview();
	}

	internal void Init(AppConfig c)
	{
		SwEdit.IsChecked = c.EditAfterSelect;
		SwAutoCopy.IsChecked = c.AutoCopy;
		SwAutoSave.IsChecked = c.AutoSave;
		CmbImgFormat.SelectedIndex = Math.Clamp(c.ImgFormat, 0, 4);
		SyncImgFormatSubUi();
		TxtSaveDir.Text = c.SaveDir;
		TxtSubDirPat.Text = c.SubDirPattern;
		TxtFileNamePat.Text = c.FileNamePattern;
		SwNotify.IsChecked = c.NotifyOnSave;
		PopulateSfxCombo(CmbSfxShutter, c.SfxShutter);
		PopulateSfxCombo(CmbSfxDone, c.SfxDone);
		AnnotUi.SyncPair(SldShutterVol, TxtShutterVol, c.SfxShutterVol);
		AnnotUi.SyncPair(SldDoneVol, TxtDoneVol, c.SfxDoneVol);
		Owner.SetSectionOpen(PnlShutterVol, !string.IsNullOrWhiteSpace(c.SfxShutter), animate: false);
		Owner.SetSectionOpen(PnlDoneVol, !string.IsNullOrWhiteSpace(c.SfxDone), animate: false);

		_varFlyout = new VarFlyout(Owner);
		WireEvents();
	}

	internal void HideVariables() => _varFlyout.Hide(animate: false);

	internal void SyncImgFormatFromConfig()
	{
		_syncingFormat = true;
		CmbImgFormat.SelectedIndex = Math.Clamp(App.Inst.Config.ImgFormat, 0, 4);
		_syncingFormat = false;
		SyncImgFormatSubUi();
		RefreshPathPreview();
	}

	private void WireEvents()
	{
		SwEdit.Click += (_, _) => SaveUi(c => c.EditAfterSelect = SwEdit.IsChecked == true);
		SwAutoCopy.Click += (_, _) => SaveUi(c => c.AutoCopy = SwAutoCopy.IsChecked == true);
		SwAutoSave.Click += (_, _) => SaveUi(c => c.AutoSave = SwAutoSave.IsChecked == true);

		CmbImgFormat.SelectionChanged += (_, _) =>
		{
			if (_syncingFormat) return;
			int fmt = Math.Clamp(CmbImgFormat.SelectedIndex, 0, 4);
			bool revertHdr = fmt != 3 && App.Inst.Config.HdrMode != 0;
			SaveUi(c =>
			{
				c.ImgFormat = fmt;
				if (fmt != 3) c.HdrMode = 0;
			});
			if (revertHdr)
				Owner.SyncHdrModeFromConfig();
			SyncImgFormatSubUi();
			RefreshPathPreview();
		};

		SldImgQuality.ValueChanged += (_, e) =>
		{
			if (_syncingQuality) return;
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

		CmbSfxShutter.SelectionChanged += (_, _) =>
		{
			if (_syncingSfx || CmbSfxShutter.SelectedItem is not ComboBoxItem it) return;
			string spec = it.Tag as string ?? "";
			SaveUi(c => c.SfxShutter = spec);
			Owner.SetSectionOpen(PnlShutterVol, !string.IsNullOrWhiteSpace(spec), animate: true);
			Sfx.SyncActiveSpecs(App.Inst.Config.SfxShutter, App.Inst.Config.SfxDone);
			Sfx.Play(spec, App.Inst.Config.SfxShutterVol);
			App.Inst.NotifyActivity();
		};

		CmbSfxDone.SelectionChanged += (_, _) =>
		{
			if (_syncingSfx || CmbSfxDone.SelectedItem is not ComboBoxItem it) return;
			string spec = it.Tag as string ?? "";
			SaveUi(c => c.SfxDone = spec);
			Owner.SetSectionOpen(PnlDoneVol, !string.IsNullOrWhiteSpace(spec), animate: true);
			Sfx.SyncActiveSpecs(App.Inst.Config.SfxShutter, App.Inst.Config.SfxDone);
			Sfx.Play(spec, App.Inst.Config.SfxDoneVol);
			App.Inst.NotifyActivity();
		};

		AnnotUi.WireSnapPair(SldShutterVol, TxtShutterVol, [0, 25, 50, 75, 100], 2.0, 0, 100,
			() => App.Inst.Config.SfxShutterVol, v => SaveUi(c => c.SfxShutterVol = v), liveText: false);
		SldShutterVol.PreviewMouseLeftButtonUp += (_, _) => Sfx.Play(App.Inst.Config.SfxShutter, App.Inst.Config.SfxShutterVol);

		AnnotUi.WireSnapPair(SldDoneVol, TxtDoneVol, [0, 25, 50, 75, 100], 2.0, 0, 100,
			() => App.Inst.Config.SfxDoneVol, v => SaveUi(c => c.SfxDoneVol = v), liveText: false);
		SldDoneVol.PreviewMouseLeftButtonUp += (_, _) => Sfx.Play(App.Inst.Config.SfxDone, App.Inst.Config.SfxDoneVol);

		BtnPlayShutter.Click += (_, _) => Sfx.Play(App.Inst.Config.SfxShutter, App.Inst.Config.SfxShutterVol);
		BtnPlayDone.Click += (_, _) => Sfx.Play(App.Inst.Config.SfxDone, App.Inst.Config.SfxDoneVol);

		BtnPickShutter.Click += (_, _) => PickExternalAudio(isDoneSlot: false);
		BtnPickDone.Click += (_, _) => PickExternalAudio(isDoneSlot: true);

		TxtSaveDir.TextChanged += (_, _) =>
		{
			SaveUi(c => c.SaveDir = TxtSaveDir.Text.Trim());
			RefreshPathPreview();
		};

		TxtSubDirPat.TextChanged += (_, _) =>
		{
			SaveUi(c => c.SubDirPattern = TxtSubDirPat.Text);
			RefreshPathPreview();
		};

		TxtFileNamePat.TextChanged += (_, _) =>
		{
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
				Title = Locale.Text("选择默认保存目录", "Select Default Save Folder"),
				InitialDirectory = Directory.Exists(App.Inst.Config.SaveDir) ? App.Inst.Config.SaveDir : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
			};
			if (dlg.ShowDialog(Owner) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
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

		Owner.SetNestedSections(PnlImgQuality, showQuality, WrapSubImgQuality, showLosslessHint);
	}

	private void CommitQualityText()
	{
		if (_syncingQuality) return;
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

	private void PickExternalAudio(bool isDoneSlot)
	{
		var dlg = new OpenFileDialog
		{
			Title = Locale.Text("选择音效文件", "Select Sound File"),
			Filter = Locale.Text(
				"音频文件 (*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac)|*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac|所有文件 (*.*)|*.*",
				"Audio Files (*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac)|*.wav;*.mp3;*.flac;*.m4a;*.wma;*.aac|All Files (*.*)|*.*")
		};
		if (dlg.ShowDialog(Owner) != true || string.IsNullOrWhiteSpace(dlg.FileName))
			return;

		string path = dlg.FileName;
		_syncingSfx = true;
		if (isDoneSlot)
		{
			App.Inst.Config.SfxDone = path;
			PopulateSfxCombo(CmbSfxDone, path);
			Owner.SetSectionOpen(PnlDoneVol, true, animate: true);
		}
		else
		{
			App.Inst.Config.SfxShutter = path;
			PopulateSfxCombo(CmbSfxShutter, path);
			Owner.SetSectionOpen(PnlShutterVol, true, animate: true);
		}
		App.Inst.Config.Save();
		_syncingSfx = false;

		Sfx.SyncActiveSpecs(App.Inst.Config.SfxShutter, App.Inst.Config.SfxDone);
		Sfx.ReloadAndPlayExternal(path, isDoneSlot ? App.Inst.Config.SfxDoneVol : App.Inst.Config.SfxShutterVol);
		App.Inst.NotifyActivity();
	}
}
