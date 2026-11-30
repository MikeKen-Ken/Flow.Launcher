using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Flow.Launcher.Plugin.Explorer.Search.Everything;

#nullable enable

public sealed record EverythingUpdateCheckResult(
    bool IsSuccess,
    bool IsUpdateAvailable,
    string InstalledPath,
    string InstalledVersion,
    string AvailableVersion,
    string PackageId,
    string ErrorMessage = "");

public sealed record EverythingUpgradeResult(
    bool Success,
    string InstalledPath,
    string InstalledVersion,
    string ErrorMessage = "");

public sealed class EverythingUpdateService : IDisposable
{
    public const string WingetStable14PackageId = "voidtools.Everything";
    public const string WingetBeta15PackageId = "voidtools.Everything.Beta";
    public const string WingetAlpha15PackageId = "voidtools.Everything.Alpha";

    private static readonly Regex WingetVersionLineRegex = new(
        @"^\s*(?:Version|版本)\s*:\s*(?<ver>[^\s]+)\s*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Settings _settings;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private CancellationTokenSource? _periodicCts;
    private bool _disposed;

    public EverythingUpdateService(Settings settings)
    {
        _settings = settings;
    }

    public event Action<EverythingUpdateCheckResult>? UpdateEvaluated;

    public string GetInstalledBinaryPath()
    {
        if (!string.IsNullOrEmpty(_settings.EverythingInstalledPath) && File.Exists(_settings.EverythingInstalledPath))
            return _settings.EverythingInstalledPath;

        return EverythingDownloadHelper.GetInstalledPath();
    }

    public static string GetInstalledVersion(string exePath)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return string.Empty;

        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            return (info.FileVersion ?? info.ProductVersion ?? string.Empty).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    public string ResolveTargetPackageId(string? installedVersion = null)
    {
        if (_settings.EnableEverything15Support)
            return WingetBeta15PackageId;

        if (!string.IsNullOrEmpty(installedVersion) && installedVersion.StartsWith("1.5", StringComparison.OrdinalIgnoreCase))
            return installedVersion.EndsWith("a", StringComparison.OrdinalIgnoreCase)
                ? WingetAlpha15PackageId
                : WingetBeta15PackageId;

        return WingetStable14PackageId;
    }

    public static string? ResolveWingetExecutablePath()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), "winget.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        var localWindowsApps = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "winget.exe");

        return File.Exists(localWindowsApps) ? localWindowsApps : null;
    }

    public async Task<EverythingUpdateCheckResult> CheckForUpdateAsync(
        string? packageIdOverride = null,
        CancellationToken token = default)
    {
        var installedPath = GetInstalledBinaryPath();
        var installedVersion = GetInstalledVersion(installedPath);
        var packageId = string.IsNullOrWhiteSpace(packageIdOverride)
            ? ResolveTargetPackageId(installedVersion)
            : packageIdOverride;

        var wingetPath = ResolveWingetExecutablePath();
        if (string.IsNullOrEmpty(wingetPath))
        {
            return new EverythingUpdateCheckResult(
                false,
                false,
                installedPath,
                installedVersion,
                string.Empty,
                packageId,
                Localize.flowlauncher_plugin_everything_winget_unavailable());
        }

        try
        {
            var (exitCode, stdout, stderr) = await RunWingetCommandAsync(
                wingetPath,
                $"show --id {packageId} --exact --accept-source-agreements",
                token).ConfigureAwait(false);

            if (exitCode != 0 || !TryParseWingetVersion(stdout, out var availableVersion))
            {
                var message = !string.IsNullOrWhiteSpace(stderr)
                    ? stderr.Trim()
                    : Localize.flowlauncher_plugin_everything_update_check_failed();
                return new EverythingUpdateCheckResult(
                    false,
                    false,
                    installedPath,
                    installedVersion,
                    string.Empty,
                    packageId,
                    message);
            }

            _settings.LastEverythingUpdateCheckUtc = DateTime.UtcNow;
            Main.Context?.API?.SaveSettingJsonStorage<Settings>();

            var isUpdateAvailable = string.IsNullOrEmpty(installedVersion)
                || CompareVersions(availableVersion, installedVersion) > 0;

            var result = new EverythingUpdateCheckResult(
                true,
                isUpdateAvailable,
                installedPath,
                installedVersion,
                availableVersion,
                packageId);

            UpdateEvaluated?.Invoke(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            return new EverythingUpdateCheckResult(false, false, installedPath, installedVersion, string.Empty, packageId, "Canceled");
        }
        catch (Exception ex)
        {
            Main.Context?.API?.LogException(nameof(EverythingUpdateService), "Failed to check Everything updates via winget", ex);
            return new EverythingUpdateCheckResult(false, false, installedPath, installedVersion, string.Empty, packageId, ex.Message);
        }
    }

    public async Task<EverythingUpgradeResult> UpgradeAsync(
        string? packageIdOverride = null,
        CancellationToken token = default)
    {
        if (!await _operationLock.WaitAsync(0, token).ConfigureAwait(false))
        {
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, "Upgrade already in progress.");
        }

        try
        {
            var wingetPath = ResolveWingetExecutablePath();
            if (string.IsNullOrEmpty(wingetPath))
            {
                return new EverythingUpgradeResult(
                    false,
                    GetInstalledBinaryPath(),
                    string.Empty,
                    Localize.flowlauncher_plugin_everything_winget_unavailable());
            }

            var currentPath = GetInstalledBinaryPath();
            var currentVersion = GetInstalledVersion(currentPath);
            var packageId = string.IsNullOrWhiteSpace(packageIdOverride)
                ? ResolveTargetPackageId(currentVersion)
                : packageIdOverride;

            TryBackupPortableSettings(currentPath);
            await TryExitRunningEverythingAsync(currentPath, token).ConfigureAwait(false);

            var exitCode = await ExecuteElevatedWingetInstallAsync(wingetPath, packageId, token).ConfigureAwait(false);
            if (exitCode != 0)
            {
                return new EverythingUpgradeResult(
                    false,
                    currentPath,
                    currentVersion,
                    Localize.flowlauncher_plugin_everything_upgrade_failed(exitCode));
            }

            var newPath = EverythingDownloadHelper.GetInstalledPath();
            if (string.IsNullOrEmpty(newPath))
            {
                newPath = currentPath;
            }

            if (!string.IsNullOrEmpty(newPath))
            {
                _settings.EverythingInstalledPath = newPath;
                TryStartEverything(newPath);
            }

            if (packageId is WingetBeta15PackageId or WingetAlpha15PackageId)
            {
                _settings.EnableEverything15Support = true;
            }

            _settings.EverythingManagerInstance.ReloadApi();
            _settings.LastEverythingUpdateCheckUtc = DateTime.UtcNow;
            Main.Context?.API?.SaveSettingJsonStorage<Settings>();

            var newVersion = GetInstalledVersion(newPath);
            return new EverythingUpgradeResult(true, newPath, newVersion);
        }
        catch (OperationCanceledException)
        {
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, "Canceled");
        }
        catch (Exception ex)
        {
            Main.Context?.API?.LogException(nameof(EverythingUpdateService), "Failed to upgrade Everything via winget", ex);
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, ex.Message);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void StartPeriodicCheck(PluginInitContext context)
    {
        if (_periodicCts is not null || _disposed)
            return;

        _periodicCts = new CancellationTokenSource();
        var token = _periodicCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                using var timer = new PeriodicTimer(TimeSpan.FromHours(1));

                do
                {
                    if (_settings.EverythingEnabled && _settings.AutoCheckEverythingUpdates)
                    {
                        var interval = TimeSpan.FromHours(Math.Clamp(_settings.EverythingUpdateCheckIntervalHours, 1, 720));
                        if (DateTime.UtcNow - _settings.LastEverythingUpdateCheckUtc >= interval)
                        {
                            var check = await CheckForUpdateAsync(token: token).ConfigureAwait(false);
                            if (check.IsSuccess && check.IsUpdateAvailable)
                            {
                                if (_settings.AutoUpgradeEverything)
                                {
                                    var upgrade = await UpgradeAsync(check.PackageId, token).ConfigureAwait(false);
                                    if (upgrade.Success)
                                    {
                                        context.API.ShowMsg(
                                            Localize.flowlauncher_plugin_everything_upgrade_title(),
                                            Localize.flowlauncher_plugin_everything_upgrade_success(upgrade.InstalledVersion));
                                    }
                                }
                                else
                                {
                                    context.API.ShowMsg(
                                        Localize.flowlauncher_plugin_everything_upgrade_title(),
                                        Localize.flowlauncher_plugin_everything_update_available(check.AvailableVersion));
                                }
                            }
                        }
                    }
                }
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // expected on plugin unload
            }
            catch (Exception ex)
            {
                context.API.LogException(nameof(EverythingUpdateService), "Periodic Everything update check failed", ex);
            }
        }, token);
    }

    internal static bool TryParseWingetVersion(string output, out string version)
    {
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(output))
            return false;

        var match = WingetVersionLineRegex.Match(output);
        if (!match.Success)
            return false;

        version = match.Groups["ver"].Value.Trim();
        return !string.IsNullOrEmpty(version);
    }

    internal static int CompareVersions(string? left, string? right)
    {
        var l = ParseVersionComponents(left);
        var r = ParseVersionComponents(right);

        var maxLen = Math.Max(l.Numbers.Length, r.Numbers.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var ln = i < l.Numbers.Length ? l.Numbers[i] : 0;
            var rn = i < r.Numbers.Length ? r.Numbers[i] : 0;
            if (ln != rn)
                return ln.CompareTo(rn);
        }

        // Empty suffix (stable) > 'b' (beta) > 'a' (alpha)
        return SuffixRank(l.Suffix).CompareTo(SuffixRank(r.Suffix));
    }

    private static int SuffixRank(string suffix) => suffix.ToLowerInvariant() switch
    {
        "" => 3,
        "b" => 2,
        "a" => 1,
        _ => 0
    };

    private static (int[] Numbers, string Suffix) ParseVersionComponents(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return ([], string.Empty);

        var trimmed = version.Trim();
        var suffixBuilder = new StringBuilder();
        var idx = trimmed.Length - 1;
        while (idx >= 0 && char.IsLetter(trimmed[idx]))
        {
            suffixBuilder.Insert(0, trimmed[idx]);
            idx--;
        }

        var numericPart = trimmed[..(idx + 1)];
        var numbers = numericPart
            .Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, out var n) ? n : 0)
            .ToArray();

        return (numbers, suffixBuilder.ToString());
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunWingetCommandAsync(
        string wingetPath,
        string arguments,
        CancellationToken token)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = wingetPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(token);
        var stderrTask = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static async Task<int> ExecuteElevatedWingetInstallAsync(
        string wingetPath,
        string packageId,
        CancellationToken token)
    {
        var installArgs = $"install --id {packageId} --exact --silent --accept-package-agreements --accept-source-agreements";

        if (IsCurrentProcessAdministrator())
        {
            var (exitCode, _, _) = await RunWingetCommandAsync(wingetPath, installArgs, token).ConfigureAwait(false);
            return exitCode;
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = wingetPath,
                Arguments = installArgs,
                UseShellExecute = true,
                Verb = "runas"
            }
        };

        process.Start();
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static bool IsCurrentProcessAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static async Task TryExitRunningEverythingAsync(string currentExePath, CancellationToken token)
    {
        if (string.IsNullOrEmpty(currentExePath) || !File.Exists(currentExePath))
            return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = currentExePath,
                Arguments = "-exit",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is not null)
            {
                await proc.WaitForExitAsync(token).ConfigureAwait(false);
            }
            await Task.Delay(500, token).ConfigureAwait(false);
        }
        catch
        {
            // Ignore non-fatal exit attempts; winget/installer handles running instances.
        }
    }

    private static void TryBackupPortableSettings(string currentExePath)
    {
        if (string.IsNullOrEmpty(currentExePath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(currentExePath);
            if (string.IsNullOrEmpty(dir))
                return;

            var appDataEverything = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Everything");

            if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(appDataEverything).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return;

            Directory.CreateDirectory(appDataEverything);

            foreach (var fileName in new[] { "Everything.ini", "Run History.csv" })
            {
                var source = Path.Combine(dir, fileName);
                var dest = Path.Combine(appDataEverything, fileName);
                if (File.Exists(source) && !File.Exists(dest))
                {
                    File.Copy(source, dest, overwrite: false);
                }
            }
        }
        catch
        {
            // Non-fatal best-effort config backup
        }
    }

    private static void TryStartEverything(string exePath)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return;

        try
        {
            if (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)).Length == 0)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "-startup",
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore launch errors
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _periodicCts?.Cancel();
        _periodicCts?.Dispose();
        _operationLock.Dispose();
    }
}
