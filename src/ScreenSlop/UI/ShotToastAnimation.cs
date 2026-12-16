using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

using ScreenSlop.Native;

namespace ScreenSlop.UI;

// Hardware D3D9 ps_2_0 additive + exposure brighten shader (premultiplied RGBA safe for rounded-corner clips):
//   add  = amount * (0.35 + 0.65 * amount) * a
//   gain = 1.0 + 1.10 * amount
//   rgb  = min(a, rgb * gain + add)
internal sealed class BrightenEffect : ShaderEffect
{
	private static readonly PixelShader SharedShader = LoadShader();

	public static readonly DependencyProperty InputProperty =
		RegisterPixelShaderSamplerProperty(nameof(Input), typeof(BrightenEffect), 0);

	public static readonly DependencyProperty AmountProperty =
		DependencyProperty.Register(nameof(Amount), typeof(double), typeof(BrightenEffect),
			new UIPropertyMetadata(0.0, PixelShaderConstantCallback(0)));

	private static PixelShader LoadShader()
	{
		byte[] bc = Convert.FromBase64String(
			"AAL///7/LABDVEFCHAAAAIMAAAAAAv//AgAAABwAAAAAAQAAfAAAAEQAAAACAAAAAQACAEwAAAAAAAAAXAAAAAMAAAABAAIAbAAAAAAAAABh" +
			"bW91bnQAqwAAAwABAAEAAQAAAAAAAABpbXBsaWNpdElucHV0AKurBAAMAAEAAQABAAAAAAAAAHBzXzJfMABNaWNyb3NvZnQgKFIpIEhMU0wg" +
			"U2hhZGVyIENvbXBpbGVyIDEwLjEAq1EAAAUBAA+gZmYmPzMzsz7NzIw/AACAPx8AAAIAAACAAAADsB8AAAIAAACQAAgPoEIAAAMAAA+AAADk" +
			"sAAI5KABAAACAQAPgAEA5KAEAAAEAQAEgAAAAKABAKqAAQD/gAQAAAQBAAGAAAAAoAEAAIABAFWABQAAAwEAAYABAACAAAAAoAUAAAMBAAGA" +
			"AAD/gAEAAIAEAAAEAAAHgAAA5IABAKqAAQAAgAoAAAMBAAeAAADkgAAA/4ABAAACAQAIgAAA/4ABAAACAAgPgAEA5ID//wAA");
		var ps = new PixelShader();
		ps.SetStreamSource(new MemoryStream(bc, writable: false));
		ps.Freeze();
		return ps;
	}

	public BrightenEffect()
	{
		PixelShader = SharedShader;
		UpdateShaderValue(InputProperty);
		UpdateShaderValue(AmountProperty);
	}

	public Brush Input
	{
		get => (Brush) GetValue(InputProperty);
		set => SetValue(InputProperty, value);
	}

	public double Amount
	{
		get => (double) GetValue(AmountProperty);
		set => SetValue(AmountProperty, value);
	}
}

internal sealed partial class ShotToastWin
{
	private void StartIosAnim(ToastItem item, Win32.MONITORINFO mi, double ws, bool wasEmpty, Action? onFirstFrame = null)
	{
		double monW = Math.Max(16, mi.rcMonitor.W / ws);
		double monH = Math.Max(16, mi.rcMonitor.H / ws);
		double srcX = (item.GlobalSrc.X - mi.rcMonitor.Left) / ws;
		double srcY = (item.GlobalSrc.Y - mi.rcMonitor.Top) / ws;
		double srcW = Math.Clamp(item.GlobalSrc.W / ws, 16, monW);
		double srcH = Math.Clamp(item.GlobalSrc.H / ws, 16, monH);

		double startCx = Math.Clamp(srcX + srcW * 0.5, 0, monW);
		double startCy = Math.Clamp(srcY + srcH * 0.5, 0, monH);
		double endCx = item.BaseX + item.EffW * 0.5;
		double endCy = item.BaseY + item.EffH * 0.5;

		double startSx = srcW / Math.Max(1, item.EffW);
		double startSy = srcH / Math.Max(1, item.EffH);

		item.AnimSc.ScaleX = startSx;
		item.AnimSc.ScaleY = startSy;
		item.AnimTr.X = startCx - endCx;
		item.AnimTr.Y = startCy - endCy;

		if (wasEmpty || onFirstFrame != null)
		{
			_root.UpdateLayout();
			Win32.SetCloak(_hwnd, false);
		}

		var flyDelay = (item.UseFlash || onFirstFrame != null) ? TimeSpan.FromMilliseconds(16) : (TimeSpan?) null;
		var flyDur = TimeSpan.FromMilliseconds(440);
		var stdDecel = Md3StdDecelEase.Shared;

		item.PendingFirstFrameHandoff = onFirstFrame;

		item.AnimSc.BeginAnimation(ScaleTransform.ScaleXProperty,
			new DoubleAnimation(startSx, 1.0, flyDur) { BeginTime = flyDelay, EasingFunction = stdDecel });
		item.AnimSc.BeginAnimation(ScaleTransform.ScaleYProperty,
			new DoubleAnimation(startSy, 1.0, flyDur) { BeginTime = flyDelay, EasingFunction = stdDecel });
		item.AnimTr.BeginAnimation(TranslateTransform.XProperty,
			new DoubleAnimation(startCx - endCx, 0.0, flyDur) { BeginTime = flyDelay, EasingFunction = stdDecel });
		var flyY = new DoubleAnimation(startCy - endCy, 0.0, flyDur) { BeginTime = flyDelay, EasingFunction = stdDecel };
		flyY.Completed += (_, _) =>
		{
			item.FlushFirstFrameHandoff();
			if (item.Closing || item.FlyInInterrupted) return;
			item.Card.CacheMode = null;
			OnItemLanded(item, 2900, promoteHighQualityNow: !item.UseFlash);
		};
		item.AnimTr.BeginAnimation(TranslateTransform.YProperty, flyY);

		if (item.UseFlash)
		{
			item.OuterBorderBrush?.BeginAnimation(Brush.OpacityProperty,
				new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(360))
				{
					BeginTime = TimeSpan.FromMilliseconds(90),
					EasingFunction = stdDecel
				});

			StartExposureAndFocus(item, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(640));
		}
		else
		{
			var rimAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(240))
			{
				BeginTime = TimeSpan.FromMilliseconds(25),
				EasingFunction = stdDecel
			};
			item.RimBgBrush?.BeginAnimation(Brush.OpacityProperty, rimAnim);
			item.OuterBorderBrush?.BeginAnimation(Brush.OpacityProperty, rimAnim);
		}

		if (onFirstFrame != null)
		{
			int warmup = 0;
			void OnFirstRender(object? s, EventArgs e)
			{
				if (item.PendingFirstFrameHandoff == null)
				{
					CompositionTarget.Rendering -= OnFirstRender;
					return;
				}
				if (++warmup < 2) return;
				CompositionTarget.Rendering -= OnFirstRender;
				item.FlushFirstFrameHandoff();
			}
			CompositionTarget.Rendering += OnFirstRender;
		}
	}

	private static void StartExposureAndFocus(ToastItem item, TimeSpan lead, TimeSpan duration)
	{
		if (item.ImgVisual is not { Parent: Canvas host, Effect: BlurEffect blur } img) return;

		// WPF truncates Gaussian radii to integers; blend adjacent integer kernels for sub-pixel smooth focus roll-off
		double start = Math.Floor(blur.Radius);
		var next = blur.Clone();
		var layer = new Image
		{
			Source = img.Source,
			Width = img.Width,
			Height = img.Height,
			Stretch = img.Stretch,
			Effect = next,
			Opacity = 0,
			SnapsToDevicePixels = false,
			IsHitTestVisible = false
		};
		RenderOptions.SetBitmapScalingMode(layer, BitmapScalingMode.Linear);
		Canvas.SetLeft(layer, Canvas.GetLeft(img));
		Canvas.SetTop(layer, Canvas.GetTop(img));
		host.Children.Insert(host.Children.IndexOf(img) + 1, layer);
		item.FocusBlendLayer = layer;

		var timeline = new ParallelTimeline(lead, duration);
		timeline.CurrentTimeInvalidated += (sender, _) =>
		{
			if (sender is not Clock { CurrentProgress: double t } || item.Closing) return;

			double rem = Math.Clamp(1.0 - t, 0.0, 1.0);

			// Pure continuous deceleration for both additive brighten and Gaussian blur on the exact same clock
			if (item.BrightenFx != null)
				item.BrightenFx.Amount = Math.Pow(rem, 2.4);

			double radius = start * rem * rem * rem;
			if (radius > 2.0)
			{
				double lo = Math.Floor(radius);
				if (blur.Radius != lo)
				{
					blur.Radius = lo;
					next.Radius = lo + 1.0;
				}
				layer.Opacity = radius - lo;
			}
			else
			{
				// Finish on the unfiltered thumbnail so detaching Effect at t=1 causes zero sharpness pop
				if (layer.Effect != null)
				{
					blur.Radius = 2.0;
					layer.Effect = null;
					RenderOptions.SetBitmapScalingMode(layer, BitmapScalingMode.HighQuality);
				}
				layer.Opacity = 1.0 - radius * 0.5;
			}
		};
		timeline.RemoveRequested += (_, _) =>
		{
			host.Children.Remove(layer);
			if (ReferenceEquals(item.FocusBlendLayer, layer))
				item.FocusBlendLayer = null;
		};
		timeline.Completed += (_, _) =>
		{
			if (item.Closing || item.FlyInInterrupted) return;
			StopExposureAndFocusImmediate(item);
		};
		item.FocusClock = timeline.CreateClock();
	}

	internal static void StopExposureAndFocusImmediate(ToastItem item)
	{
		var clock = item.FocusClock;
		item.FocusClock = null;
		clock?.Controller?.Remove();

		if (item.FocusBlendLayer is { } layer)
		{
			if (layer.Parent is Panel pnl) pnl.Children.Remove(layer);
			layer.Effect = null;
			layer.Source = null;
			item.FocusBlendLayer = null;
		}
		if (item.ImgVisual != null)
			item.ImgVisual.Effect = null;
		if (item.BrightenHost != null)
			item.BrightenHost.Effect = null;
		item.BrightenFx = null;
		PromoteHighQualityScaling(item);
	}

	private void StartPhotoAnim(ToastItem item, double u, bool wasEmpty, Action? onFirstFrame = null)
	{
		bool fromTop = item.Anchor is 2 or 3 or 5;
		double startY = (fromTop ? -22.0 : 22.0) * u;

		item.Card.Opacity = 0.0;
		item.AnimSc.ScaleX = 0.93;
		item.AnimSc.ScaleY = 0.93;
		item.AnimTr.Y = startY;

		if (wasEmpty)
		{
			_root.UpdateLayout();
			Win32.SetCloak(_hwnd, false);
		}

		onFirstFrame?.Invoke();

		var dur = TimeSpan.FromMilliseconds(300);
		var ease = Md3StdDecelEase.Shared;

		item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
		item.AnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
		item.AnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
		var popY = new DoubleAnimation(startY, 0.0, dur) { EasingFunction = ease };
		popY.Completed += (_, _) =>
		{
			if (!item.Closing && !item.FlyInInterrupted)
				OnItemLanded(item, 2500);
		};
		item.AnimTr.BeginAnimation(TranslateTransform.YProperty, popY);
	}

	private void RestackAnchor(int anchor)
	{
		// Order alive cards at this anchor from newest (depth 0) to oldest (depth 1, 2, ...)
		int depth = 0;
		var ease = Md3DecelEase.Shared;
		var dur = TimeSpan.FromMilliseconds(210);

		for (int i = _items.Count - 1; i >= 0; i--)
		{
			var it = _items[i];
			if (it.Closing || it.Anchor != anchor) continue;

			int vis = Math.Min(depth, 3);
			double u = it.UnitScale;

			double dx = anchor switch
			{
				0 or 2 => 6.0 * vis * u,
				1 or 3 => -6.0 * vis * u,
				_ => 0.0
			};
			double dy = anchor switch
			{
				2 or 3 or 5 => 6.0 * vis * u,
				_ => -6.0 * vis * u
			};
			double sc = 1.0 - 0.025 * vis;

			if (vis == 0 && !it.Landed)
			{
				it.DeckTr.X = 0;
				it.DeckTr.Y = 0;
				it.DeckSc.ScaleX = 1.0;
				it.DeckSc.ScaleY = 1.0;
			}
			else
			{
				bool tempCache = it.Landed && !it.Closing && it.Card.CacheMode == null &&
								 it.ImgVisual?.Effect == null && it.BrightenHost?.Effect == null;
				if (tempCache) it.Card.CacheMode = Subpx.LayerCache;
				it.DeckSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(sc, dur) { EasingFunction = ease });
				it.DeckSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(sc, dur) { EasingFunction = ease });
				it.DeckTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, dur) { EasingFunction = ease });
				var animDy = new DoubleAnimation(dy, dur) { EasingFunction = ease };
				var captured = it;
				animDy.Completed += (_, _) =>
				{
					if (tempCache && !captured.Closing && ReferenceEquals(captured.Card.CacheMode, Subpx.LayerCache))
						captured.Card.CacheMode = null;
					if (captured.Landed && !captured.Closing) UpdateItemScreenBounds(captured);
				};
				it.DeckTr.BeginAnimation(TranslateTransform.YProperty, animDy);
			}

			depth++;
		}
	}

	private static void PromoteHighQualityScaling(ToastItem item)
	{
		if (item.ScaleTargetA != null)
			RenderOptions.SetBitmapScalingMode(item.ScaleTargetA, BitmapScalingMode.HighQuality);
		if (item.ScaleTargetB != null)
			RenderOptions.SetBitmapScalingMode(item.ScaleTargetB, BitmapScalingMode.HighQuality);
	}

	private void OnItemLanded(ToastItem item, int dwellMs, bool promoteHighQualityNow = true)
	{
		if (item.Closing) return;
		item.Landed = true;

		if (item.Mode != 1)
			item.Card.CacheMode = null;

		if (promoteHighQualityNow)
			PromoteHighQualityScaling(item);

		UpdateItemScreenBounds(item);
		EnsureHitTimerRunning();
		PollCursorHit();
		ArmItemDwell(item, dwellMs);
	}

	private void BeginDismissItem(ToastItem item, bool fast, int swipeDirX = 0, int swipeDirY = 0)
	{
		if (item.Closing) return;
		item.Closing = true;
		item.DwellTimer?.Stop();
		item.Card.IsHitTestVisible = false;

		RestackAnchor(item.Anchor);
		PollCursorHit();

		var dur = TimeSpan.FromMilliseconds(fast ? 170 : 260);
		double u = item.UnitScale;
		if (item.ImgVisual?.Effect == null && item.BrightenHost?.Effect == null)
			item.Card.CacheMode = Subpx.LayerCache;

		if (swipeDirY != 0)
		{
			var ease = Md3AccelEase.Shared;
			double outY = swipeDirY < 0
				? -(item.BaseY + item.EffH + 40 * u)
				: (_root.Height - item.BaseY + 40 * u);
			var slideY = new DoubleAnimation(outY, dur) { EasingFunction = ease };
			slideY.Completed += (_, _) => RemoveItemImmediate(item);
			item.AnimTr.BeginAnimation(TranslateTransform.YProperty, slideY);
			item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
			return;
		}

		if (swipeDirX != 0)
		{
			var ease = Md3AccelEase.Shared;
			double outX = swipeDirX > 0
				? (_root.Width - item.BaseX + 40 * u)
				: -(item.BaseX + item.EffW + 40 * u);
			var slideX = new DoubleAnimation(outX, dur) { EasingFunction = ease };
			slideX.Completed += (_, _) => RemoveItemImmediate(item);
			item.AnimTr.BeginAnimation(TranslateTransform.XProperty, slideX);
			item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
			return;
		}

		if (item.Mode == 1)
		{
			// Official MD3 Emphasized Accelerate for iOS card exit
			var ease = Md3AccelEase.Shared;
			if (item.Anchor is 4 or 5)
			{
				double outY = item.Anchor == 5 ? -(item.BaseY + item.EffH + 36 * u) : (_root.Height - item.BaseY + 36 * u);
				var slideY = new DoubleAnimation(outY, dur) { EasingFunction = ease };
				slideY.Completed += (_, _) => RemoveItemImmediate(item);
				item.AnimTr.BeginAnimation(TranslateTransform.YProperty, slideY);
			}
			else
			{
				bool goRight = item.Anchor is 1 or 3;
				double outX = goRight
					? (_root.Width - item.BaseX + 40 * u)
					: -(item.BaseX + item.EffW + 40 * u);
				var slideX = new DoubleAnimation(outX, dur) { EasingFunction = ease };
				slideX.Completed += (_, _) => RemoveItemImmediate(item);
				item.AnimTr.BeginAnimation(TranslateTransform.XProperty, slideX);
			}
			item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
		}
		else
		{
			var ease = Md3EmphasizedEase.Shared;
			bool toTop = item.Anchor is 2 or 3 or 5;
			var sink = new DoubleAnimation((toTop ? -20.0 : 20.0) * u, dur) { EasingFunction = ease };
			sink.Completed += (_, _) => RemoveItemImmediate(item);
			item.AnimTr.BeginAnimation(TranslateTransform.YProperty, sink);
			item.Card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
		}
	}
}
