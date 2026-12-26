using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Squirrel;

namespace Flow.Launcher.Core
{
    public class Updater
    {
        public string GitHubRepository { get; init; }

        private static readonly string ClassName = nameof(Updater);

        private readonly IPublicAPI _api;

        public Updater(IPublicAPI publicAPI, string gitHubRepository)
        {
            _api = publicAPI;
            GitHubRepository = gitHubRepository;
        }

        private SemaphoreSlim UpdateLock { get; } = new SemaphoreSlim(1);

        public async Task UpdateAppAsync(bool silentUpdate = true, CancellationToken cancellationToken = default)
        {
            if (!silentUpdate)
            {
                if (!await UpdateLock.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
                {
                    _api.ShowMsgBox(Localize.update_flowlauncher_already_checking(),
                        Localize.update_flowlauncher_update_check());
                    return;
                }
            }
            else
            {
                await UpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            _api.LogInfo(ClassName, silentUpdate ? "Starting silent update check" : "Starting manual update check");

            try
            {
                if (silentUpdate)
                {
                    var silentResult = await ExecuteUpdateAsync(null, cancellationToken).ConfigureAwait(false);
                    if (silentResult.Status == UpdateStatus.Applied && !cancellationToken.IsCancellationRequested)
                        PresentUpdateResult(silentResult, cancellationToken);
                    return;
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
                            result = await ExecuteUpdateAsync(reportProgress, cts.Token).ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            result = UpdateAttemptResult.Failed(e, cts.Token);
                        }
                    },
                    cts.Cancel).ConfigureAwait(false);

                if (cts.IsCancellationRequested || result?.Status == UpdateStatus.Cancelled)
                    return;

                PresentUpdateResult(result, cts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown cancellation requested by caller.
            }
            catch (Exception e)
            {
                PresentUpdateFailure(e, silentUpdate, cancellationToken);
            }
            finally
            {
                UpdateLock.Release();
            }
        }

        private async Task<UpdateAttemptResult> ExecuteUpdateAsync(
            Action<double> reportProgress,
            CancellationToken token)
        {
            ReportProgress(reportProgress, 5);

            using var updateManager = await GitHubUpdateManagerAsync(GitHubRepository, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // CheckForUpdate returns a useful result only when the app is Squirrel-installed.
            var newUpdateInfo = await updateManager
                .CheckForUpdate(progress: p => ReportProgress(reportProgress, 5 + p * 0.25))
                .ConfigureAwait(false);

            if (newUpdateInfo?.FutureReleaseEntry == null)
            {
                _api.LogInfo(ClassName, "CheckForUpdate returned no future release. This install may not support in-app updates.");
                return UpdateAttemptResult.NotAvailable();
            }

            var newReleaseVersion =
                SemanticVersioning.Version.Parse(newUpdateInfo.FutureReleaseEntry.Version.ToString());
            var currentVersion = SemanticVersioning.Version.Parse(Constant.Version);

            _api.LogInfo(ClassName, $"Future Release <{Formatted(newUpdateInfo.FutureReleaseEntry)}>");

            if (newReleaseVersion <= currentVersion)
                return UpdateAttemptResult.AlreadyLatest();

            token.ThrowIfCancellationRequested();
            ReportProgress(reportProgress, 30);

            await updateManager
                .DownloadReleases(newUpdateInfo.ReleasesToApply, p => ReportProgress(reportProgress, 30 + p * 0.55))
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            ReportProgress(reportProgress, 85);

            await updateManager.ApplyReleases(newUpdateInfo).ConfigureAwait(false);

            if (DataLocation.PortableDataLocationInUse())
            {
                var targetDestination = updateManager.RootAppDirectory +
                                        $"\\app-{newReleaseVersion}\\{DataLocation.PortableFolderName}";
                FilesFolders.CopyAll(DataLocation.PortableDataPath, targetDestination, (s) => _api.ShowMsgBox(s));
                if (!FilesFolders.VerifyBothFolderFilesEqual(DataLocation.PortableDataPath, targetDestination,
                        (s) => _api.ShowMsgBox(s)))
                    _api.ShowMsgBox(Localize.update_flowlauncher_fail_moving_portable_user_profile_data(
                        DataLocation.PortableDataPath, targetDestination));
            }
            else
            {
                await updateManager.CreateUninstallerRegistryEntry().ConfigureAwait(false);
            }

            var newVersionTips = NewVersionTips(newReleaseVersion.ToString());
            _api.LogInfo(ClassName, $"Update success:{newVersionTips}");
            ReportProgress(reportProgress, 99);

            return UpdateAttemptResult.Applied(newVersionTips);
        }

        private void PresentUpdateResult(UpdateAttemptResult result, CancellationToken userToken = default)
        {
            if (result == null)
                return;

            switch (result.Status)
            {
                case UpdateStatus.AlreadyLatest:
                    _api.ShowMsgBox(Localize.update_flowlauncher_already_on_latest());
                    return;
                case UpdateStatus.NotAvailable:
                    _api.ShowMsgBox(Localize.update_flowlauncher_not_squirrel(),
                        Localize.update_flowlauncher_fail());
                    return;
                case UpdateStatus.Applied:
                    if (_api.ShowMsgBox(result.NewVersionTips, Localize.update_flowlauncher_new_update(),
                            MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    {
                        UpdateManager.RestartApp(Constant.ApplicationFileName);
                    }
                    return;
                case UpdateStatus.Failed:
                    PresentUpdateFailure(result.Error, silentUpdate: false, userToken);
                    return;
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
        private static Task<UpdateManager> GitHubUpdateManagerAsync(
            string repository,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var latestUrl = $"{repository.TrimEnd('/')}/releases/latest/download";
            return Task.FromResult(new UpdateManager(latestUrl, urlDownloader: new HttpFileDownloader(token)));
        }

        private static string NewVersionTips(string version)
        {
            var tips = Localize.newVersionTips(version);

            return tips;
        }

        private static readonly JsonSerializerOptions IndentedJsonOptions = new()
        {
            WriteIndented = true
        };

        private static string Formatted<T>(T t)
        {
            return JsonSerializer.Serialize(t, IndentedJsonOptions);
        }

        private static void ReportProgress(Action<double> reportProgress, double value)
        {
            if (reportProgress == null)
                return;

            reportProgress(Math.Clamp(value, 0, 99));
        }

        private enum UpdateStatus
        {
            AlreadyLatest,
            Applied,
            NotAvailable,
            Cancelled,
            Failed
        }

        private sealed class UpdateAttemptResult
        {
            public UpdateStatus Status { get; private init; }
            public string NewVersionTips { get; private init; }
            public Exception Error { get; private init; }

            public static UpdateAttemptResult AlreadyLatest() => new() { Status = UpdateStatus.AlreadyLatest };

            public static UpdateAttemptResult Applied(string newVersionTips) => new()
            {
                Status = UpdateStatus.Applied,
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
