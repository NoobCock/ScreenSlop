using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

using ScreenSlop.Config;

namespace ScreenSlop.UI;

public partial class MainWindow
{
	private TaskCompletionSource<bool>? _confirmation;

	internal async Task<bool> ConfirmAsync(string title, string message, string action)
	{
		if (_confirmation != null) return false;
		_confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
		DialogTitle.Text = title;
		DialogBody.Text = message;
		DialogPrimary.Content = action;
		DialogCancel.Content = Locale.Text("取消", "Cancel");
		DialogHost.IsHitTestVisible = true;
		AnimateDialog(open: true);
		DialogPrimary.Focus();

		bool confirmed = await _confirmation.Task;
		_confirmation = null;
		DialogHost.IsHitTestVisible = false;
		AnimateDialog(open: false);
		return confirmed;
	}

	private void OnDialogClick(object sender, RoutedEventArgs e)
		=> _confirmation?.TrySetResult(sender == DialogPrimary);

	protected override void OnPreviewKeyDown(KeyEventArgs e)
	{
		if (_confirmation != null && e.Key is Key.Escape or Key.Enter)
		{
			_confirmation.TrySetResult(e.Key == Key.Enter && DialogPrimary.IsKeyboardFocused);
			e.Handled = true;
			return;
		}
		base.OnPreviewKeyDown(e);
	}

	private void AnimateDialog(bool open)
	{
		bool visible = DialogHost.Visibility == Visibility.Visible;
		if (!IsVisible || !App.Inst.Config.AnimUi)
		{
			DialogHost.BeginAnimation(OpacityProperty, null);
			DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
			DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
			DialogHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
			return;
		}

		DialogHost.Visibility = Visibility.Visible;
		var duration = TimeSpan.FromMilliseconds(open ? 200 : 150);
		IEasingFunction ease = open ? Md3DecelEase.Shared : Md3AccelEase.Shared;
		var scale = new DoubleAnimation(visible ? DialogScale.ScaleX : 0.96, open ? 1 : 0.96, duration) { EasingFunction = ease };
		var fade = new DoubleAnimation(visible ? DialogHost.Opacity : 0, open ? 1 : 0, duration) { EasingFunction = ease };
		if (!open)
			fade.Completed += (_, _) => { if (_confirmation == null) DialogHost.Visibility = Visibility.Collapsed; };
		DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
		DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
		DialogHost.BeginAnimation(OpacityProperty, fade);
	}
}
