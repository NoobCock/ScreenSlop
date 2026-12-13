using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ScreenSlop;

internal sealed class Tray : IDisposable
{
    private const uint TRAY_ID = 1;
    private readonly IntPtr _hwnd;
    public IntPtr IconHandle { get; private set; }
    public BitmapSource IconImage { get; }
    private bool _added;

    public Tray(IntPtr hwnd)
    {
        _hwnd = hwnd;
        EnableWin11DarkMenus(App.Inst.Config.Theme);
        IconHandle = BuildAppHIcon();
        IconImage = Imaging.CreateBitmapSourceFromHIcon(IconHandle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        IconImage.Freeze();

        var nid = new Win32.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<Win32.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TRAY_ID,
            uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP,
            uCallbackMessage = Win32.WM_TRAY,
            hIcon = IconHandle,
            szTip = "ScreenSlop",
            szInfo = "",
            szInfoTitle = ""
        };
        _added = Win32.Shell_NotifyIcon(Win32.NIM_ADD, ref nid);
    }

    public static void EnableWin11DarkMenus(int theme)
    {
        try
        {
            int mode = theme switch { 1 => 3, 2 => 2, _ => 1 };
            Win32.SetPreferredAppMode(mode);
            Win32.FlushMenuThemes();
        }
        catch { }
    }

    public void HandleTrayMsg(IntPtr lParam)
    {
        int ev = (int) (lParam.ToInt64() & 0xFFFF);
        if (ev == Win32.WM_LBUTTONUP)
            App.Inst.ShowMain();
        else if (ev is Win32.WM_RBUTTONUP or Win32.WM_CONTEXTMENU)
            ShowPopup();
    }

    private void ShowPopup()
    {
        IntPtr menu = Win32.CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            var c = App.Inst.Config;
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr) 1, MenuLabel(L.S("区域 / 窗口截屏", "Region / Window Capture"), c.HkRegion));
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr) 2, MenuLabel(L.S("直接截取全屏", "Fullscreen Capture"), c.HkFull));
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr) 3, MenuLabel(L.S("截取当前窗口", "Active Window Capture"), c.HkActive));
            Win32.AppendMenu(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr) 4, L.S("打开主窗口", "Open ScreenSlop"));
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr) 5, L.S("退出", "Exit"));

            Win32.GetCursorPos(out var pt);
            Win32.SetForegroundWindow(_hwnd);
            int cmd = Win32.TrackPopupMenuEx(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON | Win32.TPM_BOTTOMALIGN, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            Win32.PostMessage(_hwnd, Win32.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case 1: _ = App.Inst.TriggerCaptureAsync(0, fromPanel: false); break;
                case 2: _ = App.Inst.TriggerCaptureAsync(1, fromPanel: false); break;
                case 3: _ = App.Inst.TriggerCaptureAsync(2, fromPanel: false); break;
                case 4: App.Inst.ShowMain(); break;
                case 5: App.Inst.RealExit(); break;
            }
        }
        finally
        {
            Win32.DestroyMenu(menu);
        }
    }

    private static string MenuLabel(string title, Bind b)
        => b.Valid ? $"{title}\t{b.Label()}" : title;

    public void Notify(string text)
    {
        if (!_added) return;
        var nid = new Win32.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<Win32.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TRAY_ID,
            uFlags = Win32.NIF_INFO,
            szTip = "ScreenSlop",
            szInfoTitle = "ScreenSlop",
            szInfo = text,
            dwInfoFlags = 0x00000020
        };
        Win32.Shell_NotifyIcon(Win32.NIM_MODIFY, ref nid);
    }

    private static unsafe IntPtr BuildAppHIcon()
    {
        const int sz = 32;
        var bmi = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint) sizeof(Win32.BITMAPINFOHEADER),
                biWidth = sz,
                biHeight = -sz,
                biPlanes = 1,
                biBitCount = 32
            }
        };

        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        IntPtr hCol = Win32.CreateDIBSection(sdc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        Win32.ReleaseDC(IntPtr.Zero, sdc);

        uint* p = (uint*) bits;
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                double dx = Math.Max(0, Math.Max(8 - x, x - 23));
                double dy = Math.Max(0, Math.Max(8 - y, y - 23));
                if (x < 2 || x > 29 || y < 2 || y > 29 || double.Hypot(dx, dy) > 6.4)
                {
                    p[y * sz + x] = 0;
                    continue;
                }

                bool vBar = (x >= 9 && x <= 11 && y >= 6 && y <= 22) || (x >= 20 && x <= 22 && y >= 10 && y <= 25);
                bool hBar = (y >= 9 && y <= 11 && x >= 6 && x <= 22) || (y >= 20 && y <= 22 && x >= 10 && x <= 25);
                p[y * sz + x] = (vBar || hBar) ? 0xFFFFFFFFu : 0xFF0078D4u;
            }
        }

        IntPtr hMask = Win32.CreateBitmap(sz, sz, 1, 1, IntPtr.Zero);
        var ii = new Win32.ICONINFO { fIcon = true, hbmColor = hCol, hbmMask = hMask };
        IntPtr ico = Win32.CreateIconIndirect(ref ii);
        Win32.DeleteObject(hCol);
        Win32.DeleteObject(hMask);
        return ico;
    }

    public void Dispose()
    {
        if (_added)
        {
            var nid = new Win32.NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<Win32.NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = TRAY_ID,
                szTip = "",
                szInfo = "",
                szInfoTitle = ""
            };
            Win32.Shell_NotifyIcon(Win32.NIM_DELETE, ref nid);
            _added = false;
        }
        if (IconHandle != IntPtr.Zero)
        {
            Win32.DestroyIcon(IconHandle);
            IconHandle = IntPtr.Zero;
        }
    }
}
