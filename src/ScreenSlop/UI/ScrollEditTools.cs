using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

using ScreenSlop.Annotations;
using ScreenSlop.Capture;
using ScreenSlop.Config;
using ScreenSlop.Native;

namespace ScreenSlop.UI;

public partial class ScrollEditWin
{
	private static readonly SolidColorBrush DarkActiveBg = Frozen(Color.FromArgb(56, 76, 194, 255));
	private static readonly SolidColorBrush DarkAccentFg = Frozen(Color.FromRgb(76, 194, 255));
	private static readonly SolidColorBrush LightActiveBg = Frozen(Color.FromArgb(36, 0, 120, 212));
	private static readonly SolidColorBrush LightAccentFg = Frozen(Color.FromRgb(0, 120, 212));

	private bool _propLogicalOpen;
	private int _propAnimTok;
	private bool _deleteArmed;
	private DispatcherTimer? _deleteArmTimer;
	private bool _exportClosing;

	private void DismissAfterToastFirstFrame()
	{
		CloakAndHideImmediate();
		Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
		{
			try { Close(); } catch { }
		}));
	}

	public void ApplyEditorTheme(bool dark)
	{
		_isDark = dark;
		SyncDwmTitlebar(dark);
		RefreshToolVisuals();
		BuildColorSwatches(animate: false);
	}

	public void ApplyLang()
	{
		Title = Locale.Text("ScreenSlop 图像编辑", "ScreenSlop Image Editor");
		BtPan.ToolTip = Locale.Text("抓手平移与选择 (V / 按住空格)", "Hand Pan & Select (V / Hold Space)");
		BtCrop.ToolTip = Locale.Text("二次裁剪 (C)", "Crop (C)");

		BtRect.ToolTip = Locale.Text("矩形 (R)", "Rectangle (R)");
		BtEllipse.ToolTip = Locale.Text("椭圆 (E)", "Ellipse (E)");
		BtArrow.ToolTip = Locale.Text("箭头 (A)", "Arrow (A)");
		BtLine.ToolTip = Locale.Text("直线 (L)", "Line (L)");
		BtPen.ToolTip = Locale.Text("画笔 (P)", "Pen (P)");
		BtMarker.ToolTip = Locale.Text("荧光笔 (H)", "Highlighter (H)");
		BtText.ToolTip = Locale.Text("文字 (T)", "Text (T)");
		BtMosaic.ToolTip = Locale.Text("马赛克 (M)", "Mosaic (M)");

		BtUndo.ToolTip = Locale.Text("撤销 (Ctrl+Z)", "Undo (Ctrl+Z)");
		BtRedo.ToolTip = Locale.Text("重做 (Ctrl+Y)", "Redo (Ctrl+Y)");

		BtPin.ToolTip = Locale.Text("贴为磁贴 (F3)", "Pin as Sticker (F3)");
		BtCopyOnly.ToolTip = Locale.Text("复制到剪贴板 (Ctrl+C)", "Copy to Clipboard (Ctrl+C)");
		BtSaveAs.ToolTip = Locale.Text("另存为 (Ctrl+S)", "Save As (Ctrl+S)");
		BtQuickSave.ToolTip = Locale.Text("快速保存", "Quick Save");
		BtDelete.ToolTip = Locale.Text("删除截图", "Delete Screenshot");
		TxtDeleteConfirm.Text = Locale.Text("确认删除", "Confirm Delete");
		if (_deleteArmed)
			DisarmDeleteConfirm(animate: false);
		BtDone.ToolTip = Locale.Text("完成并关闭 (Enter)", "Done & Close (Enter)");
		TxtDone.Text = Locale.Text("完成", "Done");

		TxtApplyCrop.Text = Locale.Text("应用裁剪", "Apply Crop");
		TxtCancelCrop.Text = Locale.Text("取消", "Cancel");

		BtMosPixel.ToolTip = Locale.Text("像素块马赛克", "Pixelate Mosaic");
		BtMosGauss.ToolTip = Locale.Text("高斯模糊", "Gaussian Blur");
		BtMosSmudge.ToolTip = Locale.Text("涂抹模糊（顺拖动方向推色揉混）", "Smudge Blur (Finger-smear along stroke)");
		BtMosBrush.ToolTip = Locale.Text("画笔涂抹区域", "Brush Stroke");
		BtMosRect.ToolTip = Locale.Text("矩形框选区域", "Rectangle Area");

		string mosBrushTip = Locale.Text("涂抹笔刷粗细", "Brush Size");
		SldMosBrush.ToolTip = mosBrushTip;
		TxtMosBrush.ToolTip = mosBrushTip;
		SyncMosaicStrengthTooltip();

		BtFitWidth.Content = Locale.Text("适应宽度", "Fit Width");
		BtFitWidth.ToolTip = Locale.Text("缩放至窗口宽度", "Fit image width to window");
		BtFitAll.Content = Locale.Text("完整显示", "Fit All");
		BtFitAll.ToolTip = Locale.Text("缩放至窗口完整可见", "Fit entire image in window");
		BtZoomOut.ToolTip = Locale.Text("缩小 (Ctrl+-)", "Zoom Out (Ctrl+-)");
		BtZoomIn.ToolTip = Locale.Text("放大 (Ctrl++)", "Zoom In (Ctrl++)");
		BtZoomReset.ToolTip = Locale.Text("恢复 100% 原始比例 (Ctrl+0)", "Reset to 100% 1:1 (Ctrl+0)");
	}

	private void SetupToolsUi()
	{
		BtPan.Click += (_, _) => { ExitCropMode(); SelectTool(ToolKind.None, toggleOff: false); };
		BtCrop.Click += (_, _) => ToggleCropMode();

		BtRect.Click += (_, _) => SelectTool(ToolKind.Rect);
		BtEllipse.Click += (_, _) => SelectTool(ToolKind.Ellipse);
		BtArrow.Click += (_, _) => SelectTool(ToolKind.Arrow);
		BtLine.Click += (_, _) => SelectTool(ToolKind.Line);
		BtPen.Click += (_, _) => SelectTool(ToolKind.Pen);
		BtMarker.Click += (_, _) => SelectTool(ToolKind.Marker);
		BtText.Click += (_, _) => SelectTool(ToolKind.Text);
		BtMosaic.Click += (_, _) => SelectTool(ToolKind.Mosaic);

		BtApplyCrop.Click += (_, _) => ApplyCrop();
		BtCancelCrop.Click += (_, _) => ExitCropMode();

		BtUndo.Click += (_, _) => DoUndo();
		BtRedo.Click += (_, _) => DoRedo();

		BtPin.Click += (_, _) => PinFromEditorAndClose();
		BtCopyOnly.Click += (_, _) => CopyOnly();
		BtSaveAs.Click += async (_, _) => await SaveAsAsync();
		BtQuickSave.Click += async (_, _) => await QuickSaveAndCloseAsync();
		BtDelete.Click += async (_, _) => await OnDeleteClickedAsync();
		BtDone.Click += async (_, _) => await DoneAndCloseAsync();

		PreviewMouseDown += (_, _) =>
		{
			if (_deleteArmed && !BtDelete.IsMouseOver)
				DisarmDeleteConfirm(animate: true);
		};
		Deactivated += (_, _) =>
		{
			if (_deleteArmed)
				DisarmDeleteConfirm(animate: false);
		};

		BtFontDec.Click += (_, _) => SetFontSz(Math.Max(10, _fontSz - 2));
		BtFontInc.Click += (_, _) => SetFontSz(Math.Min(128, _fontSz + 2));

		BtMosPixel.Click += (_, _) => SelectMosaicKind(MosKind.Pixel);
		BtMosGauss.Click += (_, _) => SelectMosaicKind(MosKind.Gaussian);
		BtMosSmudge.Click += (_, _) => SelectMosaicKind(MosKind.Smudge);
		BtMosBrush.Click += (_, _) => { _mosRect = false; RefreshToolVisuals(); Focus(); };
		BtMosRect.Click += (_, _) => { _mosRect = true; RefreshToolVisuals(); Focus(); };

		BtFitWidth.Click += (_, _) => FitToWidth();
		BtFitAll.Click += (_, _) => FitToWindow();
		BtZoomOut.Click += (_, _) => SetZoom(_zoom / 1.20, null);
		BtZoomIn.Click += (_, _) => SetZoom(_zoom * 1.20, null);
		BtZoomReset.Click += (_, _) => SetZoom(1.0, null);

		SldZoom.ValueChanged += (_, e) =>
		{
			if (_syncingZoom) return;
			double v = e.NewValue;
			foreach (int sp in ZoomSnaps)
			{
				if (Math.Abs(v - sp) <= 4.0) { v = sp; break; }
			}
			SetZoom(v / 100.0, null);
		};

		AnnotUi.WireSnapPair(SldStroke, TxtStroke, AnnotUi.StrokeSnaps, 0.85, 1, 128, () => _strokeW, ApplyStrokeW, PushUndoIfActive);
		AnnotUi.WireSnapPair(SldMosBrush, TxtMosBrush, AnnotUi.MosBrushSnaps, 1.6, 4, 200, () => _mosBrush, ApplyMosBrush, PushUndoIfActive);
		AnnotUi.WireSnapPair(SldMosBlock, TxtMosBlock, AnnotUi.MosBlockSnaps, 1.1, 2, 128, () => _mosBlock, ApplyMosBlock, PushUndoIfActive);

		SyncPropInputs();
		BuildColorSwatches(animate: false);
		SyncUndoButtons();
	}

	private void PushUndoIfActive()
	{
		if (_active != null && (_active.HasStroke || _active is MosaicAnn))
			PushUndo();
	}

	private bool IsNumBoxFocused()
		=> TxtStroke.IsKeyboardFocusWithin || TxtMosBrush.IsKeyboardFocusWithin || TxtMosBlock.IsKeyboardFocusWithin;

	private void SyncPropInputs()
	{
		AnnotUi.SyncPair(SldStroke, TxtStroke, _strokeW);
		AnnotUi.SyncPair(SldMosBrush, TxtMosBrush, _mosBrush);
		AnnotUi.SyncPair(SldMosBlock, TxtMosBlock, _mosBlock);
		LblFontSz.Text = _fontSz.ToString();

		double d = Math.Clamp(2.5 + _strokeW * 0.48, 3.0, 14.0);
		DotStrokePreview.Width = DotStrokePreview.Height = d;
		double md = Math.Clamp(4.0 + _mosBrush * 0.16, 4.5, 13.5);
		DotMosBrush.Width = DotMosBrush.Height = md;
	}

	private double EffScale() => _shot.Mons.Count > 0 ? _shot.Mons[0].Scale : WinScale();

	private void ApplyStrokeW(int w)
	{
		_strokeW = w;
		SyncPropInputs();
		if (_active != null && _active.HasStroke)
		{
			_active.StrokeW = Math.Max(1, (int) Math.Round(w * EffScale()));
			Repaint();
		}
	}

	private void ApplyMosBrush(int sz)
	{
		_mosBrush = sz;
		SyncPropInputs();
		if (_active is MosaicAnn ma && !ma.IsRect)
		{
			ma.BrushSz = Math.Max(4, (int) Math.Round(sz * EffScale()));
			Repaint();
		}
	}

	private void ApplyMosBlock(int blk)
	{
		_mosBlock = blk;
		if (_active is MosaicAnn ma)
		{
			ma.BlockSz = Math.Max(2, (int) Math.Round(blk * EffScale()));
			Repaint();
		}
	}

	private void SetFontSz(int sz)
	{
		_fontSz = sz;
		LblFontSz.Text = sz.ToString();
		double sc = EffScale();
		if (_active is TextAnn ta)
		{
			PushUndo();
			ta.FontSz = Math.Max(10, (int) Math.Round(sz * sc));
			Repaint();
		}
		if (InlineTxt.Visibility == Visibility.Visible)
			InlineTxt.FontSize = Math.Max(10, (sz * sc) / WinScale());
	}

	private void SyncMosaicStrengthTooltip()
	{
		string tip = _mosKind switch
		{
			MosKind.Gaussian => Locale.Text("高斯模糊强度", "Gaussian Blur Strength"),
			MosKind.Smudge => Locale.Text("涂抹混合强度", "Smudge Strength"),
			_ => Locale.Text("马赛克粒度", "Mosaic Pixel Size")
		};
		SldMosBlock.ToolTip = tip;
		TxtMosBlock.ToolTip = tip;
		ShpMosGrid.Data = _mosKind switch
		{
			MosKind.Gaussian => MosaicAnn.GeoIconGauss,
			MosKind.Smudge => MosaicAnn.GeoIconSmudge,
			_ => MosaicAnn.GeoIconPixel
		};
	}

	private void SelectMosaicKind(MosKind kind)
	{
		_mosKind = kind;
		if (_active is MosaicAnn ma && (kind != MosKind.Smudge || !ma.IsRect))
		{
			PushUndo();
			ma.Kind = kind;
			Repaint();
		}
		RefreshToolVisuals();
		Focus();
	}

	private void LoadPrefs()
	{
		if (App.TryInst == null) return;
		var c = App.TryInst.Config;
		try { if (ColorConverter.ConvertFromString(c.ColorHex) is Color col) _curColor = col; } catch { }
		_strokeW = Math.Clamp(c.StrokeW, 1, 128);
		_fontSz = Math.Clamp(c.FontSz, 10, 128);
		_mosBrush = Math.Clamp(c.MosaicBrush, 4, 200);
		_mosBlock = Math.Clamp(c.MosaicBlock, 2, 128);
		_mosKind = (MosKind) Math.Clamp(c.MosaicKind, 0, 2);
		_mosRect = c.MosaicRectMode;
	}

	private void SelectTool(ToolKind tk, bool toggleOff = true)
	{
		CommitInlineText();
		if (_cropping) _cropping = false;
		_tool = (toggleOff && _tool == tk) ? ToolKind.None : tk;
		_active = null;
		RefreshToolVisuals();
		UpdateInfoText();
		Repaint();
		Focus();
	}

	private void ToggleCropMode()
	{
		CommitInlineText();
		if (_cropping)
		{
			ExitCropMode();
			return;
		}
		_tool = ToolKind.None;
		_active = null;
		_cropping = true;
		_crop = new PxRect(0, 0, _shot.W, _shot.H);
		RefreshToolVisuals();
		UpdateInfoText();
		Repaint();
		Focus();
	}

	private void ExitCropMode()
	{
		if (!_cropping) return;
		_cropping = false;
		RefreshToolVisuals();
		UpdateInfoText();
		Repaint();
	}

	private unsafe void ApplyCrop()
	{
		if (!_cropping) return;
		var rc = _crop.Clamp(_shot.W, _shot.H);
		if (rc.W < 8 || rc.H < 8 || (rc.X == 0 && rc.Y == 0 && rc.W == _shot.W && rc.H == _shot.H))
		{
			ExitCropMode();
			return;
		}

		PushUndo();

		int cw = rc.W, ch = rc.H;
		IntPtr hMon = _shot.Mons.Count > 0 ? _shot.Mons[0].Handle : IntPtr.Zero;
		byte* srcOrigin = _shot.PixelPtr + (long) rc.Y * _shot.PixelStride + (rc.X << 2);
		var croppedHdr = _shot.CropHdrCopy(rc, out int cHdrStride);
		float sdrW = _shot.HdrSdrWhite;
		_shot = Shot.FromStandalonePtr(srcOrigin, cw, ch, _shot.PixelStride, _shot.Vx + rc.X, _shot.Vy + rc.Y, EffScale(), hMon,
			ownedHdr: croppedHdr, hdrStride: cHdrStride, hdrSdrWhite: sdrW);
		foreach (var it in _items)
			it.MoveBy(-rc.X, -rc.Y);

		_cropping = false;
		_crop = new PxRect(0, 0, cw, ch);
		RefreshCanvasMetrics();
		RefreshToolVisuals();
	}

	private void PushUndo()
	{
		_undo.Push(new HistEntry(_shot, _items.Select(i => i.Clone()).ToList()));
		_redo.Clear();
		SyncUndoButtons();
	}

	private void DoUndo()
	{
		CommitInlineText();
		if (_undo.Count == 0) return;
		_redo.Push(new HistEntry(_shot, _items.Select(i => i.Clone()).ToList()));
		var prev = _undo.Pop();
		_shot = prev.Shot;
		_items.Clear();
		_items.AddRange(prev.Items);
		_active = null;
		_cropping = false;
		_crop = new PxRect(0, 0, _shot.W, _shot.H);
		SyncUndoButtons();
		RefreshCanvasMetrics();
		RefreshToolVisuals();
	}

	private void DoRedo()
	{
		CommitInlineText();
		if (_redo.Count == 0) return;
		_undo.Push(new HistEntry(_shot, _items.Select(i => i.Clone()).ToList()));
		var next = _redo.Pop();
		_shot = next.Shot;
		_items.Clear();
		_items.AddRange(next.Items);
		_active = null;
		_cropping = false;
		_crop = new PxRect(0, 0, _shot.W, _shot.H);
		SyncUndoButtons();
		RefreshCanvasMetrics();
		RefreshToolVisuals();
	}

	private void SyncUndoButtons()
	{
		BtUndo.IsEnabled = _undo.Count > 0;
		BtRedo.IsEnabled = _redo.Count > 0;
	}

	private void SetBtnActive(Button b, bool on, Shape? shp = null, TextBlock? tb = null)
	{
		b.Background = on ? (_isDark ? DarkActiveBg : LightActiveBg) : Brushes.Transparent;
		if (on)
		{
			var acc = _isDark ? DarkAccentFg : LightAccentFg;
			if (shp != null) shp.Stroke = acc;
			if (tb != null) tb.Foreground = acc;
		}
		else
		{
			if (shp != null) shp.SetResourceReference(Shape.StrokeProperty, "TextFillColorPrimaryBrush");
			if (tb != null) tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
		}
	}

	private void RefreshToolVisuals()
	{
		SetBtnActive(BtPan, !_cropping && _tool == ToolKind.None, tb: IcoPan);
		SetBtnActive(BtCrop, _cropping, tb: IcoCrop);
		SetBtnActive(BtRect, !_cropping && _tool == ToolKind.Rect, shp: ShpRect);
		SetBtnActive(BtEllipse, !_cropping && _tool == ToolKind.Ellipse, shp: ShpEllipse);
		SetBtnActive(BtArrow, !_cropping && _tool == ToolKind.Arrow, tb: IcoArrow);
		SetBtnActive(BtLine, !_cropping && _tool == ToolKind.Line, shp: ShpLine);
		SetBtnActive(BtPen, !_cropping && _tool == ToolKind.Pen, tb: IcoPen);
		SetBtnActive(BtMarker, !_cropping && _tool == ToolKind.Marker, tb: IcoMarker);
		SetBtnActive(BtText, !_cropping && _tool == ToolKind.Text, tb: IcoText);
		SetBtnActive(BtMosaic, !_cropping && _tool == ToolKind.Mosaic, tb: IcoMosaic);

		bool wantCrop = _cropping;
		bool wantStroke = false, wantFont = false, wantMos = false, wantCol = false;

		if (!wantCrop)
		{
			if (_active != null)
			{
				if (_active is TextAnn) { wantFont = true; wantCol = true; }
				else if (_active is MosaicAnn ma) { wantMos = true; _mosKind = ma.Kind; if (ma.Kind != MosKind.Smudge) _mosRect = ma.IsRect; }
				else { wantStroke = true; wantCol = true; }
			}
			else if (_tool != ToolKind.None)
			{
				if (_tool == ToolKind.Text) { wantFont = true; wantCol = true; }
				else if (_tool == ToolKind.Mosaic) { wantMos = true; }
				else { wantStroke = true; wantCol = true; }
			}
		}

		PnlCropOpts.Visibility = wantCrop ? Visibility.Visible : Visibility.Collapsed;
		PnlStroke.Visibility = wantStroke ? Visibility.Visible : Visibility.Collapsed;
		PnlFont.Visibility = wantFont ? Visibility.Visible : Visibility.Collapsed;
		PnlMosaic.Visibility = wantMos ? Visibility.Visible : Visibility.Collapsed;
		PnlColors.Visibility = wantCol ? Visibility.Visible : Visibility.Collapsed;
		PropSep.Visibility = ((wantStroke || wantFont) && wantCol) ? Visibility.Visible : Visibility.Collapsed;

		SetBtnActive(BtMosPixel, _mosKind == MosKind.Pixel, shp: ShpMosPixel);
		SetBtnActive(BtMosGauss, _mosKind == MosKind.Gaussian, shp: ShpMosGauss);
		SetBtnActive(BtMosSmudge, _mosKind == MosKind.Smudge, shp: ShpMosSmudge);
		SetBtnActive(BtMosBrush, !_mosRect, shp: ShpMosBrush);
		SetBtnActive(BtMosRect, _mosRect, shp: ShpMosRect);
		PnlMosShape.Visibility = _mosKind != MosKind.Smudge ? Visibility.Visible : Visibility.Collapsed;
		PnlMosBrush.Visibility = (_mosKind == MosKind.Smudge || !_mosRect) ? Visibility.Visible : Visibility.Collapsed;
		SyncMosaicStrengthTooltip();

		SyncPropInputs();

		bool showBar = wantCrop || wantStroke || wantFont || wantMos || wantCol;
		SetPropBarOpen(showBar);
	}

	private void SetPropBarOpen(bool open)
	{
		bool animate = IsLoaded && IsVisible && (App.TryInst?.Config.AnimUi ?? true);
		if (!animate)
		{
			_propLogicalOpen = open;
			_propAnimTok++;
			PropWrap.BeginAnimation(HeightProperty, null);
			PropWrap.BeginAnimation(OpacityProperty, null);
			PropWrap.Height = double.NaN;
			PropWrap.Opacity = open ? 1.0 : 0.0;
			PropWrap.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
			return;
		}

		if (_propLogicalOpen == open && (open == (PropWrap.Visibility == Visibility.Visible)))
			return;

		_propLogicalOpen = open;
		int tok = ++_propAnimTok;
		var ease = Md3DecelEase.Shared;
		double curH = PropWrap.Visibility == Visibility.Visible ? Math.Max(0.0, PropWrap.ActualHeight) : 0.0;
		double curOp = PropWrap.Visibility == Visibility.Visible ? PropWrap.Opacity : 0.0;

		if (open)
		{
			PropWrap.BeginAnimation(HeightProperty, null);
			PropWrap.Height = double.NaN;
			PropWrap.Visibility = Visibility.Visible;
			PropWrap.Measure(new Size(Math.Max(400, ActualWidth), double.PositiveInfinity));
			double targetH = Math.Max(36.0, PropWrap.DesiredSize.Height);

			PropWrap.Height = curH;
			PropWrap.Opacity = curOp;

			var hAnim = new DoubleAnimation(curH, targetH, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
			hAnim.Completed += (_, _) =>
			{
				if (_propAnimTok != tok || !_propLogicalOpen) return;
				PropWrap.BeginAnimation(HeightProperty, null);
				PropWrap.Height = double.NaN;
			};
			PropWrap.BeginAnimation(HeightProperty, hAnim);
			PropWrap.BeginAnimation(OpacityProperty, new DoubleAnimation(curOp, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
		}
		else
		{
			var hAnim = new DoubleAnimation(curH, 0.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease };
			hAnim.Completed += (_, _) =>
			{
				if (_propAnimTok != tok || _propLogicalOpen) return;
				PropWrap.BeginAnimation(HeightProperty, null);
				PropWrap.BeginAnimation(OpacityProperty, null);
				PropWrap.Visibility = Visibility.Collapsed;
				PropWrap.Height = double.NaN;
				PropWrap.Opacity = 0.0;
			};
			PropWrap.BeginAnimation(HeightProperty, hAnim);
			PropWrap.BeginAnimation(OpacityProperty, new DoubleAnimation(curOp, 0.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
		}
	}

	private void BuildColorSwatches(bool animate = true)
	{
		Color accent = _isDark ? Color.FromRgb(76, 194, 255) : Color.FromRgb(0, 120, 212);
		ColorSwatches.Sync(
			PnlColors,
			AnnotUi.Palette,
			_curColor,
			accent,
			Color.FromArgb(100, 128, 128, 128),
			size: 20,
			cornerRadius: 4,
			itemMargin: new Thickness(0, 0, 5, 0),
			canAnimate: () => IsLoaded && IsVisible && PropWrap.Visibility == Visibility.Visible && (App.TryInst?.Config.AnimUi ?? true),
			onPick: c =>
			{
				_curColor = c;
				if (_active != null && _active.HasColor)
				{
					PushUndo();
					_active.Color = c;
					Repaint();
				}
				if (InlineTxt.Visibility == Visibility.Visible)
					InlineTxt.Foreground = Frozen(c);
				if (IsNumBoxFocused()) Focus();
			},
			animate: animate);
	}

	private void SyncFromActive(AnnItem item)
	{
		double sc = EffScale();
		if (item.HasColor) { _curColor = item.Color; BuildColorSwatches(); }
		if (item.HasStroke) _strokeW = Math.Max(1, (int) Math.Round(item.StrokeW / sc));
		if (item is TextAnn ta) _fontSz = Math.Max(10, (int) Math.Round(ta.FontSz / sc));
		if (item is MosaicAnn ma)
		{
			_mosKind = ma.Kind;
			_mosBlock = Math.Max(2, (int) Math.Round(ma.BlockSz / sc));
			if (!ma.IsRect) _mosBrush = Math.Max(4, (int) Math.Round(ma.BrushSz / sc));
		}
		SyncPropInputs();
	}

	private AnnItem? CreateNewItem(int x, int y)
	{
		double sc = EffScale();
		int sw = Math.Max(1, (int) Math.Round(_strokeW * sc));
		return _tool switch
		{
			ToolKind.Rect => new BoxAnn(false, x, y, _curColor, sw),
			ToolKind.Ellipse => new BoxAnn(true, x, y, _curColor, sw),
			ToolKind.Arrow => new LineAnn(true, x, y, _curColor, sw),
			ToolKind.Line => new LineAnn(false, x, y, _curColor, sw),
			ToolKind.Pen => new StrokeAnn(false, x, y, _curColor, sw),
			ToolKind.Marker => new StrokeAnn(true, x, y, _curColor, sw),
			ToolKind.Mosaic => new MosaicAnn(_mosKind, _mosRect, x, y,
				Math.Max(4, (int) Math.Round(_mosBrush * sc)),
				Math.Max(2, (int) Math.Round(_mosBlock * sc))),
			_ => null
		};
	}

	private void OpenInlineText(int pxX, int pxY, TextAnn? existing)
	{
		CommitInlineText();
		double ws = WinScale();
		int effFontPx = existing != null ? existing.FontSz : (int) Math.Round(_fontSz * EffScale());

		_editingTxt = existing;
		_txtPxX = pxX;
		_txtPxY = pxY;
		if (existing != null) _items.Remove(existing);

		InlineTxt.Text = existing?.Text ?? "";
		InlineTxt.Foreground = Frozen(existing?.Color ?? _curColor);
		InlineTxt.FontSize = Math.Max(10, effFontPx / ws);
		Canvas.SetLeft(InlineTxt, pxX / ws);
		Canvas.SetTop(InlineTxt, pxY / ws);
		InlineTxt.Visibility = Visibility.Visible;
		Repaint();
		InlineTxt.Focus();
		InlineTxt.CaretIndex = InlineTxt.Text.Length;
	}

	private void CommitInlineText()
	{
		if (InlineTxt.Visibility != Visibility.Visible) return;
		string txt = InlineTxt.Text.TrimEnd('\r', '\n');
		InlineTxt.Visibility = Visibility.Collapsed;

		if (!string.IsNullOrWhiteSpace(txt))
		{
			PushUndo();
			int pxFont = Math.Max(10, (int) Math.Round(InlineTxt.FontSize * WinScale()));
			Color col = (InlineTxt.Foreground as SolidColorBrush)?.Color ?? _curColor;
			_items.Add(new TextAnn(_txtPxX, _txtPxY, txt, col, pxFont));
		}
		else if (_editingTxt != null)
		{
			PushUndo();
		}
		_editingTxt = null;
		InlineTxt.Text = "";
	}

	private void CancelInlineText()
	{
		if (InlineTxt.Visibility != Visibility.Visible) return;
		InlineTxt.Visibility = Visibility.Collapsed;
		if (_editingTxt != null) _items.Add(_editingTxt);
		_editingTxt = null;
		InlineTxt.Text = "";
		Repaint();
	}

	protected override void OnPreviewKeyUp(KeyEventArgs e)
	{
		base.OnPreviewKeyUp(e);
		if (e.Key == Key.Space && _spaceHeld)
		{
			_spaceHeld = false;
			UpdateStageCursor(StageToPx(Mouse.GetPosition(ZoomStage)));
		}
	}

	protected override async void OnPreviewKeyDown(KeyEventArgs e)
	{
		Key k = e.Key == Key.System ? e.SystemKey : (e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key);
		ModifierKeys mods = Keyboard.Modifiers;
		bool ctrl = mods.HasFlag(ModifierKeys.Control);
		bool shift = mods.HasFlag(ModifierKeys.Shift);

		if (InlineTxt.Visibility == Visibility.Visible && InlineTxt.IsKeyboardFocusWithin)
		{
			if (k == Key.Escape) { CancelInlineText(); Focus(); e.Handled = true; }
			else if (k == Key.Enter && ctrl) { CommitInlineText(); Focus(); Repaint(); e.Handled = true; }
			return;
		}

		if (IsNumBoxFocused())
		{
			if (k is Key.Enter or Key.Escape) { Focus(); e.Handled = true; }
			return;
		}

		if (k == Key.Space && !ctrl)
		{
			_spaceHeld = true;
			ZoomStage.Cursor = Cursors.Hand;
			e.Handled = true;
			return;
		}

		if (ctrl)
		{
			if (k == Key.Z) { if (shift) DoRedo(); else DoUndo(); e.Handled = true; return; }
			if (k == Key.Y) { DoRedo(); e.Handled = true; return; }
			if (k == Key.C) { CopyOnly(); e.Handled = true; return; }
			if (k == Key.S) { await SaveAsAsync(); e.Handled = true; return; }
			if (k is Key.D0 or Key.NumPad0) { SetZoom(1.0, null); e.Handled = true; return; }
			if (k is Key.OemPlus or Key.Add) { SetZoom(_zoom * 1.20, null); e.Handled = true; return; }
			if (k is Key.OemMinus or Key.Subtract) { SetZoom(_zoom / 1.20, null); e.Handled = true; return; }
			return;
		}

		if (k == Key.Escape)
		{
			if (_deleteArmed) { DisarmDeleteConfirm(animate: true); e.Handled = true; return; }
			if (_cropping) { ExitCropMode(); e.Handled = true; return; }
			if (_active != null || _tool != ToolKind.None)
			{
				_active = null;
				_tool = ToolKind.None;
				RefreshToolVisuals();
				Repaint();
				e.Handled = true;
				return;
			}
			Close();
			e.Handled = true;
			return;
		}

		if (k == Key.Enter)
		{
			if (_cropping) { ApplyCrop(); e.Handled = true; return; }
			await DoneAndCloseAsync();
			e.Handled = true;
			return;
		}

		if (k is Key.Delete or Key.Back && _active != null)
		{
			PushUndo();
			_items.Remove(_active);
			_active = null;
			RefreshToolVisuals();
			Repaint();
			e.Handled = true;
			return;
		}

		if (k == Key.F3) { PinFromEditorAndClose(); e.Handled = true; return; }
		if (k == Key.V) { ExitCropMode(); SelectTool(ToolKind.None, toggleOff: false); e.Handled = true; return; }
		if (k == Key.C) { ToggleCropMode(); e.Handled = true; return; }

		ToolKind? tk = k switch
		{
			Key.R => ToolKind.Rect,
			Key.E => ToolKind.Ellipse,
			Key.A => ToolKind.Arrow,
			Key.L => ToolKind.Line,
			Key.P => ToolKind.Pen,
			Key.H => ToolKind.Marker,
			Key.T => ToolKind.Text,
			Key.M => ToolKind.Mosaic,
			_ => null
		};
		if (tk.HasValue)
		{
			SelectTool(tk.Value);
			e.Handled = true;
		}
	}

	private PxRect ActiveExportRect()
		=> _cropping && _crop.W >= 4 && _crop.H >= 4 ? _crop.Clamp(_shot.W, _shot.H) : new PxRect(0, 0, _shot.W, _shot.H);

	private PxRect GetVisibleExportGlobalRect(PxRect exportPx)
	{
		try
		{
			if (PresentationSource.FromVisual(Surface) != null && PresentationSource.FromVisual(CanvasScroll) != null)
			{
				double ws = WinScale();
				Point p0 = Surface.PointToScreen(new Point(exportPx.X / ws, exportPx.Y / ws));
				Point p1 = Surface.PointToScreen(new Point((exportPx.X + Math.Max(1, exportPx.W)) / ws, (exportPx.Y + Math.Max(1, exportPx.H)) / ws));
				int ix0 = (int) Math.Round(Math.Min(p0.X, p1.X));
				int iy0 = (int) Math.Round(Math.Min(p0.Y, p1.Y));
				int ix1 = (int) Math.Round(Math.Max(p0.X, p1.X));
				int iy1 = (int) Math.Round(Math.Max(p0.Y, p1.Y));

				var vpRc = ScreenRectOf(CanvasScroll, CanvasScroll.ViewportWidth, CanvasScroll.ViewportHeight);
				int cl = Math.Max(ix0, vpRc.X);
				int ct = Math.Max(iy0, vpRc.Y);
				int cr = Math.Min(ix1, vpRc.X + vpRc.W);
				int cb = Math.Min(iy1, vpRc.Y + vpRc.H);
				if (cr - cl >= 16 && cb - ct >= 16)
					return new PxRect(cl, ct, cr - cl, cb - ct);
				if (!vpRc.Empty)
					return vpRc;
			}
		}
		catch { }

		if (_hwnd != IntPtr.Zero && Win32.GetWindowRect(_hwnd, out var wRc) && wRc.W > 16 && wRc.H > 16)
			return new PxRect(wRc.Left, wRc.Top, wRc.W, wRc.H);

		return default;
	}

	private void CloakAndHideImmediate()
	{
		if (_hwnd != IntPtr.Zero)
		{
			int dis = 1;
			Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, ref dis, sizeof(int));
			Win32.SetCloak(_hwnd, true);
		}
		Hide();
	}

	private void PinFromEditorAndClose()
	{
		CommitInlineText();
		var rc = ActiveExportRect();
		var startRc = GetVisibleExportGlobalRect(rc);
		var bmp = Exporter.RenderIndependentBitmap(_shot, rc, _items);
		var hdr = Exporter.ExtractHdr(_shot, rc, _items, out int hdrStride, out float hdrSdrW);
		var meta = _shot.BuildMeta(rc.W, rc.H, rc);

		CloakAndHideImmediate();
		if (App.TryInst != null)
			Sfx.Play(App.TryInst.Config.SfxDone, App.TryInst.Config.SfxDoneVol);
		try
		{
			StickerWin.Spawn(bmp, startRc, new Vector(0, -1), fromToast: true, meta: meta, hdrRaw: hdr, hdrStride: hdrStride, hdrSdrWhite: hdrSdrW);
		}
		finally
		{
			hdr?.Dispose();
		}
		Close();
	}

	private void CopyOnly()
	{
		CommitInlineText();
		Exporter.CopyCapture(_shot, ActiveExportRect(), _items);
		if (App.TryInst != null)
			Sfx.Play(App.TryInst.Config.SfxDone, App.TryInst.Config.SfxDoneVol);
	}

	private Task DoneAndCloseAsync()
	{
		if (_exportClosing) return Task.CompletedTask;
		_exportClosing = true;
		RootGrid.IsHitTestVisible = false;

		CommitInlineText();
		var shot = _shot;
		var rc = ActiveExportRect();
		var origin = GetVisibleExportGlobalRect(rc);
		var items = _items.ToList();
		var cfg = App.Inst.Config;
		_ = Exporter.DirectOutputAsync(shot, rc, items, cfg, allowFlash: false, toastOriginOverride: origin, onToastFirstFrame: DismissAfterToastFirstFrame);
		return Task.CompletedTask;
	}

	private Task QuickSaveAndCloseAsync()
	{
		if (_exportClosing) return Task.CompletedTask;
		_exportClosing = true;
		RootGrid.IsHitTestVisible = false;

		CommitInlineText();
		var shot = _shot;
		var rc = ActiveExportRect();
		var origin = GetVisibleExportGlobalRect(rc);
		var items = _items.ToList();
		var cfg = App.Inst.Config;
		_ = Exporter.QuickSaveOutputAsync(shot, rc, items, cfg, allowFlash: false, toastOriginOverride: origin, onToastFirstFrame: DismissAfterToastFirstFrame);
		return Task.CompletedTask;
	}

	private async Task OnDeleteClickedAsync()
	{
		if (!_deleteArmed)
		{
			ArmDeleteConfirm();
			return;
		}

		_deleteArmTimer?.Stop();
		_deleteArmed = false;
		Hide();

		string path = _linkedFilePath;
		if (string.IsNullOrEmpty(path) && _linkedSaveTask != null)
		{
			try { path = await _linkedSaveTask; }
			catch { }
		}

		if (!string.IsNullOrEmpty(path) && File.Exists(path))
		{
			try { Win32.MoveToRecycleBin(path); }
			catch { }
		}

		Close();
	}

	private void ArmDeleteConfirm()
	{
		_deleteArmed = true;
		BtDelete.Tag = "Armed";

		TxtDeleteConfirm.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		double targetW = Math.Ceiling(TxtDeleteConfirm.DesiredSize.Width) + 2.0;

		WrapDeleteConfirm.BeginAnimation(WidthProperty, null);
		WrapDeleteConfirm.BeginAnimation(OpacityProperty, null);
		if (App.TryInst?.Config.AnimUi ?? true)
		{
			var dur = TimeSpan.FromMilliseconds(190);
			var ease = Md3DecelEase.Shared;
			WrapDeleteConfirm.BeginAnimation(WidthProperty, new DoubleAnimation(WrapDeleteConfirm.ActualWidth, targetW, dur) { EasingFunction = ease });
			WrapDeleteConfirm.BeginAnimation(OpacityProperty, new DoubleAnimation(WrapDeleteConfirm.Opacity, 1.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
		}
		else
		{
			WrapDeleteConfirm.Width = targetW;
			WrapDeleteConfirm.Opacity = 1.0;
		}

		_deleteArmTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.0) };
		_deleteArmTimer.Stop();
		_deleteArmTimer.Tick -= OnDeleteArmTimeout;
		_deleteArmTimer.Tick += OnDeleteArmTimeout;
		_deleteArmTimer.Start();
	}

	private void OnDeleteArmTimeout(object? sender, EventArgs e)
		=> DisarmDeleteConfirm(animate: true);

	private void DisarmDeleteConfirm(bool animate)
	{
		_deleteArmTimer?.Stop();
		if (!_deleteArmed && BtDelete.Tag == null) return;
		_deleteArmed = false;
		BtDelete.Tag = null;

		WrapDeleteConfirm.BeginAnimation(WidthProperty, null);
		WrapDeleteConfirm.BeginAnimation(OpacityProperty, null);
		if (animate && (App.TryInst?.Config.AnimUi ?? true))
		{
			var dur = TimeSpan.FromMilliseconds(160);
			var ease = Md3DecelEase.Shared;
			WrapDeleteConfirm.BeginAnimation(WidthProperty, new DoubleAnimation(WrapDeleteConfirm.ActualWidth, 0.0, dur) { EasingFunction = ease });
			WrapDeleteConfirm.BeginAnimation(OpacityProperty, new DoubleAnimation(WrapDeleteConfirm.Opacity, 0.0, TimeSpan.FromMilliseconds(110)) { EasingFunction = ease });
		}
		else
		{
			WrapDeleteConfirm.Width = 0.0;
			WrapDeleteConfirm.Opacity = 0.0;
		}
	}

	private Task SaveAsAsync()
	{
		if (_exportClosing) return Task.CompletedTask;
		CommitInlineText();

		var cfg = App.Inst.Config;
		var expRc = ActiveExportRect();
		var meta = _shot.BuildMeta(expRc.W, expRc.H, expRc);
		string? path = AnnotUi.PickSavePath(this, cfg, meta, Locale.Text("另存长图", "Save Scroll Capture As"));
		if (string.IsNullOrWhiteSpace(path) || _exportClosing)
			return Task.CompletedTask;

		_exportClosing = true;
		RootGrid.IsHitTestVisible = false;

		var shot = _shot;
		var rc = ActiveExportRect();
		var origin = GetVisibleExportGlobalRect(rc);
		var items = _items.ToList();
		_ = Exporter.SaveAsOutputAsync(shot, rc, items, path, cfg, allowFlash: false, toastOriginOverride: origin, onToastFirstFrame: DismissAfterToastFirstFrame);
		return Task.CompletedTask;
	}
}
