using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ScreenSlop;

public static class FluentInput
{
    private sealed class State
    {
        public bool Hooked;
        public bool DelHooked;
        public bool Initialized;
        public int Mode = -1; // 0 = rest, 1 = hover, 2 = focused
        public bool DelOpen;
        public int DelTok;
    }

    private static readonly ConditionalWeakTable<TextBox, State> States = new();

    public static readonly DependencyProperty TrackProperty =
        DependencyProperty.RegisterAttached("Track", typeof(bool), typeof(FluentInput),
            new PropertyMetadata(false, OnTrackChanged));

    public static bool GetTrack(DependencyObject obj) => (bool) obj.GetValue(TrackProperty);
    public static void SetTrack(DependencyObject obj, bool value) => obj.SetValue(TrackProperty, value);

    private static void OnTrackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox tb || !(bool) e.NewValue || DesignerProperties.GetIsInDesignMode(tb))
            return;

        var st = States.GetOrCreateValue(tb);
        if (st.Hooked) return;
        st.Hooked = true;

        tb.Loaded += (_, _) =>
        {
            WireDeleteButton(tb, st);
            SyncState(tb, st, animate: false);
            SyncDeleteButton(tb, st, animate: false);
        };
        tb.IsVisibleChanged += (_, _) =>
        {
            if (!tb.IsVisible)
            {
                SyncState(tb, st, animate: false);
                SyncDeleteButton(tb, st, animate: false);
            }
        };
        tb.MouseEnter += (_, _) => SyncState(tb, st, animate: true);
        tb.MouseLeave += (_, _) => SyncState(tb, st, animate: true);
        tb.GotFocus += (_, _) => { SyncState(tb, st, animate: true); SyncDeleteButton(tb, st, animate: true); };
        tb.LostFocus += (_, _) => { SyncState(tb, st, animate: true); SyncDeleteButton(tb, st, animate: true); };
        tb.IsKeyboardFocusWithinChanged += (_, _) => { SyncState(tb, st, animate: true); SyncDeleteButton(tb, st, animate: true); };
        tb.IsEnabledChanged += (_, _) => { SyncState(tb, st, animate: false); SyncDeleteButton(tb, st, animate: false); };
        tb.TextChanged += (_, _) => SyncDeleteButton(tb, st, animate: true);

        if (tb.IsLoaded)
        {
            WireDeleteButton(tb, st);
            SyncState(tb, st, animate: false);
            SyncDeleteButton(tb, st, animate: false);
        }
    }

    private static bool IsAnimAllowed(TextBox tb)
        => Window.GetWindow(tb) is OverlayWin
            ? (App.TryInst?.Config.AnimOverlay ?? true)
            : AnimGate.Shared.Enabled;

    private static void WireDeleteButton(TextBox tb, State st)
    {
        if (st.DelHooked) return;
        tb.ApplyTemplate();
        if (tb.Template?.FindName("DeleteButton", tb) is not Button btn) return;
        st.DelHooked = true;
        btn.Click += (_, _) =>
        {
            if (tb.IsReadOnly || !tb.IsEnabled) return;
            tb.Clear();
            tb.Focus();
        };
    }

    private static void SyncState(TextBox tb, State st, bool animate)
    {
        tb.ApplyTemplate();
        var baseBd = tb.Template?.FindName("PART_BaseBd", tb) as UIElement;
        var hoverBd = tb.Template?.FindName("PART_HoverBd", tb) as UIElement;
        var focusBd = tb.Template?.FindName("PART_FocusBd", tb) as UIElement;
        var accentBd = tb.Template?.FindName("PART_FocusAccentBd", tb) as UIElement;
        var focusScale = tb.Template?.FindName("PART_FocusScale", tb) as ScaleTransform;

        if (focusBd == null) return;

        int next = !tb.IsEnabled ? 0
            : (tb.IsKeyboardFocusWithin || tb.IsFocused) ? 2
            : (tb.IsMouseOver && hoverBd != null) ? 1
            : 0;

        double baseOp = next == 0 ? 1.0 : 0.0;
        double hoverOp = next == 1 ? 1.0 : 0.0;
        double focusOp = next == 2 ? 1.0 : 0.0;

        bool canAnim = animate && st.Initialized && tb.IsLoaded && tb.IsVisible && IsAnimAllowed(tb);
        if (!canAnim)
        {
            st.Mode = next;
            st.Initialized = true;
            SetLayerInstant(baseBd, baseOp);
            SetLayerInstant(hoverBd, hoverOp);
            SetLayerInstant(focusBd, focusOp);
            SetLayerInstant(accentBd, focusOp);
            if (focusScale != null)
            {
                focusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                focusScale.ScaleX = next == 2 ? 1.0 : 0.74;
            }
            return;
        }

        if (st.Mode == next) return;
        bool enteringFocus = next == 2 && st.Mode != 2;
        bool leavingFocus = next != 2 && st.Mode == 2;
        st.Mode = next;

        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(enteringFocus ? 200 : (leavingFocus ? 185 : 155));

        AnimateLayer(baseBd, baseOp, dur, ease);
        AnimateLayer(hoverBd, hoverOp, dur, ease);
        AnimateLayer(focusBd, focusOp, dur, ease);

        if (accentBd != null)
        {
            if (enteringFocus)
            {
                if (focusScale != null)
                {
                    if (accentBd.Opacity < 0.04)
                    {
                        focusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                        focusScale.ScaleX = 0.74;
                    }
                    focusScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                        new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
                }
                AnimateLayer(accentBd, 1.0, TimeSpan.FromMilliseconds(180), ease);
            }
            else if (leavingFocus)
            {
                focusScale?.BeginAnimation(ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(0.82, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease });
                AnimateLayer(accentBd, 0.0, TimeSpan.FromMilliseconds(180), ease);
            }
        }
    }

    private static void SyncDeleteButton(TextBox tb, State st, bool animate)
    {
        if (tb.Template?.FindName("DeleteButton", tb) is not Button btn) return;

        bool want = tb.IsEnabled &&
                    !tb.IsReadOnly &&
                    !tb.AcceptsReturn &&
                    tb.TextWrapping == TextWrapping.NoWrap &&
                    (tb.IsKeyboardFocusWithin || tb.IsFocused) &&
                    !string.IsNullOrEmpty(tb.Text);

        bool canAnim = animate && st.Initialized && tb.IsLoaded && tb.IsVisible && IsAnimAllowed(tb);
        if (!canAnim)
        {
            st.DelTok++;
            st.DelOpen = want;
            btn.BeginAnimation(UIElement.OpacityProperty, null);
            btn.Opacity = want ? 1.0 : 0.0;
            btn.Visibility = want ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (st.DelOpen == want && (want == (btn.Visibility == Visibility.Visible)))
            return;

        st.DelOpen = want;
        int tok = ++st.DelTok;
        var ease = Md3DecelEase.Shared;

        if (want)
        {
            if (btn.Visibility != Visibility.Visible)
            {
                btn.BeginAnimation(UIElement.OpacityProperty, null);
                btn.Opacity = 0.0;
                btn.Visibility = Visibility.Visible;
            }
            btn.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        }
        else if (btn.Visibility == Visibility.Visible)
        {
            var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                if (st.DelTok == tok && !st.DelOpen)
                    btn.Visibility = Visibility.Collapsed;
            };
            btn.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }

    private static void SetLayerInstant(UIElement? el, double op)
    {
        if (el == null) return;
        el.BeginAnimation(UIElement.OpacityProperty, null);
        el.Opacity = op;
    }

    private static void AnimateLayer(UIElement? el, double op, TimeSpan dur, IEasingFunction ease)
    {
        el?.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(op, dur) { EasingFunction = ease });
    }
}
