using System;
using System.IO;
using System.Text.Json;

namespace ScreenSlop.Config;

public sealed partial class AppConfig
{
	public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config.json");
	private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
	private readonly object _saveLock = new();
	private bool _preserveOriginal;
	internal bool StorageError { get; private set; }

	public static AppConfig Load()
	{
		string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
			"ScreenSlop", "config.json");
		bool local = File.Exists(FilePath);
		string source = local ? FilePath : legacy;
		var c = new AppConfig();
		try
		{
			if (File.Exists(source))
				c = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(source), JsonOpts) ?? throw new JsonException();
		}
		catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
		{
			// Keep an unreadable local file until a replacement can be saved with a backup.
			c._preserveOriginal = local;
			c.StorageError = true;
			return c;
		}

		bool dirty = c.ClampPreviewSizes(out _);
		c.StickerBorderSize = Math.Clamp(c.StickerBorderSize, 0, 16);
		c.SfxShutterVol = Math.Clamp(c.SfxShutterVol, 0, 100);
		c.SfxDoneVol = Math.Clamp(c.SfxDoneVol, 0, 100);
		int hdr = c.ImgFormat == 3 ? Math.Clamp(c.HdrMode, 0, 1) : 0;
		dirty |= hdr != c.HdrMode;
		c.HdrMode = hdr;
		if (!local || dirty) c.Save();
		return c;
	}

	public void Save()
	{
		lock (_saveLock)
		{
			string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOpts));
				if (_preserveOriginal && File.Exists(FilePath))
					File.Replace(temp, FilePath, FilePath + "." + DateTime.UtcNow.Ticks + ".bak");
				else
					File.Move(temp, FilePath, overwrite: true);
				_preserveOriginal = StorageError = false;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				if (!StorageError && App.TryInst is { } app)
					app.Dispatcher.InvokeAsync(() => app.NotifyUser(StorageErrorText));
				StorageError = true;
				try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
			}
		}
	}

	internal static string StorageErrorText => Locale.Text(
		"无法读写程序目录里的 config.json。请检查文件和目录权限。",
		"Can't read or write config.json. Check the file and folder permissions.");
}
