using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ScreenSlop;

public static class FluentCombo
{
    private const double PadL = 16.0;
    private const double PadT = 14.0;
    private const double PadB = 20.0;
    private const double GapDip = 3.0;
    private sealed class State
    {
        public int Token;
        public double Dir = -1.0;
        public bool WinHooked;
        public bool SelfHooked;
    }

    private static readonly ConditionalWeakTable<ComboBox, State> States = new();

    public static readonly DependencyProperty TrackOpenProperty =
        DependencyProperty.RegisterAttached("TrackOpen", typeof(bool), typeof(FluentCombo),
            new PropertyMetadata(false, OnTrackOpenChanged));

    public static bool GetTrackOpen(DependencyObject obj) => (bool) obj.GetValue(TrackOpenProperty);
    public static void SetTrackOpen(DependencyObject obj, bool value) => obj.SetValue(TrackOpenProperty, value);

    public static readonly DependencyProperty PopupOpenProperty =
        DependencyProperty.RegisterAttached("PopupOpen", typeof(bool), typeof(FluentCombo),
            new PropertyMetadata(false));

    public static bool GetPopupOpen(DependencyObject obj) => (bool) obj.GetValue(PopupOpenProperty);
    public static void SetPopupOpen(DependencyObject obj, bool value) => obj.SetValue(PopupOpenProperty, value);

    // Vanilla WPF ComboBox.DropDownClosed won't fire until PART_Popup.Closed fires — classic catch-22 deadlock;
    // tracking IsDropDownOpen directly via attached DP breaks the cycle cleanly.
    private static void OnTrackOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox cmb || DesignerProperties.GetIsInDesignMode(cmb)) return;
        var st = States.GetOrCreateValue(cmb);
        EnsureSelfHooks(cmb, st);
        EnsureWindowHooks(cmb, st);

        if ((bool) e.NewValue)
            AnimateOpen(cmb, st);
        else
            AnimateClose(cmb, st);
    }

    private static void EnsureSelfHooks(ComboBox cmb, State st)
    {
        if (st.SelfHooked) return;
        st.SelfHooked = true;
        cmb.Unloaded += (_, _) => SnapClosedIfIdle(cmb);
        cmb.IsVisibleChanged += (_, _) => { if (!cmb.IsVisible) SnapClosedIfIdle(cmb); };
    }

    private static void EnsureWindowHooks(ComboBox cmb, State st)
    {
        if (st.WinHooked) return;
        var win = Window.GetWindow(cmb);
        if (win == null) return;
        st.WinHooked = true;

        win.Deactivated += (_, _) => SnapClosedIfIdle(cmb);
        win.LocationChanged += (_, _) => SnapClosedIfIdle(cmb);
        win.SizeChanged += (_, _) => SnapClosedIfIdle(cmb);
    }

    private static void SnapClosedIfIdle(ComboBox cmb)
    {
        if (cmb.IsDropDownOpen || !GetPopupOpen(cmb)) return;
        var st = States.GetOrCreateValue(cmb);
        st.Token++;
        ResetPopupVisuals(cmb, chevronOpen: false);
        SyncPopup(cmb, false);
    }

    private static void SyncPopup(ComboBox cmb, bool open)
    {
        if (cmb.Template?.FindName("PART_Popup", cmb) is Popup pop)
        {
            pop.CustomPopupPlacementCallback ??= (popupSize, targetSize, _) => PlacePopup(cmb, popupSize, targetSize);
            App.TryInst?.AttachPopupExclusion(pop);
        }

        SetPopupOpen(cmb, open);

        if (cmb.Template?.FindName("PART_Popup", cmb) is Popup pop2)
            pop2.SetCurrentValue(Popup.IsOpenProperty, open);
    }

    private static CustomPopupPlacement[] PlacePopup(ComboBox cmb, Size popupSize, Size targetSize)
    {
        var dpi = VisualTreeHelper.GetDpi(cmb);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        // Custom placement ignores Windows tablet MenuDropAlignment right-handedness so left edges stay 100% flush
        double x = -PadL * sx;
        double yBelow = targetSize.Height + (GapDip - PadT) * sy;
        double yAbove = -popupSize.Height + (PadB - GapDip) * sy;

        return
        [
            new CustomPopupPlacement(new Point(x, yBelow), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(x, yAbove), PopupPrimaryAxis.Horizontal)
        ];
    }

    private static void AnimateOpen(ComboBox cmb, State st)
    {
        int tok = ++st.Token;
        bool wasMidClose = GetPopupOpen(cmb);
        cmb.ApplyTemplate();
        SyncPopup(cmb, true);

        var card = cmb.Template?.FindName("PopupCard", cmb) as FrameworkElement;
        var dropBd = cmb.Template?.FindName("DropDownBorder", cmb) as FrameworkElement;
        var scale = cmb.Template?.FindName("DropScale", cmb) as ScaleTransform;
        var trans = cmb.Template?.FindName("DropTrans", cmb) as TranslateTransform;
        var chevRot = cmb.Template?.FindName("ChevronRot", cmb) as RotateTransform;
        var pop = cmb.Template?.FindName("PART_Popup", cmb) as Popup;

        if (card != null)
            card.IsHitTestVisible = true;

        bool anim = (App.TryInst?.Config.AnimUi ?? false) && cmb.IsLoaded && cmb.IsVisible;
        if (!anim || card == null || scale == null || trans == null)
        {
            ResetPopupVisuals(cmb, chevronOpen: true);
            return;
        }

        pop?.Child?.UpdateLayout();

        double dir = -1.0;
        try
        {
            if (PresentationSource.FromVisual(cmb) != null && PresentationSource.FromVisual(card) != null)
            {
                double cmbTop = cmb.PointToScreen(new Point(0, 0)).Y;
                double cardTop = card.PointToScreen(new Point(0, 0)).Y;
                if (cardTop + 4 < cmbTop)
                    dir = 1.0;
            }
        }
        catch { }

        st.Dir = dir;
        card.RenderTransformOrigin = new Point(0.5, dir < 0 ? 0.0 : 1.0);

        chevRot?.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(180.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = Md3EmphasizedEase.Shared });

        var ease = Md3DecelEase.Shared;
        var dur = TimeSpan.FromMilliseconds(230);

        if (!wasMidClose)
        {
            card.BeginAnimation(UIElement.OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            trans.BeginAnimation(TranslateTransform.YProperty, null);

            card.Opacity = 0.0;
            scale.ScaleY = 0.92;
            trans.Y = 12.0 * dir;
        }

        if (st.Token != tok) return;
        if (dropBd != null) Subpx.Begin(dropBd);
        card.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(165)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        var openTrans = new DoubleAnimation(0.0, dur) { EasingFunction = ease };
        openTrans.Completed += (_, _) =>
        {
            if (st.Token == tok && dropBd != null)
                Subpx.End(dropBd);
        };
        trans.BeginAnimation(TranslateTransform.YProperty, openTrans);
    }

    private static void AnimateClose(ComboBox cmb, State st)
    {
        int tok = ++st.Token;

        var card = cmb.Template?.FindName("PopupCard", cmb) as FrameworkElement;
        var dropBd = cmb.Template?.FindName("DropDownBorder", cmb) as FrameworkElement;
        var scale = cmb.Template?.FindName("DropScale", cmb) as ScaleTransform;
        var trans = cmb.Template?.FindName("DropTrans", cmb) as TranslateTransform;
        var chevRot = cmb.Template?.FindName("ChevronRot", cmb) as RotateTransform;

        var win = Window.GetWindow(cmb);
        bool winOk = win is { IsVisible: true } && win.WindowState != WindowState.Minimized;
        bool anim = (App.TryInst?.Config.AnimUi ?? false) && cmb.IsLoaded && cmb.IsVisible && winOk;

        if (!anim || card == null || scale == null || trans == null)
        {
            ResetPopupVisuals(cmb, chevronOpen: false);
            SyncPopup(cmb, false);
            return;
        }

        card.IsHitTestVisible = false;
        if (dropBd != null) Subpx.Begin(dropBd);

        chevRot?.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = Md3EmphasizedEase.Shared });

        var ease = Md3DecelEase.Shared;
        var closeDur = TimeSpan.FromMilliseconds(200);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.92, closeDur) { EasingFunction = ease });
        trans.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12.0 * st.Dir, closeDur) { EasingFunction = ease });

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease };
        fadeOut.Completed += (_, _) =>
        {
            if (st.Token != tok || cmb.IsDropDownOpen) return;
            SyncPopup(cmb, false);
            ResetPopupVisuals(cmb, chevronOpen: false);
        };
        card.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private static void ResetPopupVisuals(ComboBox cmb, bool chevronOpen)
    {
        var card = cmb.Template?.FindName("PopupCard", cmb) as FrameworkElement;
        var dropBd = cmb.Template?.FindName("DropDownBorder", cmb) as FrameworkElement;
        var scale = cmb.Template?.FindName("DropScale", cmb) as ScaleTransform;
        var trans = cmb.Template?.FindName("DropTrans", cmb) as TranslateTransform;
        var chevRot = cmb.Template?.FindName("ChevronRot", cmb) as RotateTransform;

        if (dropBd != null) Subpx.End(dropBd);

        if (card != null)
        {
            card.BeginAnimation(UIElement.OpacityProperty, null);
            card.Opacity = 1.0;
            card.IsHitTestVisible = true;
        }
        if (scale != null)
        {
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleY = 1.0;
        }
        if (trans != null)
        {
            trans.BeginAnimation(TranslateTransform.YProperty, null);
            trans.Y = 0.0;
        }
        if (chevRot != null)
        {
            chevRot.BeginAnimation(RotateTransform.AngleProperty, null);
            chevRot.Angle = chevronOpen ? 180.0 : 0.0;
        }
    }
}
