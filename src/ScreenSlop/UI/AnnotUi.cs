using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace ScreenSlop;

internal static class AnnotUi
{
    public static readonly Color[] Palette =
    [
        Color.FromRgb(229, 57, 53),
        Color.FromRgb(251, 140, 0),
        Color.FromRgb(253, 216, 53),
        Color.FromRgb(67, 160, 71),
        Color.FromRgb(0, 120, 212),
        Color.FromRgb(142, 36, 170),
        Color.FromRgb(255, 255, 255),
        Color.FromRgb(24, 26, 31)
    ];

    public static readonly int[] StrokeSnaps = [1, 2, 4, 8, 12, 16, 20, 24];
    public static readonly int[] FontSnaps = [10, 12, 14, 16, 18, 24, 32, 48, 64, 72];
    public static readonly int[] MosBrushSnaps = [8, 16, 24, 36, 48, 64];
    public static readonly int[] MosBlockSnaps = [4, 8, 12, 18, 24, 32];

    public static (int X, int Y)[] CropHandlePts(PxRect r)
    {
        int mx = r.X + r.W / 2, my = r.Y + r.H / 2;
        return [(r.X, r.Y), (mx, r.Y), (r.R, r.Y), (r.R, my), (r.R, r.B), (mx, r.B), (r.X, r.B), (r.X, my)];
    }

    public static PxRect ApplyCropResize(PxRect o, int dir, int px, int py)
    {
        int l = o.X, t = o.Y, r = o.R, b = o.B;
        switch (dir)
        {
            case 0: l = px; t = py; break;
            case 1: t = py; break;
            case 2: r = px; t = py; break;
            case 3: r = px; break;
            case 4: r = px; b = py; break;
            case 5: b = py; break;
            case 6: l = px; b = py; break;
            case 7: l = px; break;
        }
        return PxRect.FromPts(l, t, r, b);
    }

    public static string? PickSavePath(Window? owner, Cfg cfg, NameFmt.CaptureMeta meta, string title)
    {
        string defExt = cfg.DefaultExt;
        DateTime now = DateTime.Now;
        string initDir = NameFmt.ResolveDirectory(cfg, now, isPreview: true, out _, meta);
        string initName = NameFmt.ResolveFileName(cfg, now, cfg.AutoIncrement + 1, isPreview: true, out _, meta);
        if (!initName.EndsWith(defExt, StringComparison.OrdinalIgnoreCase))
            initName += defExt;

        var dlg = new SaveFileDialog
        {
            Title = title,
            InitialDirectory = Directory.Exists(initDir)
                ? initDir
                : (Directory.Exists(cfg.SaveDir) ? cfg.SaveDir : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            FileName = initName,
            DefaultExt = defExt,
            FilterIndex = Math.Clamp(cfg.ImgFormat, 0, 4) + 1,
            Filter = L.S(
                "PNG 无损图像 (*.png)|*.png|JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP 图像 (*.webp)|*.webp|AVIF 图像 (*.avif)|*.avif|BMP 位图 (*.bmp)|*.bmp",
                "PNG Image (*.png)|*.png|JPEG Image (*.jpg;*.jpeg)|*.jpg;*.jpeg|WebP Image (*.webp)|*.webp|AVIF Image (*.avif)|*.avif|BMP Bitmap (*.bmp)|*.bmp")
        };

        bool? ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
        return ok == true && !string.IsNullOrWhiteSpace(dlg.FileName) ? dlg.FileName : null;
    }

    public static void SyncPair(Slider sld, TextBox box, int val)
    {
        sld.Value = Math.Clamp(val, sld.Minimum, sld.Maximum);
        box.Text = val.ToString(CultureInfo.InvariantCulture);
    }

    public static void WireSnapPair(
        Slider sld, TextBox box,
        int[] snaps, double tol, int minVal, int maxVal,
        Func<int> getter, Action<int> apply,
        Action? onBeforeMutate = null,
        bool liveText = true,
        bool wheelAdjust = false)
    {
        bool syncing = false;
        bool armed = false;

        void FireMutateOnce()
        {
            if (!armed) return;
            armed = false;
            onBeforeMutate?.Invoke();
        }

        void SetUi(int v)
        {
            syncing = true;
            if (Math.Abs(sld.Value - v) > 0.001)
                sld.Value = Math.Clamp(v, sld.Minimum, sld.Maximum);
            box.Text = v.ToString(CultureInfo.InvariantCulture);
            syncing = false;
        }

        sld.PreviewMouseLeftButtonDown += (_, _) => armed = true;
        sld.PreviewMouseLeftButtonUp += (_, _) => armed = false;
        sld.LostMouseCapture += (_, _) => armed = false;

        sld.ValueChanged += (_, e) =>
        {
            if (syncing) return;
            double raw = e.NewValue;
            int snapped = (int) Math.Round(raw);
            foreach (int sp in snaps)
            {
                if (Math.Abs(raw - sp) <= tol) { snapped = sp; break; }
            }
            snapped = Math.Clamp(snapped, (int) sld.Minimum, (int) sld.Maximum);
            SetUi(snapped);

            if (snapped != getter())
            {
                FireMutateOnce();
                apply(snapped);
            }
        };

        box.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!box.IsKeyboardFocusWithin)
            {
                box.Focus();
                box.SelectAll();
                e.Handled = true;
            }
        };

        box.GotKeyboardFocus += (_, _) =>
        {
            armed = true;
            box.SelectAll();
        };

        box.PreviewTextInput += (_, e) => e.Handled = string.IsNullOrEmpty(e.Text) || !e.Text.All(char.IsDigit);

        DataObject.AddPastingHandler(box, (_, e) =>
        {
            if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText) ||
                e.DataObject.GetData(DataFormats.UnicodeText) is not string s ||
                string.IsNullOrWhiteSpace(s) || !s.Trim().All(char.IsDigit))
            {
                e.CancelCommand();
            }
        });

        if (liveText)
        {
            box.TextChanged += (_, _) =>
            {
                if (syncing || !int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p))
                    return;
                int cl = Math.Clamp(p, minVal, maxVal);
                syncing = true;
                sld.Value = Math.Clamp(cl, sld.Minimum, sld.Maximum);
                syncing = false;

                if (cl != getter())
                {
                    FireMutateOnce();
                    apply(cl);
                }
            };
        }

        void CommitText()
        {
            if (syncing) return;
            int val = int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)
                ? Math.Clamp(p, minVal, maxVal)
                : getter();
            if (val != getter())
            {
                FireMutateOnce();
                apply(val);
            }
            SetUi(val);
        }

        box.LostKeyboardFocus += (_, _) =>
        {
            armed = false;
            CommitText();
        };

        if (!liveText)
        {
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    CommitText();
                    Keyboard.ClearFocus();
                    e.Handled = true;
                }
            };
        }

        if (wheelAdjust)
        {
            void OnWheel(object _, MouseWheelEventArgs e)
            {
                int delta = (e.Delta > 0 ? 1 : -1) * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 4 : 1);
                int next = Math.Clamp(getter() + delta, minVal, maxVal);
                if (next != getter())
                {
                    onBeforeMutate?.Invoke();
                    apply(next);
                    SetUi(next);
                    if (box.IsKeyboardFocusWithin) box.SelectAll();
                }
                e.Handled = true;
            }

            sld.PreviewMouseWheel += OnWheel;
            box.PreviewMouseWheel += OnWheel;
        }
    }
}
