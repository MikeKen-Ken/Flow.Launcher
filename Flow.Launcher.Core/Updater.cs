using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedCommands;
using Squirrel;

namespace Flow.Launcher.Core
{
    public class Updater
    {
        public const string StartHiddenArgument = "--start-hidden";

        public string GitHubRepository { get; init; }

        private static readonly string ClassName = nameof(Updater);

        private readonly IPublicAPI _api;
        private readonly Func<CancellationToken, Task<IUpdateSession>> _sessionFactory;
        private readonly Action<bool> _restartApp;
        private readonly Func<string> _currentVersionProvider;
        private readonly Func<bool> _canSquirrelRestart;
        private readonly Func<bool> _portableDataInUse;
        private readonly Func<string> _portableDataPath;
        private readonly Action<string, string, Func<string, MessageBoxResult>> _copyPortableData;
        private readonly Func<string, string, Func<string, MessageBoxResult>, bool> _verifyPortableData;
        private readonly Action<string, Func<string, MessageBoxResult>> _removeDirectory;

        private SemanticVersioning.Version _appliedVersion;
        private int _activeChecks;

        public string PendingRestartVersion => Volatile.Read(ref _appliedVersion)?.ToString();

        public bool IsUpdateInProgress => Volatile.Read(ref _activeChecks) > 0;

        public event EventHandler<string> UpdateReadyForRestart;

        public Updater(IPublicAPI publicAPI, string gitHubRepository)
            : this(
                publicAPI,
                gitHubRepository,
                sessionFactory: null,
                restartApp: null,
                currentVersionProvider: null,
                canSquirrelRestart: null)
        {
        }

        internal Updater(
            IPublicAPI publicAPI,
            string gitHubRepository,
            Func<CancellationToken, Task<IUpdateSession>> sessionFactory,
            Action<bool> restartApp = null,
            Func<string> currentVersionProvider = null,
            Func<bool> canSquirrelRestart = null,
            Func<bool> portableDataInUse = null,
            Func<string> portableDataPath = null,
            Action<string, string, Func<string, MessageBoxResult>> copyPortableData = null,
            Func<string, string, Func<string, MessageBoxResult>, bool> verifyPortableData = null,
            Action<string, Func<string, MessageBoxResult>> removeDirectory = null)
        {
            _api = publicAPI;
            GitHubRepository = gitHubRepository;
            _sessionFactory = sessionFactory ?? DefaultSessionFactoryAsync;
            _restartApp = restartApp ?? DefaultRestartApp;
            _currentVersionProvider = currentVersionProvider ?? (() => Constant.Version);
            _canSquirrelRestart = canSquirrelRestart ?? DefaultCanSquirrelRestart;
            _portableDataInUse = portableDataInUse ?? DataLocation.PortableDataLocationInUse;
            _portableDataPath = portableDataPath ?? (() => DataLocation.PortableDataPath);
            _copyPortableData = copyPortableData ?? FilesFolders.CopyAll;
            _verifyPortableData = verifyPortableData ?? FilesFolders.VerifyBothFolderFilesEqual;
            _removeDirectory = removeDirectory ?? DefaultRemoveDirectory;
        }

        private SemaphoreSlim UpdateLock { get; } = new SemaphoreSlim(1);

        public Task UpdateAppAsync(bool silentUpdate = true, CancellationToken cancellationToken = default) =>
            CheckAndApplyUpdateAsync(silentUpdate, cancellationToken);

        public async Task<UpdateCheckOutcome> CheckAndApplyUpdateAsync(
            bool silentUpdate = true,
            CancellationToken cancellationToken = default)
        {
            var lockAcquired = false;
            try
            {
                if (!silentUpdate)
                {
                    if (!await UpdateLock.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
                    {
                        _api.ShowMsgBox(Localize.update_flowlauncher_already_checking(),
                            Localize.update_flowlauncher_update_check());
                        return UpdateCheckOutcome.AlreadyLatest;
                    }
                }
                else
                {
                    await UpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                lockAcquired = true;
                Interlocked.Increment(ref _activeChecks);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return UpdateCheckOutcome.Cancelled;
            }

            _api.LogInfo(ClassName, silentUpdate ? "Starting silent update check" : "Starting manual update check");

            try
            {
                if (silentUpdate)
                {
                    var silentResult = await ExecuteUpdateAsync(null, silentUpdate: true, cancellationToken)
                        .ConfigureAwait(false);
                    return PresentSilentOutcome(silentResult, cancellationToken);
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                UpdateAttemptResult result = null;

                await _api.ShowProgressBoxAsync(
                    Localize.update_flowlauncher_update_check(),
                    async reportProgress =>
                    {
                        // ProgressBoxEx re-invokes this callback with null after an exception.
                        if (reportProgress == null)
                            return;

                        try
                        {
                            result = await ExecuteUpdateAsync(reportProgress, silentUpdate: false, cts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            result = UpdateAttemptResult.Failed(e, cts.Token);
                        }
                    },
                    cts.Cancel).ConfigureAwait(false);

                if (cts.IsCancellationRequested || result?.Status == UpdateStatus.Cancelled)
                    return UpdateCheckOutcome.Cancelled;

                return PresentManualResult(result, cts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown cancellation requested by caller.
                return UpdateCheckOutcome.Cancelled;
            }
            catch (Exception e)
            {
                PresentUpdateFailure(e, silentUpdate, cancellationToken);
                return UpdateCheckOutcome.TransientFailure;
            }
            finally
            {
                if (lockAcquired)
                {
                    Interlocked.Decrement(ref _activeChecks);
                    UpdateLock.Release();
                }
            }
        }

        public bool TrySilentRestartForPendingUpdate()
        {
            var pendingVersion = PendingRestartVersion;
            if (string.IsNullOrEmpty(pendingVersion))
                return false;

            if (!_canSquirrelRestart())
            {
                _api.LogInfo(ClassName, $"Skipping silent restart for update {pendingVersion}: Update.exe was not found in {Constant.ApplicationDirectory}.");
                return false;
            }

            _api.SaveAppAllSettings();
            _restartApp(true);
            return true;
        }

        public bool CanSquirrelRestart() => _canSquirrelRestart();

        private async Task<UpdateAttemptResult> ExecuteUpdateAsync(
            Action<double> reportProgress,
            bool silentUpdate,
            CancellationToken token)
        {
            ReportProgress(reportProgress, 5);

            using var updateSession = await _sessionFactory(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // CheckForUpdate returns a useful result only when the app is Squirrel-installed.
            var candidate = await updateSession
                .CheckForUpdateAsync(p => ReportProgress(reportProgress, 5 + p * 0.25))
                .ConfigureAwait(false);

            if (candidate == null || string.IsNullOrWhiteSpace(candidate.Version))
            {
                _api.LogInfo(ClassName, "CheckForUpdate returned no future release. This install may not support in-app updates.");
                return UpdateAttemptResult.NotAvailable();
            }

            var newReleaseVersion = SemanticVersioning.Version.Parse(candidate.Version);
            var currentVersion = SemanticVersioning.Version.Parse(_currentVersionProvider());

            _api.LogInfo(ClassName, $"Future Release <{candidate.FormattedDetails ?? candidate.Version}>");

            if (newReleaseVersion <= currentVersion)
                return UpdateAttemptResult.AlreadyLatest();

            var alreadyApplied = Volatile.Read(ref _appliedVersion);
            if (alreadyApplied != null && newReleaseVersion <= alreadyApplied)
            {
                var appliedVersionText = alreadyApplied.ToString();
                _api.LogInfo(ClassName, $"Update {appliedVersionText} is already downloaded and applied; skipping duplicate download.");
                ReportProgress(reportProgress, 99);
                return UpdateAttemptResult.AlreadyApplied(appliedVersionText, NewVersionTips(appliedVersionText));
            }

            token.ThrowIfCancellationRequested();
            ReportProgress(reportProgress, 30);

            await updateSession
                .DownloadReleasesAsync(candidate, p => ReportProgress(reportProgress, 30 + p * 0.55))
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            ReportProgress(reportProgress, 85);

            await updateSession.ApplyReleasesAsync(candidate).ConfigureAwait(false);

            if (_portableDataInUse())
            {
                _api.SaveAppAllSettings();

                var sourcePath = _portableDataPath();
                var targetDestination = updateSession.RootAppDirectory +
                                        $"\\app-{newReleaseVersion}\\{DataLocation.PortableFolderName}";
                var copyErrors = silentUpdate ? new List<string>() : null;
                Func<string, MessageBoxResult> errorHandler = silentUpdate
                    ? msg =>
                    {
                        copyErrors.Add(msg);
                        _api.LogError(ClassName, $"Portable data copy error: {msg}");
                        return MessageBoxResult.OK;
                    }
                    : s => _api.ShowMsgBox(s);

                if (silentUpdate)
                {
                    TryRemoveDirectory(targetDestination, errorHandler);
                }

                bool verified;
                try
                {
                    _copyPortableData(sourcePath, targetDestination, errorHandler);
                    verified = _verifyPortableData(sourcePath, targetDestination, errorHandler);
                }
                catch when (silentUpdate)
                {
                    TryRemoveDirectory(targetDestination, msg =>
                    {
                        _api.LogError(ClassName, $"Portable data cleanup error: {msg}");
                        return MessageBoxResult.OK;
                    });
                    throw;
                }

                if (silentUpdate && ((copyErrors != null && copyErrors.Count > 0) || !verified))
                {
                    TryRemoveDirectory(targetDestination, msg =>
                    {
                        _api.LogError(ClassName, $"Portable data cleanup error: {msg}");
                        return MessageBoxResult.OK;
                    });
                    throw new IOException(
                        $"Failed to copy or verify portable user data from '{sourcePath}' to '{targetDestination}'.");
                }

                if (!silentUpdate && !verified)
                {
                    _api.ShowMsgBox(Localize.update_flowlauncher_fail_moving_portable_user_profile_data(
                        sourcePath, targetDestination));
                }
            }
            else
            {
                await updateSession.CreateUninstallerRegistryEntryAsync().ConfigureAwait(false);
            }

            Volatile.Write(ref _appliedVersion, newReleaseVersion);

            var versionText = newReleaseVersion.ToString();
            var newVersionTips = NewVersionTips(versionText);
            _api.LogInfo(ClassName, $"Update success:{newVersionTips}");
            ReportProgress(reportProgress, 99);

            return UpdateAttemptResult.Applied(versionText, newVersionTips);
        }

        private UpdateCheckOutcome PresentSilentOutcome(UpdateAttemptResult result, CancellationToken cancellationToken)
        {
            if (result == null)
                return UpdateCheckOutcome.TransientFailure;

            switch (result.Status)
            {
                case UpdateStatus.AlreadyLatest:
                    return UpdateCheckOutcome.AlreadyLatest;
                case UpdateStatus.NotAvailable:
                    return UpdateCheckOutcome.NotAvailable;
                case UpdateStatus.Cancelled:
                    return UpdateCheckOutcome.Cancelled;
                case UpdateStatus.Applied:
                    _api.LogInfo(ClassName, $"Update {result.Version} is ready for silent restart.");
                    UpdateReadyForRestart?.Invoke(this, result.Version);
                    return UpdateCheckOutcome.AppliedPendingRestart;
                case UpdateStatus.AlreadyApplied:
                    _api.LogInfo(ClassName, $"Update {result.Version} remains ready for silent restart.");
                    UpdateReadyForRestart?.Invoke(this, result.Version);
                    return UpdateCheckOutcome.AlreadyAppliedPendingRestart;
                case UpdateStatus.Failed:
                    if (IsUserCancellation(result.Error, cancellationToken))
                        return UpdateCheckOutcome.Cancelled;
                    PresentUpdateFailure(result.Error, silentUpdate: true, cancellationToken);
                    return UpdateCheckOutcome.TransientFailure;
                default:
                    return UpdateCheckOutcome.TransientFailure;
            }
        }

        private UpdateCheckOutcome PresentManualResult(UpdateAttemptResult result, CancellationToken userToken = default)
        {
            if (result == null)
                return UpdateCheckOutcome.TransientFailure;

            switch (result.Status)
            {
                case UpdateStatus.AlreadyLatest:
                    _api.ShowMsgBox(Localize.update_flowlauncher_already_on_latest());
                    return UpdateCheckOutcome.AlreadyLatest;
                case UpdateStatus.NotAvailable:
                    _api.ShowMsgBox(Localize.update_flowlauncher_not_squirrel(),
                        Localize.update_flowlauncher_fail());
                    return UpdateCheckOutcome.NotAvailable;
                case UpdateStatus.Applied:
                case UpdateStatus.AlreadyApplied:
                    if (_api.ShowMsgBox(result.NewVersionTips, Localize.update_flowlauncher_new_update(),
                            MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    {
                        if (_canSquirrelRestart())
                        {
                            _api.SaveAppAllSettings();
                            _restartApp(false);
                        }
                        else
                        {
                            _api.LogInfo(ClassName, $"Skipping manual restart for update {result.Version}: Update.exe was not found in {Constant.ApplicationDirectory}.");
                        }
                    }

                    return result.Status == UpdateStatus.Applied
                        ? UpdateCheckOutcome.AppliedPendingRestart
                        : UpdateCheckOutcome.AlreadyAppliedPendingRestart;
                case UpdateStatus.Cancelled:
                    return UpdateCheckOutcome.Cancelled;
                case UpdateStatus.Failed:
                    PresentUpdateFailure(result.Error, silentUpdate: false, userToken);
                    return UpdateCheckOutcome.TransientFailure;
                default:
                    return UpdateCheckOutcome.TransientFailure;
            }
        }

        private void PresentUpdateFailure(Exception e, bool silentUpdate, CancellationToken userToken = default)
        {
            if (IsUserCancellation(e, userToken))
                return;

            if (IsNetworkError(e))
            {
                _api.LogException(ClassName,
                    "Check your connection and proxy settings for GitHub releases (api.github.com, github.com, release-assets.githubusercontent.com).", e);
            }
            else
            {
                _api.LogException(ClassName, $"Error Occurred", e);
            }

            if (silentUpdate)
                return;

            var detail = IsNetworkError(e)
                ? $"{Localize.update_flowlauncher_check_connection()}\n\n{e.Message}\n{GitHubRepository}/releases"
                : string.IsNullOrWhiteSpace(e.Message)
                    ? Localize.update_flowlauncher_update_error()
                    : e.Message;

            _api.ShowMsgBox(detail, Localize.update_flowlauncher_fail());
        }

        internal static bool IsUserCancellation(Exception e, CancellationToken userToken = default) =>
            userToken.CanBeCanceled && userToken.IsCancellationRequested && e is OperationCanceledException;

        internal static bool IsNetworkError(Exception e) =>
            e is HttpRequestException or WebException or SocketException or IOException or TimeoutException ||
            e?.InnerException is TimeoutException or IOException or SocketException;

        // Skip api.github.com: it is a separate host, has no mirror fallback, and a missing
        // User-Agent returns 403 immediately. GitHub's /releases/latest/download already
        // resolves the latest stable asset; HttpFileDownloader then retries via mirrors.
        private Task<IUpdateSession> DefaultSessionFactoryAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var latestUrl = $"{GitHubRepository.TrimEnd('/')}/releases/latest/download";
            IUpdateSession session = new SquirrelUpdateSession(
                new UpdateManager(latestUrl, urlDownloader: new HttpFileDownloader(token)));
            return Task.FromResult(session);
        }

        private static bool DefaultCanSquirrelRestart() =>
            File.Exists(Path.Combine(Constant.ApplicationDirectory, "Update.exe"));

        private static void DefaultRemoveDirectory(string path, Func<string, MessageBoxResult> errorHandler)
        {
            if (Directory.Exists(path))
            {
                FilesFolders.RemoveFolderIfExists(path, errorHandler);
            }
        }

        private void TryRemoveDirectory(string path, Func<string, MessageBoxResult> errorHandler)
        {
            try
            {
                _removeDirectory(path, errorHandler);
            }
            catch (Exception e)
            {
                _api.LogError(ClassName, $"Failed to remove directory '{path}': {e.Message}");
            }
        }

        private static void DefaultRestartApp(bool startHidden)
        {
            if (startHidden)
            {
                UpdateManager.RestartApp(Constant.ApplicationFileName, StartHiddenArgument);
            }
            else
            {
                UpdateManager.RestartApp(Constant.ApplicationFileName);
            }
        }

        private static string NewVersionTips(string version) => Localize.newVersionTips(version);

        private static readonly JsonSerializerOptions IndentedJsonOptions = new()
        {
            WriteIndented = true
        };

        private static string Formatted<T>(T t) => JsonSerializer.Serialize(t, IndentedJsonOptions);

        private static void ReportProgress(Action<double> reportProgress, double value)
        {
            if (reportProgress == null)
                return;

            reportProgress(Math.Clamp(value, 0, 99));
        }

        internal sealed record UpdateCandidate(string Version, string FormattedDetails);

        internal interface IUpdateSession : IDisposable
        {
            string RootAppDirectory { get; }
            Task<UpdateCandidate> CheckForUpdateAsync(Action<int> progress);
            Task DownloadReleasesAsync(UpdateCandidate candidate, Action<int> progress);
            Task ApplyReleasesAsync(UpdateCandidate candidate);
            Task CreateUninstallerRegistryEntryAsync();
        }

        private sealed class SquirrelUpdateSession : IUpdateSession
        {
            private readonly UpdateManager _manager;
            private UpdateInfo _lastUpdateInfo;

            public SquirrelUpdateSession(UpdateManager manager) => _manager = manager;

            public string RootAppDirectory => _manager.RootAppDirectory;

            public async Task<UpdateCandidate> CheckForUpdateAsync(Action<int> progress)
            {
                _lastUpdateInfo = await _manager.CheckForUpdate(progress: progress).ConfigureAwait(false);
                if (_lastUpdateInfo?.FutureReleaseEntry == null)
                    return null;

                return new UpdateCandidate(
                    _lastUpdateInfo.FutureReleaseEntry.Version.ToString(),
                    Formatted(_lastUpdateInfo.FutureReleaseEntry));
            }

            public Task DownloadReleasesAsync(UpdateCandidate candidate, Action<int> progress)
            {
                if (_lastUpdateInfo == null)
                    throw new InvalidOperationException("CheckForUpdateAsync must be called before downloading releases.");

                return _manager.DownloadReleases(_lastUpdateInfo.ReleasesToApply, progress);
            }

            public Task ApplyReleasesAsync(UpdateCandidate candidate)
            {
                if (_lastUpdateInfo == null)
                    throw new InvalidOperationException("CheckForUpdateAsync must be called before applying releases.");

                return _manager.ApplyReleases(_lastUpdateInfo);
            }

            public Task CreateUninstallerRegistryEntryAsync() => _manager.CreateUninstallerRegistryEntry();

            public void Dispose() => _manager.Dispose();
        }

        private enum UpdateStatus
        {
            AlreadyLatest,
            Applied,
            AlreadyApplied,
            NotAvailable,
            Cancelled,
            Failed
        }

        private sealed class UpdateAttemptResult
        {
            public UpdateStatus Status { get; private init; }
            public string Version { get; private init; }
            public string NewVersionTips { get; private init; }
            public Exception Error { get; private init; }

            public static UpdateAttemptResult AlreadyLatest() => new() { Status = UpdateStatus.AlreadyLatest };

            public static UpdateAttemptResult Applied(string version, string newVersionTips) => new()
            {
                Status = UpdateStatus.Applied,
                Version = version,
                NewVersionTips = newVersionTips
            };

            public static UpdateAttemptResult AlreadyApplied(string version, string newVersionTips) => new()
            {
                Status = UpdateStatus.AlreadyApplied,
                Version = version,
                NewVersionTips = newVersionTips
            };

            public static UpdateAttemptResult NotAvailable() => new() { Status = UpdateStatus.NotAvailable };

            public static UpdateAttemptResult Failed(Exception error, CancellationToken userToken = default) =>
                IsUserCancellation(error, userToken)
                    ? new UpdateAttemptResult { Status = UpdateStatus.Cancelled }
                    : new UpdateAttemptResult { Status = UpdateStatus.Failed, Error = error };
        }
    }
}
