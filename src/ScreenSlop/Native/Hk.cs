using System;
using System.Collections.Generic;

namespace ScreenSlop;

public sealed class Bind
{
    public uint Mods { get; set; }
    public uint Vk { get; set; }

    public bool Valid => Vk != 0;

    public string Label()
    {
        if (Vk == 0) return L.S("未设置", "None");
        var p = new List<string>(4);
        if ((Mods & Win32.MOD_CONTROL) != 0) p.Add("Ctrl");
        if ((Mods & Win32.MOD_ALT) != 0) p.Add("Alt");
        if ((Mods & Win32.MOD_SHIFT) != 0) p.Add("Shift");
        if ((Mods & Win32.MOD_WIN) != 0) p.Add("Win");
        p.Add(VkName(Vk));
        return string.Join(" + ", p);
    }

    public static string VkName(uint vk) => vk switch
    {
        0x2C => "PrintScreen",
        0x13 => "Pause",
        0x2D => "Insert",
        0x2E => "Delete",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x20 => "Space",
        0xC0 => "`",
        0xBD => "-",
        0xBB => "=",
        0xDB => "[",
        0xDD => "]",
        0xDC => "\\",
        0xBA => ";",
        0xDE => "'",
        0xBC => ",",
        0xBE => ".",
        0xBF => "/",
        >= 0x70 and <= 0x87 => $"F{vk - 0x70 + 1}",
        >= 0x30 and <= 0x39 => ((char) vk).ToString(),
        >= 0x41 and <= 0x5A => ((char) vk).ToString(),
        >= 0x60 and <= 0x69 => $"Num{vk - 0x60}",
        _ => $"VK_{vk:X2}"
    };

    public static bool TryFromVk(uint vk, out Bind b)
    {
        b = new Bind();
        if (vk is 0 or 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5)
            return false; // pure modifier keys, nice try

        uint m = 0;
        if ((Win32.GetAsyncKeyState(0x11) & 0x8000) != 0) m |= Win32.MOD_CONTROL;
        if ((Win32.GetAsyncKeyState(0x12) & 0x8000) != 0) m |= Win32.MOD_ALT;
        if ((Win32.GetAsyncKeyState(0x10) & 0x8000) != 0) m |= Win32.MOD_SHIFT;
        if (((Win32.GetAsyncKeyState(0x5B) | Win32.GetAsyncKeyState(0x5C)) & 0x8000) != 0) m |= Win32.MOD_WIN;

        b = new Bind { Mods = m, Vk = vk };
        return true;
    }
}

public static class Hk
{
    public const int ID_REGION = 9001;
    public const int ID_FULL = 9002;
    public const int ID_ACTIVE = 9003;

    public static (bool RegionOk, bool FullOk, bool ActiveOk) ApplyAll(IntPtr hwnd, Cfg cfg)
    {
        UnbindAll(hwnd);
        if (hwnd == IntPtr.Zero) return (false, false, false);

        bool rOk = Reg(hwnd, ID_REGION, cfg.HkRegion);
        bool fOk = !Same(cfg.HkFull, cfg.HkRegion) && Reg(hwnd, ID_FULL, cfg.HkFull);
        bool aOk = !Same(cfg.HkActive, cfg.HkRegion) && !Same(cfg.HkActive, cfg.HkFull) && Reg(hwnd, ID_ACTIVE, cfg.HkActive);
        return (rOk, fOk, aOk);
    }

    public static void UnbindAll(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        Win32.UnregisterHotKey(hwnd, ID_REGION);
        Win32.UnregisterHotKey(hwnd, ID_FULL);
        Win32.UnregisterHotKey(hwnd, ID_ACTIVE);
    }

    private static bool Same(Bind a, Bind b) => a.Valid && b.Valid && a.Mods == b.Mods && a.Vk == b.Vk;

    private static bool Reg(IntPtr hwnd, int id, Bind b)
    {
        if (!b.Valid) return true;
        return Win32.RegisterHotKey(hwnd, id, b.Mods | Win32.MOD_NOREPEAT, b.Vk);
    }
}
