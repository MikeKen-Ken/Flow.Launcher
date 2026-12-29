using System;
using System.Collections.Generic;
using System.ComponentModel;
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

    internal static readonly TimeSpan DefaultQueryCommandTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan DefaultInstallCommandTimeout = TimeSpan.FromMinutes(10);

    private static readonly Regex WingetVersionLineRegex = new(
        @"^\s*(?:Version|版本)\s*:\s*(?<ver>[^\s]+)\s*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ValidPackageIdRegex = new(
        @"^[A-Za-z0-9._-]+$",
        RegexOptions.Compiled);

    private static readonly Regex SimpleVersionRegex = new(
        @"^\d+(?:\.\d+)*(?<suffix>[ab])?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] AllowedPackageIds =
    [
        WingetStable14PackageId,
        WingetBeta15PackageId,
        WingetAlpha15PackageId
    ];

    private readonly Settings _settings;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private CancellationTokenSource? _periodicCts;
    private int _disposed;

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
            return SelectPreferredInstalledVersion(info.FileVersion, info.ProductVersion);
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string SelectPreferredInstalledVersion(string? fileVersion, string? productVersion)
    {
        var cleanFile = fileVersion?.Trim() ?? string.Empty;
        var cleanProduct = productVersion?.Trim() ?? string.Empty;

        if (!string.IsNullOrEmpty(cleanProduct))
        {
            var prodMatch = SimpleVersionRegex.Match(cleanProduct);
            if (prodMatch.Success && prodMatch.Groups["suffix"].Length > 0)
            {
                if (string.IsNullOrEmpty(cleanFile))
                    return cleanProduct;

                var fileParsed = ParseVersionComponents(cleanFile);
                var prodParsed = ParseVersionComponents(cleanProduct);
                if (CompareNumericParts(fileParsed.Numbers, prodParsed.Numbers) == 0)
                    return cleanProduct;
            }
        }

        return !string.IsNullOrEmpty(cleanFile) ? cleanFile : cleanProduct;
    }

    private static int CompareNumericParts(int[] left, int[] right)
    {
        var maxLen = Math.Max(left.Length, right.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var ln = i < left.Length ? left[i] : 0;
            var rn = i < right.Length ? right[i] : 0;
            if (ln != rn)
                return ln.CompareTo(rn);
        }

        return 0;
    }

    internal static bool IsUpgradePackageIdAllowed(string? packageId) =>
        !string.IsNullOrWhiteSpace(packageId)
        && ValidPackageIdRegex.IsMatch(packageId)
        && AllowedPackageIds.Contains(packageId, StringComparer.OrdinalIgnoreCase);

    public string ResolveTargetPackageId(string? installedVersion = null)
    {
        var normalizedVersion = installedVersion?.Trim();
        if (!string.IsNullOrEmpty(normalizedVersion) && normalizedVersion.StartsWith("1.5", StringComparison.OrdinalIgnoreCase))
            return normalizedVersion.EndsWith("a", StringComparison.OrdinalIgnoreCase)
                ? WingetAlpha15PackageId
                : WingetBeta15PackageId;

        if (_settings.EnableEverything15Support)
            return WingetBeta15PackageId;

        return WingetStable14PackageId;
    }

    public static string? ResolveWingetExecutablePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);

        // Prefer the official AppExecutionAlias path first to prevent PATH hijacking before runas elevation.
        if (!string.IsNullOrEmpty(localAppData))
        {
            var localWindowsApps = Path.Combine(localAppData, "Microsoft", "WindowsApps", "winget.exe");
            if (File.Exists(localWindowsApps) && IsTrustedWingetPath(localWindowsApps, localAppData, programFiles, systemDir))
                return localWindowsApps;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), "winget.exe");
                if (File.Exists(candidate) && IsTrustedWingetPath(candidate, localAppData, programFiles, systemDir))
                    return candidate;
            }
        }

        return null;
    }

    internal static bool IsTrustedWingetPath(
        string? candidatePath,
        string? localAppData,
        string? programFiles,
        string? systemDir)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return false;
        }

        if (!string.Equals(Path.GetFileName(fullPath), "winget.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        var candidateDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(candidateDir))
            return false;

        if (!string.IsNullOrEmpty(localAppData)
            && IsExactDirectory(candidateDir, Path.Combine(localAppData, "Microsoft", "WindowsApps")))
            return true;

        if (!string.IsNullOrEmpty(programFiles)
            && IsSameOrUnderDirectory(candidateDir, Path.Combine(programFiles, "WindowsApps")))
            return true;

        if (!string.IsNullOrEmpty(systemDir)
            && IsSameOrUnderDirectory(candidateDir, systemDir))
            return true;

        return false;
    }

    private static bool IsExactDirectory(string candidateDir, string trustedDir)
    {
        string fullCandidate;
        string fullTrusted;
        try
        {
            fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDir));
            fullTrusted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedDir));
        }
        catch
        {
            return false;
        }

        return string.Equals(fullCandidate, fullTrusted, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrUnderDirectory(string candidateDir, string trustedRoot)
    {
        string fullCandidate;
        string fullRoot;
        try
        {
            fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDir));
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedRoot));
        }
        catch
        {
            return false;
        }

        return string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase)
            || fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<EverythingUpdateCheckResult> CheckForUpdateAsync(
        string? packageIdOverride = null,
        CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new EverythingUpdateCheckResult(false, false, string.Empty, string.Empty, string.Empty, string.Empty, "Disposed");

        var installedPath = GetInstalledBinaryPath();
        var installedVersion = GetInstalledVersion(installedPath);
        var packageId = string.IsNullOrWhiteSpace(packageIdOverride)
            ? ResolveTargetPackageId(installedVersion)
            : packageIdOverride;

        if (!IsUpgradePackageIdAllowed(packageId))
        {
            return new EverythingUpdateCheckResult(
                false,
                false,
                installedPath,
                installedVersion,
                string.Empty,
                packageId,
                "Invalid package ID.");
        }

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
            using var _ = ActiveOperationTracker.BeginOperation();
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

            if (Volatile.Read(ref _disposed) == 0)
            {
                var lockAcquired = false;
                try
                {
                    lockAcquired = await _operationLock.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                    if (lockAcquired && Volatile.Read(ref _disposed) == 0)
                    {
                        _settings.LastEverythingUpdateCheckUtc = DateTime.UtcNow;
                        Main.Context?.API?.SaveSettingJsonStorage<Settings>();
                    }
                }
                catch (ObjectDisposedException)
                {
                    return new EverythingUpdateCheckResult(false, false, installedPath, installedVersion, string.Empty, packageId, "Disposed");
                }
                finally
                {
                    if (lockAcquired)
                    {
                        try
                        {
                            _operationLock.Release();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Ignored if disposed concurrently.
                        }
                    }
                }
            }

            if (Volatile.Read(ref _disposed) != 0)
                return new EverythingUpdateCheckResult(false, false, installedPath, installedVersion, string.Empty, packageId, "Disposed");

            var isUpdateAvailable = !string.IsNullOrEmpty(installedVersion)
                && CompareVersions(availableVersion, installedVersion) > 0;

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
            LogErrorSafe("Failed to check Everything updates via winget", ex);
            return new EverythingUpdateCheckResult(false, false, installedPath, installedVersion, string.Empty, packageId, ex.Message);
        }
    }

    public async Task<EverythingUpgradeResult> UpgradeAsync(
        string? packageIdOverride = null,
        CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, "Disposed");

        bool lockAcquired;
        try
        {
            lockAcquired = await _operationLock.WaitAsync(0, token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, "Disposed");
        }

        if (!lockAcquired)
        {
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, "Upgrade already in progress.");
        }

        try
        {
            using var operationScope = ActiveOperationTracker.BeginOperation();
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

            if (!IsUpgradePackageIdAllowed(packageId))
            {
                return new EverythingUpgradeResult(false, currentPath, currentVersion, "Invalid package ID.");
            }

            TryBackupPortableSettings(currentPath);
            var processName = !string.IsNullOrEmpty(currentPath) ? Path.GetFileNameWithoutExtension(currentPath) : string.Empty;
            var wasInteractiveRunning = !string.IsNullOrEmpty(processName)
                && File.Exists(currentPath)
                && IsInteractiveProcessRunning(processName);
            var upgradedSuccessfully = false;
            var pathToStart = currentPath;
            try
            {
                if (wasInteractiveRunning)
                {
                    await TryExitRunningEverythingAsync(currentPath, token).ConfigureAwait(false);
                }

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

                if (Volatile.Read(ref _disposed) != 0)
                {
                    upgradedSuccessfully = true;
                    return new EverythingUpgradeResult(false, newPath, GetInstalledVersion(newPath), "Disposed");
                }

                if (!string.IsNullOrEmpty(newPath))
                {
                    pathToStart = newPath;
                    _settings.EverythingInstalledPath = newPath;
                }

                if (!string.IsNullOrWhiteSpace(_settings.Everything15InstanceName)
                    && packageId is WingetBeta15PackageId or WingetAlpha15PackageId)
                {
                    _settings.EnableEverything15Support = true;
                }

                upgradedSuccessfully = true;
                if (!string.IsNullOrEmpty(newPath))
                {
                    TryStartEverything(newPath);
                }

                _settings.EverythingManagerInstance.ReloadApi();
                _settings.LastEverythingUpdateCheckUtc = DateTime.UtcNow;
                Main.Context?.API?.SaveSettingJsonStorage<Settings>();

                var newVersion = GetInstalledVersion(newPath);
                return new EverythingUpgradeResult(true, newPath, newVersion);
            }
            finally
            {
                if (!upgradedSuccessfully && wasInteractiveRunning && !string.IsNullOrEmpty(pathToStart) && Volatile.Read(ref _disposed) == 0)
                {
                    await WaitForProcessExitAsync(pathToStart, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                    TryStartEverything(pathToStart);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, "Canceled");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, "Canceled");
        }
        catch (Exception ex)
        {
            LogErrorSafe("Failed to upgrade Everything via winget", ex);
            return new EverythingUpgradeResult(false, GetInstalledBinaryPath(), string.Empty, ex.Message);
        }
        finally
        {
            try
            {
                _operationLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignored if disposed concurrently.
            }
        }
    }

    public void StartPeriodicCheck(PluginInitContext context)
    {
        if (_periodicCts is not null || Volatile.Read(ref _disposed) != 0)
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
                    if (Volatile.Read(ref _disposed) != 0)
                        break;

                    if (_settings.EverythingEnabled && _settings.AutoCheckEverythingUpdates)
                    {
                        var interval = TimeSpan.FromHours(Math.Clamp(_settings.EverythingUpdateCheckIntervalHours, 1, 720));
                        if (DateTime.UtcNow - _settings.LastEverythingUpdateCheckUtc >= interval)
                        {
                            var check = await CheckForUpdateAsync(token: token).ConfigureAwait(false);
                            if (Volatile.Read(ref _disposed) != 0)
                                break;

                            if (check.IsSuccess && check.IsUpdateAvailable)
                            {
                                if (_settings.AutoUpgradeEverything)
                                {
                                    var upgrade = await UpgradeAsync(check.PackageId, token).ConfigureAwait(false);
                                    if (upgrade.Success && Volatile.Read(ref _disposed) == 0)
                                    {
                                        context?.API?.ShowMsg(
                                            Localize.flowlauncher_plugin_everything_upgrade_title(),
                                            Localize.flowlauncher_plugin_everything_upgrade_success(upgrade.InstalledVersion));
                                    }
                                }
                                else
                                {
                                    context?.API?.ShowMsg(
                                        Localize.flowlauncher_plugin_everything_upgrade_title(),
                                        Localize.flowlauncher_plugin_everything_update_available(check.AvailableVersion));
                                }
                            }
                        }
                    }
                }
                while (Volatile.Read(ref _disposed) == 0 && await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // expected on plugin unload
            }
            catch (ObjectDisposedException)
            {
                // expected on plugin unload
            }
            catch (Exception ex)
            {
                LogErrorSafe("Periodic Everything update check failed", ex, context?.API);
            }
        }, token);
    }

    private static void LogErrorSafe(string message, Exception ex, IPublicAPI? api = null)
    {
        try
        {
            (api ?? Main.Context?.API)?.LogError(nameof(EverythingUpdateService), $"{message}: {ex}");
        }
        catch
        {
            // Ignore logging errors in background handlers.
        }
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

    internal static async Task<(int ExitCode, string Stdout, string Stderr)> RunWingetCommandAsync(
        string wingetPath,
        string arguments,
        CancellationToken token,
        TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? DefaultQueryCommandTimeout;
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);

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
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;
        try
        {
            stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
            stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException($"Winget command timed out after {effectiveTimeout.TotalSeconds:0.##} seconds.");
        }
        finally
        {
            if (linkedCts.IsCancellationRequested)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Best-effort cleanup when cancelled or timed out.
                }
            }

            await Task.WhenAll(
                ObserveOutputTaskAsync(stdoutTask),
                ObserveOutputTaskAsync(stderrTask)).ConfigureAwait(false);
        }
    }

    private static async Task ObserveOutputTaskAsync(Task<string>? task)
    {
        if (task is null)
            return;

        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Safely observe canceled/aborted stream read tasks so no UnobservedTaskException leaks.
        }
    }

    private static async Task<int> ExecuteElevatedWingetInstallAsync(
        string wingetPath,
        string packageId,
        CancellationToken token,
        TimeSpan? timeout = null)
    {
        if (!IsUpgradePackageIdAllowed(packageId))
            throw new ArgumentException("Invalid package ID.", nameof(packageId));

        var effectiveTimeout = timeout ?? DefaultInstallCommandTimeout;
        var installArgs = $"install --id {packageId} --exact --silent --accept-package-agreements --accept-source-agreements";

        if (IsCurrentProcessAdministrator())
        {
            var (exitCode, _, _) = await RunWingetCommandAsync(wingetPath, installArgs, token, effectiveTimeout).ConfigureAwait(false);
            return exitCode;
        }

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);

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
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException($"Winget elevated install timed out after {effectiveTimeout.TotalSeconds:0.##} seconds.");
        }
        finally
        {
            if (linkedCts.IsCancellationRequested)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Elevated process may deny Kill from non-elevated caller or already exited.
                }
            }
        }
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

        var processName = Path.GetFileNameWithoutExtension(currentExePath);
        if (string.IsNullOrEmpty(processName) || !IsInteractiveProcessRunning(processName))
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

            await WaitForProcessExitAsync(currentExePath, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Ignore non-fatal exit attempts; winget/installer handles running instances.
        }
    }

    private static async Task WaitForProcessExitAsync(string exePath, TimeSpan timeout, CancellationToken token)
    {
        var processName = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(processName))
            return;

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            token.ThrowIfCancellationRequested();
            if (!IsInteractiveProcessRunning(processName))
                return;

            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    internal static bool HasRunningInteractiveProcess(IEnumerable<int> processSessionIds, int currentSessionId) =>
        processSessionIds.Any(sessionId => sessionId == currentSessionId);

    private static bool IsInteractiveProcessRunning(string processName)
    {
        using var current = Process.GetCurrentProcess();
        var currentSessionId = current.SessionId;
        var processes = Process.GetProcessesByName(processName);
        var sessionIds = new List<int>(processes.Length);
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    sessionIds.Add(p.SessionId);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Elevated/Session-0 service processes may deny access; ignore so they never masquerade as the tray client.
                }
            }
        }
        finally
        {
            foreach (var p in processes)
            {
                p.Dispose();
            }
        }

        return HasRunningInteractiveProcess(sessionIds, currentSessionId);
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
            if (!IsInteractiveProcessRunning(Path.GetFileNameWithoutExtension(exePath)))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "-startup",
                    UseShellExecute = true
                })?.Dispose();
            }
        }
        catch
        {
            // Ignore launch errors
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _periodicCts?.Cancel();
        _periodicCts?.Dispose();
        _periodicCts = null;
        _operationLock.Dispose();
    }
}
