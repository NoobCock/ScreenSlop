using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenSlop;

internal sealed partial class ShotToastWin
{
    public static void RefreshActiveTooltips()
    {
        string tip = ResolveClickTooltip();
        foreach (var h in Hosts.Values)
        {
            foreach (var it in h._items)
                it.Card.ToolTip = tip;
        }
    }

    private static string ResolveClickTooltip()
    {
        int act = Math.Clamp(App.TryInst?.Config.PreviewClickAction ?? 1, 0, 3);
        return act switch
        {
            0 => L.S("左键使用默认查看器打开 / 右键关闭", "Left-click: Open in default viewer / Right-click: Dismiss"),
            2 => L.S("左键在文件夹中显示 / 右键关闭", "Left-click: Show in folder / Right-click: Dismiss"),
            3 => L.S("左键使用外置编辑器打开 / 右键关闭", "Left-click: Open in external editor / Right-click: Dismiss"),
            _ => L.S("左键使用内置编辑器打开 / 右键关闭", "Left-click: Edit in built-in editor / Right-click: Dismiss")
        };
    }

    private void EnsureHitTimerRunning()
    {
        if (_hitTimer == null)
        {
            _hitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _hitTimer.Tick += (_, _) => PollCursorHit();
        }
        if (!_hitTimer.IsEnabled)
            _hitTimer.Start();
    }

    private void UpdateItemScreenBounds(ToastItem item)
    {
        if (PresentationSource.FromVisual(item.Card) == null) return;
        double w = item.Card.ActualWidth > 0 ? item.Card.ActualWidth : item.CardW;
        double h = item.Card.ActualHeight > 0 ? item.Card.ActualHeight : item.CardH;

        Point p0 = item.Card.PointToScreen(new Point(0, 0));
        Point p1 = item.Card.PointToScreen(new Point(w, 0));
        Point p2 = item.Card.PointToScreen(new Point(w, h));
        Point p3 = item.Card.PointToScreen(new Point(0, h));

        item.PxL = (int) Math.Floor(Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X)));
        item.PxT = (int) Math.Floor(Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y)));
        item.PxR = (int) Math.Ceiling(Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X)));
        item.PxB = (int) Math.Ceiling(Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y)));
    }

    private void PollCursorHit()
    {
        if (_hwnd == IntPtr.Zero || _items.Count == 0 || App.TryInst?.TopOverlay != null)
        {
            SetPassThrough(true);
            return;
        }

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].DraggingSwipe && !_items[i].Closing)
            {
                SetPassThrough(false);
                return;
            }
        }

        if (!Win32.GetCursorPos(out var pt)) return;

        ToastItem? hitItem = null;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            if (!it.Landed || it.Closing) continue;
            if (pt.X >= it.PxL && pt.X <= it.PxR && pt.Y >= it.PxT && pt.Y <= it.PxB)
            {
                hitItem = it;
                break;
            }
        }

        SetPassThrough(hitItem == null);

        int newHovAnchor = hitItem?.Anchor ?? -1;
        if (newHovAnchor != _hoveredAnchor)
        {
            int prevAnchor = _hoveredAnchor;
            _hoveredAnchor = newHovAnchor;

            if (newHovAnchor >= 0)
            {
                foreach (var it in _items)
                {
                    if (!it.Closing && it.Anchor == newHovAnchor)
                        it.DwellTimer?.Stop();
                }
            }

            if (prevAnchor >= 0)
            {
                int stagger = 0;
                for (int i = _items.Count - 1; i >= 0; i--)
                {
                    var it = _items[i];
                    if (it.Landed && !it.Closing && it.Anchor == prevAnchor)
                    {
                        ArmItemDwell(it, 1400 + stagger * 320);
                        stagger++;
                    }
                }
            }
        }
    }

    private void ArmItemDwell(ToastItem item, int ms)
    {
        item.DwellTimer?.Stop();
        item.DwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        item.DwellTimer.Tick += (_, _) =>
        {
            item.DwellTimer?.Stop();
            if (_hoveredAnchor != item.Anchor && !item.DraggingSwipe && !item.Closing)
                BeginDismissItem(item, fast: false);
        };
        if (_hoveredAnchor != item.Anchor)
            item.DwellTimer.Start();
    }

    private void OnItemLeftDown(ToastItem item, MouseButtonEventArgs e)
    {
        if (item.Closing) return;
        item.SwipeDown = e.GetPosition(_root);
        item.DraggingSwipe = true;
        item.Card.CaptureMouse();
        e.Handled = true;
    }

    private void OnItemMouseMove(ToastItem item, MouseEventArgs e)
    {
        if (!item.DraggingSwipe || item.Closing || item.Mode != 1) return;
        Point cur = e.GetPosition(_root);
        double dx = cur.X - item.SwipeDown.X;

        bool rightSide = item.Anchor is 1 or 3;
        bool centerSide = item.Anchor is 4 or 5;
        if ((rightSide && dx > 0) || (!rightSide && dx < 0) || centerSide)
        {
            item.AnimTr.BeginAnimation(TranslateTransform.XProperty, null);
            item.AnimTr.X = dx;
        }
    }

    private async void OnItemLeftUp(ToastItem item, MouseButtonEventArgs e)
    {
        if (!item.DraggingSwipe) return;
        item.DraggingSwipe = false;
        if (item.Card.IsMouseCaptured)
            item.Card.ReleaseMouseCapture();

        Point cur = e.GetPosition(_root);
        double dx = cur.X - item.SwipeDown.X;
        double dy = cur.Y - item.SwipeDown.Y;

        if (item.Mode == 1)
        {
            bool rightSide = item.Anchor is 1 or 3;
            bool centerSide = item.Anchor is 4 or 5;
            bool swiped = (rightSide && dx > 32) || (!rightSide && !centerSide && dx < -32) || (centerSide && Math.Abs(dx) > 36);
            if (swiped)
            {
                BeginDismissItem(item, fast: true, swipeDirX: Math.Sign(dx));
                e.Handled = true;
                return;
            }
        }

        if (Math.Abs(dx) < 10 && Math.Abs(dy) < 10)
        {
            e.Handled = true;
            await HandlePrimaryClickAsync(item);
            return;
        }

        if (item.Mode == 1)
        {
            bool tempCache = item.Card.CacheMode == null && item.ImgVisual?.Effect == null;
            if (tempCache) item.Card.CacheMode = Subpx.LayerCache;
            var snapBack = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = Md3DecelEase.Shared };
            snapBack.Completed += (_, _) =>
            {
                if (tempCache && !item.Closing && ReferenceEquals(item.Card.CacheMode, Subpx.LayerCache))
                    item.Card.CacheMode = null;
            };
            item.AnimTr.BeginAnimation(TranslateTransform.XProperty, snapBack);
        }
        e.Handled = true;
    }

    private async Task HandlePrimaryClickAsync(ToastItem item)
    {
        var cfg = App.Inst.Config;
        int act = Math.Clamp(cfg.PreviewClickAction, 0, 3);

        // 1 = Built-in standalone scrollable & zoomable editor
        if (act == 1)
        {
            var bmp = item.Bmp;
            var globalRc = item.GlobalSrc;
            if (bmp == null)
            {
                string savedFile = item.SavedPath;
                if (string.IsNullOrEmpty(savedFile) && item.SaveTask != null)
                {
                    try { savedFile = await item.SaveTask; } catch { }
                    if (!string.IsNullOrEmpty(savedFile)) item.SavedPath = savedFile;
                }
                if (!string.IsNullOrEmpty(savedFile) && File.Exists(savedFile))
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.UriSource = new Uri(savedFile, UriKind.Absolute);
                        bi.EndInit();
                        bi.Freeze();
                        bmp = bi;
                    }
                    catch { }
                }
            }

            BeginDismissItem(item, fast: true);
            if (bmp != null)
                ScrollEditWin.OpenFromBitmap(bmp, globalRc);
            return;
        }

        string path = item.SavedPath;
        if (string.IsNullOrEmpty(path) && item.SaveTask != null)
        {
            try { path = await item.SaveTask; } catch { }
            if (!string.IsNullOrEmpty(path)) item.SavedPath = path;
        }

        // 2 = Show in folder: if AutoSave was off, persist to configured default save directory & select in Explorer
        if (act == 2)
        {
            if ((string.IsNullOrEmpty(path) || !File.Exists(path)) && item.Bmp != null)
            {
                path = await Exporter.SaveBitmapToDefaultAsync(item.Bmp, cfg, item.Meta);
                if (!string.IsNullOrEmpty(path))
                    item.SavedPath = path;
            }

            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                }
                catch { }
            }
            BeginDismissItem(item, fast: true);
            return;
        }

        // 3 = External image editor: verify configured executable first, prompting once if unconfigured
        string extExe = "";
        if (act == 3)
        {
            extExe = (cfg.ExternalEditorPath ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(extExe) || !File.Exists(extExe))
            {
                var dlg = new OpenFileDialog
                {
                    Title = L.S("选择外置图片编辑器", "Select External Image Editor"),
                    Filter = L.S(
                        "可执行程序 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
                        "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All Files (*.*)|*.*")
                };
                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    ArmItemDwell(item, 2200);
                    return;
                }
                extExe = dlg.FileName;
                cfg.ExternalEditorPath = extExe;
                cfg.Save();
                App.TryInst?.MainWin?.SyncExternalEditorText(extExe);
            }
        }

        // 0 = Default viewer, 3 = External editor -> use existing SavedPath if saved, else write clean temp file without polluting SaveDir
        string targetFile = (!string.IsNullOrEmpty(path) && File.Exists(path)) ? path : item.TempPath;
        if ((string.IsNullOrEmpty(targetFile) || !File.Exists(targetFile)) && item.Bmp != null)
        {
            targetFile = await Exporter.SaveBitmapToTempAsync(item.Bmp, cfg);
            if (!string.IsNullOrEmpty(targetFile))
                item.TempPath = targetFile;
        }

        if (!string.IsNullOrEmpty(targetFile) && File.Exists(targetFile))
        {
            try
            {
                if (act == 3)
                    Process.Start(new ProcessStartInfo { FileName = extExe, Arguments = $"\"{targetFile}\"", UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo(targetFile) { UseShellExecute = true });
            }
            catch { }
        }

        BeginDismissItem(item, fast: true);
    }
}
