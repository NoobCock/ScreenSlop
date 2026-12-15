using System;
using System.Windows;
using System.Windows.Controls;

using ScreenSlop.Config;
using ScreenSlop.UI;

namespace ScreenSlop.UI.Settings;

public class SettingsPage : StackPanel
{
	protected MainWindow Owner => (MainWindow) Window.GetWindow(this);

	protected static void SaveUi(Action<AppConfig> mut)
	{
		var c = App.Inst.Config;
		mut(c);
		c.Save();
	}
}
