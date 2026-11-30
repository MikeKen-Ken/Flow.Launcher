using Flow.Launcher.Plugin.SharedCommands;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Flow.Launcher.Plugin.Explorer.Search.Everything;

public static class EverythingDownloadHelper
{
    private const string EverythingDownloadsUrl = "https://www.voidtools.com/downloads/";

    public static async Task<string> PromptDownloadIfNotInstallAsync(string installedLocation, IPublicAPI api)
    {
        if (!string.IsNullOrEmpty(installedLocation) && installedLocation.FileExists())
            return installedLocation;

        installedLocation = GetInstalledPath();

        if (string.IsNullOrEmpty(installedLocation))
        {
            if (api.ShowMsgBox(
                Localize.flowlauncher_plugin_everything_installing_select(Environment.NewLine),
                Localize.flowlauncher_plugin_everything_installing_title(),
                MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                var dlg = new System.Windows.Forms.OpenFileDialog
                {
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Filter = "Everything Executable|Everything*.exe|Executable (*.exe)|*.exe"
                };

                var result = dlg.ShowDialog();
                if (result == System.Windows.Forms.DialogResult.OK && !string.IsNullOrEmpty(dlg.FileName))
                    installedLocation = dlg.FileName;
            }
        }

        if (!string.IsNullOrEmpty(installedLocation))
        {
            return installedLocation;
        }

        api.ShowMsg(Localize.flowlauncher_plugin_everything_installing_title(),
            Localize.flowlauncher_plugin_everything_installing_subtitle(), "", useMainWindowAsOwner: false);

        Process.Start(new ProcessStartInfo(EverythingDownloadsUrl) { UseShellExecute = true });

        await Task.CompletedTask;
        return null;
    }

    internal static string GetInstalledPath()
    {
        var registryPath = FindFromUninstallRegistry(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
            ?? FindFromUninstallRegistry(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")
            ?? FindFromUninstallRegistry(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");

        if (!string.IsNullOrEmpty(registryPath))
            return registryPath;

        string[] candidatePaths =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything 1.5a", "Everything64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything 1.5a", "Everything.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything", "Everything64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything", "Everything.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Everything", "Everything.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Everything", "Everything64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Everything", "Everything.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps", "everything", "current", "Everything.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps", "everything-alpha", "current", "Everything64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin", "Everything.exe")
        ];

        return candidatePaths.FirstOrDefault(File.Exists) ?? string.Empty;
    }

    private static string FindFromUninstallRegistry(RegistryKey root, string subKeyPath)
    {
        using var key = root.OpenSubKey(subKeyPath);
        if (key is null)
            return null;

        foreach (var keyName in key.GetSubKeyNames())
        {
            using var subKey = key.OpenSubKey(keyName);
            if (subKey?.GetValue("DisplayName") is not string displayName ||
                !displayName.Contains("Everything", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (subKey.GetValue("InstallLocation") is string installLocation && !string.IsNullOrWhiteSpace(installLocation))
            {
                var found = ResolveExecutableInDirectory(installLocation);
                if (!string.IsNullOrEmpty(found))
                    return found;
            }

            if (subKey.GetValue("UninstallString") is not string uninstallString || string.IsNullOrWhiteSpace(uninstallString))
                continue;

            var cleaned = uninstallString.Trim().Trim('"');
            if (Path.GetDirectoryName(cleaned) is { } uninstallDirectory)
            {
                var found = ResolveExecutableInDirectory(uninstallDirectory);
                if (!string.IsNullOrEmpty(found))
                    return found;
            }
        }

        return null;
    }

    private static string ResolveExecutableInDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            return null;

        var exe64 = Path.Combine(directory, "Everything64.exe");
        if (File.Exists(exe64))
            return exe64;

        var exe = Path.Combine(directory, "Everything.exe");
        return File.Exists(exe) ? exe : null;
    }
}
