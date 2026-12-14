using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ScreenSlop;

internal static class ColorSwatches
{
    private sealed class Chip
    {
        public required Color SwatchColor;
        public required Border Root;
        public required SolidColorBrush Stroke;
        public required ScaleTransform Scale;
        public bool Selected;
    }

    private sealed class BarState
    {
        public readonly List<Chip> Chips = new();
        public Color Accent;
        public Color Subtle;
        public Color Hover;
        public Func<bool> CanAnimate = static () => true;
        public Action<Color>? OnPick;
    }

    public static void Sync(
        Panel host,
        IReadOnlyList<Color> palette,
        Color activeColor,
        Color accentColor,
        Color subtleColor,
        double size,
        double cornerRadius,
        Thickness itemMargin,
        Func<bool> canAnimate,
        Action<Color> onPick,
        bool animate = true)
    {
        if (host.Tag is not BarState st || st.Chips.Count != palette.Count)
        {
            st = Build(host, palette, size, cornerRadius, itemMargin);
            host.Tag = st;
            animate = false;
        }

        st.Accent = accentColor;
        st.Subtle = subtleColor;
        st.Hover = Color.FromArgb(
            (byte) Math.Clamp(subtleColor.A + 75, 0, 255),
            (byte) Math.Clamp(subtleColor.R + 42, 0, 255),
            (byte) Math.Clamp(subtleColor.G + 44, 0, 255),
            (byte) Math.Clamp(subtleColor.B + 48, 0, 255));
        st.CanAnimate = canAnimate;
        st.OnPick = onPick;

        ApplySelection(st, activeColor, doAnim: animate && canAnimate(), clickedChip: null);
    }

    private static BarState Build(
        Panel host,
        IReadOnlyList<Color> palette,
        double size,
        double cornerRadius,
        Thickness itemMargin)
    {
        host.Children.Clear();
        var st = new BarState();

        for (int i = 0; i < palette.Count; i++)
        {
            Color c = palette[i];
            var fill = new SolidColorBrush(c);
            fill.Freeze();

            var stroke = new SolidColorBrush(Colors.Transparent);
            var scale = new ScaleTransform(1.0, 1.0);

            var bd = new Border
            {
                Width = size,
                Height = size,
                Margin = itemMargin,
                CornerRadius = new CornerRadius(cornerRadius),
                Background = fill,
                BorderBrush = stroke,
                BorderThickness = new Thickness(1.0),
                Cursor = Cursors.Hand,
                SnapsToDevicePixels = false,
                UseLayoutRounding = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scale
            };

            var chip = new Chip
            {
                SwatchColor = c,
                Root = bd,
                Stroke = stroke,
                Scale = scale
            };

            bd.MouseEnter += (_, _) => OnChipHover(st, chip, over: true);
            bd.MouseLeave += (_, _) => OnChipHover(st, chip, over: false);
            bd.MouseLeftButtonDown += (_, ev) =>
            {
                bool anim = st.CanAnimate();
                ApplySelection(st, chip.SwatchColor, doAnim: anim, clickedChip: chip);
                st.OnPick?.Invoke(chip.SwatchColor);
                ev.Handled = true;
            };

            st.Chips.Add(chip);
            host.Children.Add(bd);
        }

        return st;
    }

    private static void OnChipHover(BarState st, Chip chip, bool over)
    {
        bool anim = st.CanAnimate();
        double targetSc = (over && !chip.Selected) ? 1.09 : 1.0;
        Color targetCol = chip.Selected ? st.Accent : (over ? st.Hover : st.Subtle);

        if (!anim)
        {
            SetScaleInstant(chip.Scale, targetSc);
            SetColorInstant(chip.Stroke, targetCol);
            return;
        }

        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(over ? 140 : 155);
        AnimateScale(chip.Scale, null, targetSc, dur, ease);
        if (!chip.Selected)
            chip.Stroke.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetCol, dur) { EasingFunction = ease });
    }

    private static void ApplySelection(BarState st, Color activeColor, bool doAnim, Chip? clickedChip)
    {
        var ease = Md3DecelEase.Shared;
        var selDur = TimeSpan.FromMilliseconds(220);
        var deselDur = TimeSpan.FromMilliseconds(200);

        foreach (var chip in st.Chips)
        {
            bool sel = chip.SwatchColor == activeColor;
            bool changed = chip.Selected != sel;
            chip.Selected = sel;

            var targetTh = new Thickness(sel ? 2.2 : 1.0);
            Color targetCol = sel ? st.Accent : (chip.Root.IsMouseOver ? st.Hover : st.Subtle);
            double targetSc = (!sel && chip.Root.IsMouseOver) ? 1.09 : 1.0;

            if (!doAnim)
            {
                chip.Root.BeginAnimation(Border.BorderThicknessProperty, null);
                chip.Root.BorderThickness = targetTh;
                SetColorInstant(chip.Stroke, targetCol);
                SetScaleInstant(chip.Scale, targetSc);
                continue;
            }

            bool isClicked = ReferenceEquals(chip, clickedChip);
            if (!changed && !isClicked)
            {
                // Still keep accent/subtle color synced if theme shifted
                chip.Stroke.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetCol, deselDur) { EasingFunction = ease });
                continue;
            }

            var dur = sel ? selDur : deselDur;
            chip.Root.BeginAnimation(Border.BorderThicknessProperty,
                new ThicknessAnimation(targetTh, dur) { EasingFunction = ease });
            chip.Stroke.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(targetCol, dur) { EasingFunction = ease });

            if (isClicked)
                AnimateScale(chip.Scale, 0.90, 1.0, TimeSpan.FromMilliseconds(230), ease);
            else
                AnimateScale(chip.Scale, null, targetSc, TimeSpan.FromMilliseconds(180), ease);
        }
    }

    private static void SetColorInstant(SolidColorBrush brush, Color col)
    {
        brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        brush.Color = col;
    }

    private static void SetScaleInstant(ScaleTransform sc, double v)
    {
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        sc.ScaleX = v;
        sc.ScaleY = v;
    }

    private static void AnimateScale(ScaleTransform sc, double? from, double to, TimeSpan dur, IEasingFunction ease)
    {
        var ax = from.HasValue
            ? new DoubleAnimation(from.Value, to, dur) { EasingFunction = ease }
            : new DoubleAnimation(to, dur) { EasingFunction = ease };
        var ay = from.HasValue
            ? new DoubleAnimation(from.Value, to, dur) { EasingFunction = ease }
            : new DoubleAnimation(to, dur) { EasingFunction = ease };
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
    }
}
