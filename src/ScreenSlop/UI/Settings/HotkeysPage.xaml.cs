using System;
using System.Windows;

namespace ScreenSlop;

public partial class HotkeysPage : SettingsPage
{
    public bool IsRecordingHotkey => _recSlot != 0;
    private IntPtr _savedImc;
    private int _recSlot; // 0=none, 1=region, 2=full, 3=active
    private IntPtr Hwnd => Owner.Hwnd;

    public HotkeysPage()
    {
        InitializeComponent();

        BtnHkRegion.Click += (_, _) => BeginRec(1);
        BtnHkFull.Click += (_, _) => BeginRec(2);
        BtnHkActive.Click += (_, _) => BeginRec(3);

        BtnClrRegion.Click += (_, _) => ClearHk(1);
        BtnClrFull.Click += (_, _) => ClearHk(2);
        BtnClrActive.Click += (_, _) => ClearHk(3);

        BtnResetHk.Click += (_, _) =>
        {
            CancelRec();
            var c = App.Inst.Config;
            c.HkRegion = new Bind { Mods = Win32.MOD_CONTROL | Win32.MOD_SHIFT, Vk = 'A' };
            c.HkFull = new Bind { Mods = 0, Vk = 0x2C };
            c.HkActive = new Bind { Mods = Win32.MOD_ALT, Vk = 0x2C };
            c.Save();
            App.Inst.RefreshHotkeys();
        };
    }

    internal void ApplyLang()
    {
        HdrHotkeys.Text = L.S("快捷键", "Hotkeys");
        BtnResetHk.Content = L.S("恢复默认", "Reset Defaults");
        LblHkRegion.Text = L.S("区域 / 窗口截屏", "Region / Window Capture");
        LblHkFull.Text = L.S("直接截取全屏", "Fullscreen Capture");
        LblHkActive.Text = L.S("截取当前活动窗口", "Active Window Capture");

        string errTxt = L.S("已被占用", "In use");
        string errTip = L.S("该快捷键已被系统或其他软件占用", "Hotkey is already registered by Windows or another app");
        TxtErrRegion.Text = TxtErrFull.Text = TxtErrActive.Text = errTxt;
        BadgeErrRegion.ToolTip = BadgeErrFull.ToolTip = BadgeErrActive.ToolTip = errTip;
        BtnClrRegion.ToolTip = BtnClrFull.ToolTip = BtnClrActive.ToolTip = L.S("清除", "Clear");
        UpdateHkLabels();
    }

    private void BeginRec(int slot)
    {
        if (_recSlot == slot) { CancelRec(); return; }
        _recSlot = slot;
        Hk.UnbindAll(App.Inst.MsgHwnd);
        if (Hwnd != IntPtr.Zero)
        {
            var prev = Win32.ImmAssociateContext(Hwnd, IntPtr.Zero);
            if (prev != IntPtr.Zero) _savedImc = prev;
        }
        UpdateHkLabels();
    }

    internal void CancelRec()
    {
        if (_recSlot == 0) return;
        _recSlot = 0;
        if (Hwnd != IntPtr.Zero && _savedImc != IntPtr.Zero)
            Win32.ImmAssociateContext(Hwnd, _savedImc);
        App.Inst.RefreshHotkeys();
    }

    private void ClearHk(int slot)
    {
        _recSlot = 0;
        var c = App.Inst.Config;
        if (slot == 1) c.HkRegion = new Bind();
        else if (slot == 2) c.HkFull = new Bind();
        else if (slot == 3) c.HkActive = new Bind();
        c.Save();
        App.Inst.RefreshHotkeys();
    }

    internal void SyncHotkeyBadges()
    {
        var (rOk, fOk, aOk) = App.Inst.HkStatus;
        BadgeErrRegion.Visibility = rOk ? Visibility.Collapsed : Visibility.Visible;
        BadgeErrFull.Visibility = fOk ? Visibility.Collapsed : Visibility.Visible;
        BadgeErrActive.Visibility = aOk ? Visibility.Collapsed : Visibility.Visible;
        UpdateHkLabels();
    }

    private void UpdateHkLabels()
    {
        var c = App.Inst.Config;
        string recPrompt = L.S("请按键 (Esc 取消)...", "Press keys (Esc to cancel)...");
        BtnHkRegion.Content = _recSlot == 1 ? recPrompt : c.HkRegion.Label();
        BtnHkFull.Content = _recSlot == 2 ? recPrompt : c.HkFull.Label();
        BtnHkActive.Content = _recSlot == 3 ? recPrompt : c.HkActive.Label();
    }

    internal IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_recSlot != 0)
        {
            bool isDown = msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
            bool isSnapUp = msg is Win32.WM_KEYUP or Win32.WM_SYSKEYUP && ((uint) wParam.ToInt64() & 0xFF) == 0x2C;

            if (isDown || isSnapUp)
            {
                uint vk = (uint) wParam.ToInt64() & 0xFF;
                if (vk == 0xE5) vk = Win32.ImmGetVirtualKey(hwnd) & 0xFF;
                if (vk == 0x1B)
                {
                    CancelRec();
                    handled = true;
                    return IntPtr.Zero;
                }
                if (Bind.TryFromVk(vk, out var b))
                {
                    int slot = _recSlot;
                    _recSlot = 0;
                    if (_savedImc != IntPtr.Zero)
                        Win32.ImmAssociateContext(Hwnd, _savedImc);
                    var c = App.Inst.Config;
                    if (slot == 1) c.HkRegion = b;
                    else if (slot == 2) c.HkFull = b;
                    else if (slot == 3) c.HkActive = b;
                    c.Save();
                    App.Inst.RefreshHotkeys();
                    handled = true;
                    return IntPtr.Zero;
                }
            }
        }

        return IntPtr.Zero;
    }
}
