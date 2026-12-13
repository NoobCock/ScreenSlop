using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ScreenSlop;

internal static class ScrollCap
{
    // VP8/WebP spec caps height at 16383 (14-bit) and D3D9 caps textures at 16384 — 16000 keeps every encoder & GPU happy
    public const int MaxStitchH = 16000;
    private const ulong WheelTag = 0x53534C50_57484C31UL;

    private static volatile bool _stopReq;
    private static volatile bool _swallowUpL;
    private static volatile bool _swallowUpR;
    private static IntPtr _hMouseHook;
    private static IntPtr _hKeyHook;
    private static Win32.LowLevelProc? _mouseProcDel;
    private static Win32.LowLevelProc? _keyProcDel;

    internal readonly record struct Result(byte[] Bgra, int W, int H);

    public static async Task<Result?> RunAsync(PxRect globalRc, int wheelX, int wheelY)
    {
        int w = globalRc.W, h = globalRc.H;
        if (w < 16 || h < 36) return null;

        int stride = w * 4;
        byte[] prev = new byte[h * stride];
        byte[] curr = new byte[h * stride];
        byte[] probe = new byte[h * stride];

        int capRows = Math.Min(MaxStitchH, Math.Max(h * 4, 2048));
        byte[] stitched = new byte[capRows * stride];
        int stitchedH = h;

        using var dib = new GrabDib(w, h);
        using var hud = new LiveHud(globalRc);

        // Give DWM two frames to composite clean desktop after OverlayWin cloaks
        Win32.DwmFlush();
        await Task.Delay(40);

        GrabRegion(dib, globalRc.X, globalRc.Y, w, h, prev);
        Buffer.BlockCopy(prev, 0, stitched, 0, h * stride);
        hud.UpdatePreview(stitched, w, stitchedH);

        // Wait for the left-click that picked the scroll target to release before arming click-to-stop
        for (int i = 0; i < 20; i++)
        {
            if ((Win32.GetAsyncKeyState(0x01) & 0x8000) == 0) break;
            await Task.Delay(12);
        }

        _stopReq = false;
        _swallowUpL = false;
        _swallowUpR = false;
        InstallStopHooks();

        try
        {
            int noMoveStreak = 0;
            int mx = Math.Min(48, w / 10);
            int x0 = mx, x1 = Math.Max(x0 + 4, w - mx);

            while (!_stopReq && stitchedH < MaxStitchH)
            {
                // 3 micro-notches (-80 * 3 = 2 standard wheel detents) glide smooth-scroll apps without outrunning viewport overlap
                Win32.SetCursorPos(wheelX, wheelY);
                for (int tick = 0; tick < 3 && !_stopReq; tick++)
                {
                    InjectWheel(wheelX, wheelY, -80);
                    if (tick < 2) await DelayOrStop(14);
                }
                if (_stopReq) break;

                await DelayOrStop(85);
                GrabRegion(dib, globalRc.X, globalRc.Y, w, h, curr);

                // Wait for smooth-scroll inertia (Chrome / Edge / WinUI / WPF SmoothScroll) to settle before matching
                for (int settle = 0; settle < 4 && !_stopReq; settle++)
                {
                    await DelayOrStop(42);
                    GrabRegion(dib, globalRc.X, globalRc.Y, w, h, probe);
                    double motion = QuickFrameDiff(curr, probe, w, h, x0, x1);
                    Buffer.BlockCopy(probe, 0, curr, 0, h * stride);
                    if (motion < 1.6) break;
                }

                var (shift, footerH) = FindScrollShift(prev, curr, w, h, x0, x1);
                if (shift <= 0)
                {
                    noMoveStreak++;
                    if (noMoveStreak >= 2) break; // hit rock bottom
                    continue;
                }

                noMoveStreak = 0;
                int actBot = h - footerH;
                int writeY = Math.Max(0, stitchedH - footerH);
                int maxAdd = MaxStitchH - writeY - footerH;
                int addRows = Math.Min(shift, Math.Max(0, maxAdd));
                if (addRows <= 0) break;

                int newTotalH = writeY + addRows + footerH;
                if (newTotalH > capRows)
                {
                    while (capRows < newTotalH)
                        capRows = Math.Min(MaxStitchH, capRows * 2);
                    Array.Resize(ref stitched, capRows * stride);
                }

                // Overwrite previous sticky footer with newly exposed body rows + fresh bottom footer in one shot
                int srcStartRow = actBot - shift;
                int copyRows = addRows + footerH;
                Buffer.BlockCopy(curr, srcStartRow * stride, stitched, writeY * stride, copyRows * stride);
                stitchedH = newTotalH;

                Buffer.BlockCopy(curr, 0, prev, 0, h * stride);
                hud.UpdatePreview(stitched, w, stitchedH);

                if (stitchedH >= MaxStitchH)
                    break;
            }
        }
        finally
        {
            RemoveStopHooks();
        }

        if (stitchedH < capRows)
            Array.Resize(ref stitched, stitchedH * stride);

        return new Result(stitched, w, stitchedH);
    }

    private static async Task DelayOrStop(int ms)
    {
        int rem = ms;
        while (rem > 0 && !_stopReq)
        {
            int step = Math.Min(15, rem);
            await Task.Delay(step);
            rem -= step;
        }
    }

    private static void InjectWheel(int x, int y, int delta)
    {
        var inp = new Win32.INPUT
        {
            type = Win32.INPUT_MOUSE,
            mi = new Win32.MOUSEINPUT
            {
                dx = x,
                dy = y,
                mouseData = delta,
                dwFlags = Win32.MOUSEEVENTF_WHEEL,
                time = 0,
                dwExtraInfo = new UIntPtr(WheelTag)
            }
        };
        Win32.SendInput(1, ref inp, Marshal.SizeOf<Win32.INPUT>());
    }

    private static void InstallStopHooks()
    {
        IntPtr hMod = Win32.GetModuleHandle(null);
        _mouseProcDel = OnLowLevelMouse;
        _keyProcDel = OnLowLevelKey;
        _hMouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProcDel, hMod, 0);
        _hKeyHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyProcDel, hMod, 0);
    }

    private static void RemoveStopHooks()
    {
        if (_hMouseHook != IntPtr.Zero) { Win32.UnhookWindowsHookEx(_hMouseHook); _hMouseHook = IntPtr.Zero; }
        if (_hKeyHook != IntPtr.Zero) { Win32.UnhookWindowsHookEx(_hKeyHook); _hKeyHook = IntPtr.Zero; }
        _mouseProcDel = null;
        _keyProcDel = null;
    }

    private static unsafe IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            var ms = (Win32.MSLLHOOKSTRUCT*) lParam;
            if (ms->dwExtraInfo.ToUInt64() == WheelTag)
                return Win32.CallNextHookEx(_hMouseHook, nCode, wParam, lParam);

            int msg = wParam.ToInt32();
            if (msg == Win32.WM_LBUTTONDOWN)
            {
                _stopReq = true;
                _swallowUpL = true;
                return new IntPtr(1);
            }
            if (msg == Win32.WM_LBUTTONUP && _swallowUpL)
            {
                _swallowUpL = false;
                return new IntPtr(1);
            }
            if (msg == Win32.WM_RBUTTONDOWN)
            {
                _stopReq = true;
                _swallowUpR = true;
                return new IntPtr(1);
            }
            if (msg == Win32.WM_RBUTTONUP && _swallowUpR)
            {
                _swallowUpR = false;
                return new IntPtr(1);
            }
            if (msg == Win32.WM_MBUTTONDOWN)
            {
                _stopReq = true;
                return new IntPtr(1);
            }
        }
        return Win32.CallNextHookEx(_hMouseHook, nCode, wParam, lParam);
    }

    private static unsafe IntPtr OnLowLevelKey(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            int msg = wParam.ToInt32();
            if (msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN)
            {
                uint vk = ((Win32.KBDLLHOOKSTRUCT*) lParam)->vkCode;
                if (vk is 0x1B or 0x0D or 0x20) // Esc, Enter, Space
                {
                    _stopReq = true;
                    return new IntPtr(1);
                }
            }
        }
        return Win32.CallNextHookEx(_hKeyHook, nCode, wParam, lParam);
    }

    private static unsafe void GrabRegion(GrabDib dib, int gx, int gy, int w, int h, byte[] dst)
    {
        IntPtr sdc = Win32.GetDC(IntPtr.Zero);
        Win32.BitBlt(dib.Mdc, 0, 0, w, h, sdc, gx, gy, Win32.SRCCOPY | Win32.CAPTUREBLT);
        Win32.ReleaseDC(IntPtr.Zero, sdc);

        int n = w * h;
        ulong* s64 = (ulong*) dib.Bits;
        fixed (byte* pDst = dst)
        {
            ulong* d64 = (ulong*) pDst;
            int n64 = n >> 1;
            for (int i = 0; i < n64; i++)
                d64[i] = s64[i] | 0xFF000000FF000000UL;
            if ((n & 1) != 0)
                ((uint*) pDst)[n - 1] = ((uint*) dib.Bits)[n - 1] | 0xFF000000u;
        }
    }

    private static unsafe double QuickFrameDiff(byte[] a, byte[] b, int w, int h, int x0, int x1)
    {
        int stepY = Math.Max(1, h / 40);
        long sum = 0;
        long cnt = 0;
        fixed (byte* pa = a)
        fixed (byte* pb = b)
        {
            for (int y = 0; y < h; y += stepY)
            {
                byte* ra = pa + (long) y * w * 4;
                byte* rb = pb + (long) y * w * 4;
                for (int x = x0; x < x1; x += 4)
                {
                    int o = x << 2;
                    sum += Math.Abs(ra[o] - rb[o]) + Math.Abs(ra[o + 1] - rb[o + 1]) + Math.Abs(ra[o + 2] - rb[o + 2]);
                    cnt += 3;
                }
            }
        }
        return cnt > 0 ? sum / (double) cnt : 0.0;
    }

    private static unsafe (int Shift, int FooterH) FindScrollShift(byte[] prev, byte[] curr, int w, int h, int x0, int x1)
    {
        int maxSticky = h / 3;
        int topStatic = 0;
        int botStatic = 0;

        fixed (byte* pPrev = prev)
        fixed (byte* pCurr = curr)
        {
            for (int y = 0; y < maxSticky; y++)
            {
                if (RowSad(pPrev, pCurr, w, y, y, x0, x1) <= 2.4) topStatic = y + 1;
                else break;
            }
            for (int y = h - 1; y >= h - maxSticky; y--)
            {
                if (RowSad(pPrev, pCurr, w, y, y, x0, x1) <= 2.4) botStatic = h - y;
                else break;
            }

            int actTop = topStatic;
            int actBot = Math.Max(actTop + 24, h - botStatic);
            int bandH = actBot - actTop;

            double zeroErr = BandSad(pPrev, pCurr, w, actTop, actBot, 0, x0, x1);
            if (zeroErr < 1.6 || bandH < 24)
                return (0, botStatic);

            // 1D row luma + horizontal gradient profile for O(bandH^2) coarse sweep in <0.3ms
            Span<int> prevLum = h <= 4096 ? stackalloc int[h] : new int[h];
            Span<int> currLum = h <= 4096 ? stackalloc int[h] : new int[h];
            Span<int> prevEdg = h <= 4096 ? stackalloc int[h] : new int[h];
            Span<int> currEdg = h <= 4096 ? stackalloc int[h] : new int[h];

            BuildRowProfiles(pPrev, w, actTop, actBot, x0, x1, prevLum, prevEdg);
            BuildRowProfiles(pCurr, w, actTop, actBot, x0, x1, currLum, currEdg);

            int minShift = 4;
            int maxShift = Math.Max(minShift, bandH - Math.Max(20, bandH / 7));

            const int topK = 8;
            Span<int> bestShifts = stackalloc int[topK];
            Span<double> bestScores = stackalloc double[topK];
            for (int k = 0; k < topK; k++) bestScores[k] = double.MaxValue;

            for (int s = minShift; s <= maxShift; s++)
            {
                int ov = bandH - s;
                int step = Math.Max(1, ov / 64);
                long diff = 0;
                long weightSum = 0;
                for (int y = actTop; y < actBot - s; y += step)
                {
                    int wgt = 1 + ((currEdg[y] + prevEdg[y + s]) >> 4);
                    long d = Math.Abs(currLum[y] - prevLum[y + s]) + Math.Abs(currEdg[y] - prevEdg[y + s]);
                    diff += d * wgt;
                    weightSum += wgt;
                }
                double score = weightSum > 0 ? diff / (double) weightSum : double.MaxValue;

                // Keep top-K distinct peaks (>= 4px apart so one broad minimum doesn't hog all 8 slots)
                int nearIdx = -1;
                for (int k = 0; k < topK; k++)
                {
                    if (bestScores[k] < double.MaxValue && Math.Abs(bestShifts[k] - s) <= 3)
                    {
                        nearIdx = k;
                        break;
                    }
                }
                if (nearIdx >= 0)
                {
                    if (score < bestScores[nearIdx])
                    {
                        bestScores[nearIdx] = score;
                        bestShifts[nearIdx] = s;
                    }
                    continue;
                }

                int worstIdx = 0;
                for (int k = 1; k < topK; k++)
                    if (bestScores[k] > bestScores[worstIdx]) worstIdx = k;
                if (score < bestScores[worstIdx])
                {
                    bestScores[worstIdx] = score;
                    bestShifts[worstIdx] = s;
                }
            }

            // Fine 2D RGB verification across each candidate's [-2..+2] pixel neighborhood
            int winShift = 0;
            double winErr = double.MaxValue;
            var tested = new HashSet<int>();

            for (int k = 0; k < topK; k++)
            {
                if (bestScores[k] >= double.MaxValue) continue;
                int baseS = bestShifts[k];
                for (int d = -2; d <= 2; d++)
                {
                    int s = baseS + d;
                    if (s < minShift || s > maxShift || !tested.Add(s)) continue;
                    double err = BandSad(pPrev, pCurr, w, actTop, actBot, s, x0, x1);
                    if (err < winErr)
                    {
                        winErr = err;
                        winShift = s;
                    }
                }
            }

            if (winShift > 0 && winErr <= 18.0 && winErr < zeroErr * 0.85)
                return (winShift, botStatic);

            return (0, botStatic);
        }
    }

    private static unsafe void BuildRowProfiles(byte* img, int w, int y0, int y1, int x0, int x1, Span<int> lum, Span<int> edg)
    {
        for (int y = y0; y < y1; y++)
        {
            byte* row = img + (long) y * w * 4;
            int lSum = 0, eSum = 0, cnt = 0;
            int prevL = -1;
            for (int x = x0; x < x1; x += 4)
            {
                int o = x << 2;
                int l = row[o] + (row[o + 1] << 1) + row[o + 2];
                lSum += l;
                if (prevL >= 0) eSum += Math.Abs(l - prevL);
                prevL = l;
                cnt++;
            }
            lum[y] = cnt > 0 ? lSum / cnt : 0;
            edg[y] = cnt > 1 ? eSum / (cnt - 1) : 0;
        }
    }

    private static unsafe double RowSad(byte* prev, byte* curr, int w, int yPrev, int yCurr, int x0, int x1)
    {
        byte* rp = prev + (long) yPrev * w * 4;
        byte* rc = curr + (long) yCurr * w * 4;
        long sum = 0, cnt = 0;
        for (int x = x0; x < x1; x += 4)
        {
            int o = x << 2;
            sum += Math.Abs(rp[o] - rc[o]) + Math.Abs(rp[o + 1] - rc[o + 1]) + Math.Abs(rp[o + 2] - rc[o + 2]);
            cnt += 3;
        }
        return cnt > 0 ? sum / (double) cnt : 0.0;
    }

    private static unsafe double BandSad(byte* prev, byte* curr, int w, int actTop, int actBot, int shift, int x0, int x1)
    {
        int ov = (actBot - actTop) - shift;
        if (ov <= 0) return double.MaxValue;
        int stepY = Math.Max(1, ov / 72);
        long sum = 0, cnt = 0;
        for (int y = actTop; y < actBot - shift; y += stepY)
        {
            byte* rc = curr + (long) y * w * 4;
            byte* rp = prev + (long) (y + shift) * w * 4;
            for (int x = x0; x < x1; x += 4)
            {
                int o = x << 2;
                sum += Math.Abs(rc[o] - rp[o]) + Math.Abs(rc[o + 1] - rp[o + 1]) + Math.Abs(rc[o + 2] - rp[o + 2]);
                cnt += 3;
            }
        }
        return cnt > 0 ? sum / (double) cnt : double.MaxValue;
    }

    private sealed class GrabDib : IDisposable
    {
        public IntPtr Mdc;
        public IntPtr Dib;
        public IntPtr OldObj;
        public IntPtr Bits;

        public unsafe GrabDib(int w, int h)
        {
            IntPtr sdc = Win32.GetDC(IntPtr.Zero);
            Mdc = Win32.CreateCompatibleDC(sdc);
            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint) sizeof(Win32.BITMAPINFOHEADER),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32
                }
            };
            Dib = Win32.CreateDIBSection(sdc, ref bmi, 0, out Bits, IntPtr.Zero, 0);
            OldObj = Win32.SelectObject(Mdc, Dib);
            Win32.ReleaseDC(IntPtr.Zero, sdc);
        }

        public void Dispose()
        {
            if (Mdc != IntPtr.Zero)
            {
                if (OldObj != IntPtr.Zero) Win32.SelectObject(Mdc, OldObj);
                if (Dib != IntPtr.Zero) Win32.DeleteObject(Dib);
                Win32.DeleteDC(Mdc);
                Mdc = Dib = OldObj = Bits = IntPtr.Zero;
            }
        }
    }

    // Click-through WDA_EXCLUDEFROMCAPTURE DWM glass HUD: draws capture outline + live growing long-shot thumbnail invisible to BitBlt
    private sealed class LiveHud : IDisposable
    {
        private HwndSource? _src;
        private IntPtr _hwnd;
        private IntPtr _origProc;
        private Win32.WndProcDelegate? _subDel;
        private readonly double _ws;
        private readonly double _u;
        private readonly int _monL, _monT, _monW, _monH;
        private readonly PxRect _globalRc;
        private readonly TextBlock _lbl;
        private readonly Image _thumbImg;
        private readonly Border _thumbCard;

        public LiveHud(PxRect globalRc)
        {
            _globalRc = globalRc;
            var pt = new Win32.POINT { X = globalRc.X + globalRc.W / 2, Y = globalRc.Y + globalRc.H / 2 };
            IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            Win32.GetMonitorInfo(hMon, ref mi);

            _monL = mi.rcMonitor.Left;
            _monT = mi.rcMonitor.Top;
            _monW = Math.Max(1, mi.rcMonitor.W);
            _monH = Math.Max(1, mi.rcMonitor.H);

            double monScale = 1.0;
            if (Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                monScale = dx / 96.0;

            var root = new Canvas { ClipToBounds = true, SnapsToDevicePixels = true, UseLayoutRounding = true };
            var p = new HwndSourceParameters("ScreenSlopScrollHud")
            {
                PositionX = _monL,
                PositionY = _monT,
                Width = _monW,
                Height = _monH,
                WindowStyle = unchecked((int) Win32.WS_POPUP),
                ExtendedWindowStyle = (int) (Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT),
                UsesPerPixelOpacity = false,
                UsesPerPixelTransparency = false
            };

            _src = new HwndSource(p) { RootVisual = root };
            _hwnd = _src.Handle;
            if (_src.CompositionTarget != null)
                _src.CompositionTarget.BackgroundColor = Colors.Transparent;

            _subDel = SubWndProc;
            _origProc = Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_subDel));

            long ex = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE).ToInt64();
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE,
                new IntPtr(ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT));
            Win32.SetLayeredWindowAttributes(_hwnd, 0, 255, Win32.LWA_ALPHA);

            int noBackdrop = Win32.DWMSBT_NONE, noRound = Win32.DWMWCP_DONOTROUND, noBorder = Win32.DWMWA_COLOR_NONE, ncDis = Win32.DWMNCRP_DISABLED;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref noBackdrop, sizeof(int));
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(int));
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_NCRENDERING_POLICY, ref ncDis, sizeof(int));
            var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Win32.DwmExtendFrameIntoClientArea(_hwnd, ref margins);

            // Always exclude HUD from capture so GDI BitBlt never captures our blue outline or live preview
            Win32.SetExcludeFromCapture(_hwnd, true);
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, _monL, _monT, _monW, _monH, Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);

            _ws = _src.CompositionTarget?.TransformToDevice.M11 ?? monScale;
            if (_ws <= 0) _ws = monScale;
            _u = monScale / _ws;

            double rw = _monW / _ws, rh = _monH / _ws;
            root.Width = rw;
            root.Height = rh;

            // Outline drawn 2px OUTSIDE globalRc
            double bx = (globalRc.X - _monL) / _ws - 2 * _u;
            double by = (globalRc.Y - _monT) / _ws - 2 * _u;
            double bw = globalRc.W / _ws + 4 * _u;
            double bh = globalRc.H / _ws + 4 * _u;

            var frame = new Border
            {
                Width = Math.Max(4, bw),
                Height = Math.Max(4, bh),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0, 120, 212)),
                BorderThickness = new Thickness(2 * _u),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(frame, bx);
            Canvas.SetTop(frame, by);
            root.Children.Add(frame);

            _lbl = new TextBlock
            {
                FontSize = 12.5 * _u,
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI")
            };
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(230, 24, 27, 34)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(64, 72, 86)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6 * _u),
                Padding = new Thickness(10 * _u, 5 * _u, 10 * _u, 5 * _u),
                Child = _lbl
            };
            double pillY = by - 36 * _u;
            if (pillY < 8 * _u) pillY = Math.Min(rh - 40 * _u, by + bh + 8 * _u);
            Canvas.SetLeft(pill, Math.Clamp(bx, 8 * _u, Math.Max(8 * _u, rw - 320 * _u)));
            Canvas.SetTop(pill, pillY);
            root.Children.Add(pill);

            _thumbImg = new Image { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(_thumbImg, BitmapScalingMode.Linear);
            _thumbCard = new Border
            {
                MaxWidth = 210 * _u,
                MaxHeight = Math.Min(460 * _u, rh * 0.68),
                Background = new SolidColorBrush(Color.FromArgb(236, 22, 25, 31)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8 * _u),
                Padding = new Thickness(4 * _u),
                Child = _thumbImg
            };

            double thumbX = bx + bw + 14 * _u;
            if (thumbX + 216 * _u > rw - 10 * _u)
                thumbX = bx - 224 * _u >= 10 * _u ? bx - 224 * _u : rw - 224 * _u;
            double thumbY = Math.Clamp(by, 14 * _u, Math.Max(14 * _u, rh - _thumbCard.MaxHeight - 14 * _u));
            Canvas.SetLeft(_thumbCard, thumbX);
            Canvas.SetTop(_thumbCard, thumbY);
            root.Children.Add(_thumbCard);
        }

        public unsafe void UpdatePreview(byte[] stitched, int w, int h)
        {
            _lbl.Text = L.S(
                $"正在滚动截图 ({w} × {h})   左键 / Enter / Esc 结束",
                $"Scrolling ({w} × {h})   Click / Enter / Esc to finish");

            // Subsample long image to a light <= 480px tall preview bitmap so HUD update takes < 0.3ms
            int step = Math.Max(1, Math.Max(w / 240, h / 480));
            int pw = Math.Max(1, w / step);
            int ph = Math.Max(1, h / step);
            int pStride = pw * 4;
            byte[] small = new byte[ph * pStride];

            fixed (byte* pSrc = stitched)
            fixed (byte* pDst = small)
            {
                for (int y = 0; y < ph; y++)
                {
                    uint* sr = (uint*) (pSrc + (long) (y * step) * w * 4);
                    uint* dr = (uint*) (pDst + (long) y * pStride);
                    for (int x = 0; x < pw; x++)
                        dr[x] = sr[x * step] | 0xFF000000u;
                }
                var bmp = BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Bgra32, null, (IntPtr) pDst, small.Length, pStride);
                bmp.Freeze();
                _thumbImg.Source = bmp;
            }
        }

        private unsafe IntPtr SubWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            IntPtr res = Win32.CallWindowProcW(_origProc, hwnd, msg, wParam, lParam);
            if (msg == Win32.WM_STYLECHANGING && wParam.ToInt64() == Win32.GWL_EXSTYLE && lParam != IntPtr.Zero)
            {
                var ss = (Win32.STYLESTRUCT*) lParam;
                ss->styleNew |= (uint) Win32.WS_EX_LAYERED;
            }
            return res;
        }

        public void Dispose()
        {
            if (_hwnd != IntPtr.Zero && _origProc != IntPtr.Zero)
                Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_WNDPROC, _origProc);
            try { _src?.Dispose(); } catch { }
            _src = null;
            _hwnd = IntPtr.Zero;
            _origProc = IntPtr.Zero;
            _subDel = null;
        }
    }
}
