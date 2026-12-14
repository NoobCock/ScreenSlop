using System;
using System.Windows;
using System.Windows.Controls;

namespace ScreenSlop;

public class SettingsPage : StackPanel
{
    protected MainWindow Owner => (MainWindow) Window.GetWindow(this);

    protected static void SaveUi(Action<Cfg> mut)
    {
        var c = App.Inst.Config;
        mut(c);
        c.Save();
    }
}
