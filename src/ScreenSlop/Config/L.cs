using System;
using System.Globalization;

namespace ScreenSlop;

public static class L
{
    public static bool En { get; private set; }

    public static void Sync(int langMode)
    {
        En = langMode switch
        {
            1 => false,
            2 => true,
            _ => !IsSystemChinese()
        };
    }

    private static bool IsSystemChinese()
        => CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string S(string zh, string en) => En ? en : zh;
}
