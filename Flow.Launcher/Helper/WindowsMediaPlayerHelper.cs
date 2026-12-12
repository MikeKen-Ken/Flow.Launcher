using System;
using Flow.Launcher.Infrastructure.Logger;
using Microsoft.Win32;

namespace Flow.Launcher.Helper;

internal static class WindowsMediaPlayerHelper
{
    private static readonly string ClassName = nameof(WindowsMediaPlayerHelper);

    internal static bool IsWindowsMediaPlayerInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\MediaPlayer");
            return key?.GetValue("Installation Directory") != null;
        }
        catch (Exception e)
        {
            if (App.API != null)
            {
                App.API.LogException(ClassName, "Failed to check if Windows Media Player is installed", e);
            }
            else
            {
                Log.Exception(ClassName, "Failed to check if Windows Media Player is installed", e);
            }

            return false;
        }
    }
}
