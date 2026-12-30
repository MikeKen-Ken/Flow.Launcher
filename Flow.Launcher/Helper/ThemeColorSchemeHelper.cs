using System;
using Flow.Launcher.Infrastructure;
using iNKORE.UI.WPF.Modern;

namespace Flow.Launcher.Helper;

internal static class ThemeColorSchemeHelper
{
    internal static ApplicationTheme ResolveApplicationTheme(string colorScheme, Func<bool> isSystemDarkProvider = null)
    {
        if (string.Equals(colorScheme, Constant.Light, StringComparison.OrdinalIgnoreCase))
        {
            return ApplicationTheme.Light;
        }

        if (string.Equals(colorScheme, Constant.Dark, StringComparison.OrdinalIgnoreCase))
        {
            return ApplicationTheme.Dark;
        }

        var isSystemDark = (isSystemDarkProvider ?? Win32Helper.IsSystemDarkTheme)();
        return isSystemDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
    }

    internal static bool Apply(string colorScheme, Func<bool> isSystemDarkProvider = null)
    {
        var target = ResolveApplicationTheme(colorScheme, isSystemDarkProvider);
        var changed = ThemeManager.Current.ApplicationTheme != target
            || ThemeManager.Current.ActualApplicationTheme != target;

        if (ThemeManager.Current.ApplicationTheme != target)
        {
            ThemeManager.Current.ApplicationTheme = target;
        }

        return changed;
    }
}
