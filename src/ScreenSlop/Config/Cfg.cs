using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace ScreenSlop;

public sealed class Cfg
{
    public Bind HkRegion { get; set; } = new() { Mods = Win32.MOD_CONTROL | Win32.MOD_SHIFT, Vk = 'A' };
    public Bind HkFull { get; set; } = new() { Mods = 0, Vk = 0x2C }; // PrintScreen
    public Bind HkActive { get; set; } = new() { Mods = Win32.MOD_ALT, Vk = 0x2C }; // Alt + PrintScreen

    public bool EditAfterSelect { get; set; } = true;
    public bool AutoCopy { get; set; } = true;
    public bool AutoSave { get; set; } = false;
    public bool FullAllMonitors { get; set; } = false;
    public bool ExcludeSelf { get; set; } = true;
    public bool CaptureCursor { get; set; } = true;
    public int DelaySec { get; set; } = 0;

    public string SaveDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenSlop");
    public string SubDirPattern { get; set; } = "";
    public string FileNamePattern { get; set; } = "ScreenSlop_%y%mo%d_%h%mi%s_%ms";
    public int AutoIncrement { get; set; } = 0;

    // 0=PNG, 1=JPG, 2=WebP, 3=AVIF, 4=BMP
    public int ImgFormat { get; set; } = 0;
    public int ImgQuality { get; set; } = 90;

    public string DefaultExt => ImgFormat switch
    {
        1 => ".jpg",
        2 => ".webp",
        3 => ".avif",
        4 => ".bmp",
        _ => ".png"
    };

    public int Theme { get; set; } = 0; // 0=System, 1=Light, 2=Dark
    public int Lang { get; set; } = 0;  // 0=System, 1=zh-CN, 2=en-US
    public bool NavCollapsed { get; set; } = false;
    public bool AnimUi { get; set; } = true;
    public bool AnimOverlay { get; set; } = true;
    public int ShotAnim { get; set; } = 0; // 0=None, 1=iOS, 2=Photo

    public const int MinPreviewPx = 120;

    // 0=BottomLeft, 1=BottomRight, 2=TopLeft, 3=TopRight, 4=BottomCenter, 5=TopCenter
    public int IosPos { get; set; } = 0;
    public int IosSize { get; set; } = 280;
    public int PhotoPos { get; set; } = 1;
    public int PhotoSize { get; set; } = 300;
    // 0=DefaultViewer, 1=BuiltInEditor, 2=ShowInFolder, 3=ExternalEditor
    public int PreviewClickAction { get; set; } = 1;
    public string ExternalEditorPath { get; set; } = "";
    public bool ExcludeShotAnim { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool AutoStart { get; set; } = false;
    public bool NotifyOnSave { get; set; } = false;

    public string SfxShutter { get; set; } = ""; // "" = None, "sharex.wav" = embedded preset, or full file path
    public string SfxDone { get; set; } = "";

    public string ColorHex { get; set; } = "#E53935";
    public int StrokeW { get; set; } = 3;
    public int FontSz { get; set; } = 18;
    public int MosaicBrush { get; set; } = 24;
    public int MosaicBlock { get; set; } = 12;
    public int MosaicKind { get; set; } = 0; // 0=Pixel, 1=Gaussian, 2=Smudge
    public bool MosaicRectMode { get; set; } = false;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScreenSlop", "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static int GetPrimaryHalfHeightPx()
    {
        IntPtr hPri = Win32.MonitorFromPoint(new Win32.POINT { X = 0, Y = 0 }, Win32.MONITOR_DEFAULTTOPRIMARY);
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        if (hPri != IntPtr.Zero && Win32.GetMonitorInfo(hPri, ref mi) && mi.rcMonitor.H > 0)
            return Math.Max(MinPreviewPx, mi.rcMonitor.H / 2);

        int cy = Win32.GetSystemMetrics(Win32.SM_CYSCREEN);
        return Math.Max(MinPreviewPx, (cy > 0 ? cy : 1080) / 2);
    }

    public bool ClampPreviewSizes(out int maxPx)
    {
        maxPx = GetPrimaryHalfHeightPx();
        int minPx = Math.Min(MinPreviewPx, maxPx);
        int ni = Math.Clamp(IosSize, minPx, maxPx);
        int np = Math.Clamp(PhotoSize, minPx, maxPx);
        if (ni == IosSize && np == PhotoSize)
            return false;
        IosSize = ni;
        PhotoSize = np;
        return true;
    }

    public static Cfg Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var c = JsonSerializer.Deserialize<Cfg>(File.ReadAllText(FilePath), JsonOpts);
                if (c != null)
                {
                    if (c.ClampPreviewSizes(out _))
                        c.Save();
                    return c;
                }
            }
        }
        catch { /* corrupted json? skill issue, reset to defaults */ }
        var fresh = new Cfg();
        fresh.ClampPreviewSizes(out _);
        return fresh;
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch { }
    }

    public void SyncAutoStart()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (k == null) return;
            if (AutoStart)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                    k.SetValue("ScreenSlop", $"\"{exe}\" --tray");
            }
            else
            {
                k.DeleteValue("ScreenSlop", false);
            }
        }
        catch { }
    }
}
