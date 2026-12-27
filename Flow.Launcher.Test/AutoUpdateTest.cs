using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Core;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Infrastructure.Storage;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
public class AutoUpdateTest
{
    private IPublicAPI _previousApi;

    [OneTimeSetUp]
    public void ConfigureServices()
    {
        try
        {
            var services = new Mock<IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API);
            Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured by another test fixture in this process.
        }
    }

    [SetUp]
    public void SetUp()
    {
        _previousApi = App.API;
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        SetAppApi(api.Object);
    }

    [TearDown]
    public void TearDown()
    {
        SetAppApi(_previousApi);
    }

    private static void SetAppApi(IPublicAPI api)
    {
        typeof(App).GetProperty(nameof(App.API), BindingFlags.Public | BindingFlags.Static)
            ?.SetValue(null, api);
    }

    [Test]
    public void Settings_AutoUpdates_DefaultsToTrueAndRaisesPropertyChanged()
    {
        var settings = new Settings();
        Assert.That(settings.AutoUpdates, Is.True);

        var changedProperties = new List<string>();
        ((INotifyPropertyChanged)settings).PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        settings.AutoUpdates = false;
        settings.AutoUpdates = false;
        settings.AutoUpdates = true;

        Assert.That(changedProperties, Is.EqualTo(new[] { nameof(Settings.AutoUpdates), nameof(Settings.AutoUpdates) }));
    }

    [TestCase(new[] { "Flow.Launcher.exe", "--start-hidden" }, true)]
    [TestCase(new[] { "Flow.Launcher.exe", "--START-HIDDEN" }, true)]
    [TestCase(new[] { "Flow.Launcher.exe", "--search-folder", "C:\\temp" }, false)]
    [TestCase(new string[0], false)]
    public void App_HasStartHiddenArgument_MatchesCaseInsensitively(string[] args, bool expected)
    {
        Assert.That(App.HasStartHiddenArgument(args), Is.EqualTo(expected));
    }

    [Test]
    public async Task Updater_SilentUpdate_AppliesOnceDeduplicatesAndUpgradesToNewerVersionAsync()
    {
        var session = new FakeUpdateSession("2.1.50");
        var api = CreateApiMock(out var msgBoxCalls, out _, out _);
        var readyVersions = new List<string>();
        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            restartApp: _ => { },
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true);
        updater.UpdateReadyForRestart += (_, v) => readyVersions.Add(v);

        var first = await updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        Assert.That(first, Is.EqualTo(UpdateCheckOutcome.AppliedPendingRestart));
        Assert.That(updater.PendingRestartVersion, Is.EqualTo("2.1.50"));
        Assert.That(session.DownloadCalls, Is.EqualTo(1));
        Assert.That(session.ApplyCalls, Is.EqualTo(1));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(0));
        Assert.That(readyVersions, Is.EqualTo(new[] { "2.1.50" }));

        var duplicate = await updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        Assert.That(duplicate, Is.EqualTo(UpdateCheckOutcome.AlreadyAppliedPendingRestart));
        Assert.That(session.DownloadCalls, Is.EqualTo(1));
        Assert.That(session.ApplyCalls, Is.EqualTo(1));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(0));

        session.NextVersion = "2.1.51";
        var upgraded = await updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        Assert.That(upgraded, Is.EqualTo(UpdateCheckOutcome.AppliedPendingRestart));
        Assert.That(updater.PendingRestartVersion, Is.EqualTo("2.1.51"));
        Assert.That(session.DownloadCalls, Is.EqualTo(2));
        Assert.That(session.ApplyCalls, Is.EqualTo(2));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(0));
        Assert.That(readyVersions, Is.EqualTo(new[] { "2.1.50", "2.1.50", "2.1.51" }));
    }

    [Test]
    public async Task Updater_ManualCheck_WhenAlreadyApplied_SkipsDownloadAndSavesBeforeRestartAsync()
    {
        var session = new FakeUpdateSession("2.1.50");
        var events = new List<string>();
        var api = CreateApiMock(out var msgBoxCalls, out _, out _);
        api.Setup(a => a.SaveAppAllSettings()).Callback(() => events.Add("save"));
        api.Setup(a => a.ShowMsgBox(
                It.IsAny<string>(),
                It.IsAny<string>(),
                MessageBoxButton.YesNo,
                It.IsAny<MessageBoxImage>(),
                It.IsAny<MessageBoxResult>()))
            .Callback<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((msg, caption, _, _, _) => msgBoxCalls.Add((msg, caption)))
            .Returns(MessageBoxResult.Yes);

        bool? restartStartHidden = null;
        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            restartApp: startHidden =>
            {
                events.Add("restart");
                restartStartHidden = startHidden;
            },
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true);

        await updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        Assert.That(session.DownloadCalls, Is.EqualTo(1));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(0));

        var manualOutcome = await updater.CheckAndApplyUpdateAsync(silentUpdate: false);
        Assert.That(manualOutcome, Is.EqualTo(UpdateCheckOutcome.AlreadyAppliedPendingRestart));
        Assert.That(session.DownloadCalls, Is.EqualTo(1));
        Assert.That(session.ApplyCalls, Is.EqualTo(1));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(1));
        Assert.That(events, Is.EqualTo(new[] { "save", "restart" }));
        Assert.That(restartStartHidden, Is.False);
    }

    [Test]
    public async Task Updater_NotAvailableAndTransientFailure_RespectSilentFlagAsync()
    {
        var api = CreateApiMock(out var msgBoxCalls, out _, out _);

        var unavailableSession = new FakeUpdateSession(nextVersion: null);
        var unavailableUpdater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(unavailableSession),
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true);

        Assert.That(await unavailableUpdater.CheckAndApplyUpdateAsync(silentUpdate: true), Is.EqualTo(UpdateCheckOutcome.NotAvailable));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(0));
        Assert.That(await unavailableUpdater.CheckAndApplyUpdateAsync(silentUpdate: false), Is.EqualTo(UpdateCheckOutcome.NotAvailable));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(1));

        msgBoxCalls.Clear();
        var failingUpdater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromException<Updater.IUpdateSession>(new HttpRequestException("offline")),
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true);

        Assert.That(await failingUpdater.CheckAndApplyUpdateAsync(silentUpdate: true), Is.EqualTo(UpdateCheckOutcome.TransientFailure));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(0));
        Assert.That(await failingUpdater.CheckAndApplyUpdateAsync(silentUpdate: false), Is.EqualTo(UpdateCheckOutcome.TransientFailure));
        Assert.That(msgBoxCalls.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Updater_TrySilentRestartForPendingUpdate_ChecksEligibilityAndPassesStartHiddenAsync()
    {
        var session = new FakeUpdateSession("2.1.50");
        var events = new List<string>();
        bool? restartStartHidden = null;
        var canRestart = false;
        var api = CreateApiMock(out _, out _, out _);
        api.Setup(a => a.SaveAppAllSettings()).Callback(() => events.Add("save"));

        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            restartApp: startHidden =>
            {
                events.Add("restart");
                restartStartHidden = startHidden;
            },
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => canRestart);

        Assert.That(updater.TrySilentRestartForPendingUpdate(), Is.False);
        await updater.CheckAndApplyUpdateAsync(silentUpdate: true);

        Assert.That(updater.TrySilentRestartForPendingUpdate(), Is.False);
        Assert.That(events, Is.Empty);

        canRestart = true;
        Assert.That(updater.TrySilentRestartForPendingUpdate(), Is.True);
        Assert.That(events, Is.EqualTo(new[] { "save", "restart" }));
        Assert.That(restartStartHidden, Is.True);
    }

    [Test]
    public async Task AutoUpdateScheduler_HandlesEnableDisableRetriesAndNotAvailableAsync()
    {
        using var shutdownCts = new CancellationTokenSource();
        var timeProvider = new ManualTimeProvider();
        var outcomes = new Queue<UpdateCheckOutcome>(
        [
            UpdateCheckOutcome.TransientFailure,
            UpdateCheckOutcome.TransientFailure,
            UpdateCheckOutcome.TransientFailure,
            UpdateCheckOutcome.AlreadyLatest,
            UpdateCheckOutcome.NotAvailable
        ]);

        var calls = 0;
        var callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scheduler = new AutoUpdateScheduler(
            _ =>
            {
                calls++;
                var result = outcomes.Count > 0 ? outcomes.Dequeue() : UpdateCheckOutcome.NotAvailable;
                callReached.TrySetResult(calls);
                return Task.FromResult(result);
            },
            shutdownCts.Token,
            initialDelay: TimeSpan.FromSeconds(30),
            checkInterval: TimeSpan.FromHours(2),
            retryInterval: TimeSpan.FromMinutes(15),
            maxShortRetries: 2,
            timeProvider: timeProvider);

        scheduler.SetEnabled(true);
        Assert.That(scheduler.IsRunning, Is.True);
        Assert.That(calls, Is.EqualTo(0));

        await timeProvider.WaitForTimerCountAsync(1);
        Assert.That(timeProvider.RecordedDelays[0], Is.EqualTo(TimeSpan.FromSeconds(30)));

        callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await callReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(2);
        Assert.That(timeProvider.RecordedDelays[1], Is.EqualTo(TimeSpan.FromMinutes(15)));

        callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        timeProvider.Advance(TimeSpan.FromMinutes(15));
        await callReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(3);
        Assert.That(timeProvider.RecordedDelays[2], Is.EqualTo(TimeSpan.FromMinutes(15)));

        // Third consecutive failure exceeds maxShortRetries (2) -> falls back to checkInterval.
        callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        timeProvider.Advance(TimeSpan.FromMinutes(15));
        await callReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(4);
        Assert.That(timeProvider.RecordedDelays[3], Is.EqualTo(TimeSpan.FromHours(2)));

        // AlreadyLatest resets retry counter and schedules checkInterval.
        callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        timeProvider.Advance(TimeSpan.FromHours(2));
        await callReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(5);
        Assert.That(timeProvider.RecordedDelays[4], Is.EqualTo(TimeSpan.FromHours(2)));

        // NotAvailable stops the loop cleanly.
        callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        timeProvider.Advance(TimeSpan.FromHours(2));
        await callReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => !scheduler.IsRunning);
        Assert.That(calls, Is.EqualTo(5));

        scheduler.SetEnabled(false);
        Assert.That(scheduler.IsRunning, Is.False);
    }

    [Test]
    public async Task AutoUpdateScheduler_DisableWhileRunning_StopsChecksAndImmediateReenableWorksAsync()
    {
        using var shutdownCts = new CancellationTokenSource();
        var timeProvider = new ManualTimeProvider();
        var calls = 0;
        var callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var scheduler = new AutoUpdateScheduler(
            _ =>
            {
                calls++;
                callReached.TrySetResult(calls);
                return Task.FromResult(UpdateCheckOutcome.AlreadyLatest);
            },
            shutdownCts.Token,
            initialDelay: TimeSpan.FromSeconds(30),
            checkInterval: TimeSpan.FromHours(2),
            retryInterval: TimeSpan.FromMinutes(15),
            maxShortRetries: 2,
            timeProvider: timeProvider);

        scheduler.SetEnabled(true);
        await timeProvider.WaitForTimerCountAsync(1);
        Assert.That(scheduler.IsRunning, Is.True);

        // Disable while active and confirm advancing time does not invoke checkAsync.
        scheduler.SetEnabled(false);
        Assert.That(scheduler.IsRunning, Is.False);
        timeProvider.Advance(TimeSpan.FromHours(3));
        await Task.Delay(30);
        Assert.That(calls, Is.EqualTo(0));

        // Immediately disable/re-enable with runImmediatelyWhenEnabled=true runs without initial delay.
        scheduler.SetEnabled(true, runImmediatelyWhenEnabled: true);
        await callReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(scheduler.IsRunning, Is.True);

        scheduler.SetEnabled(false);
        scheduler.SetEnabled(true, runImmediatelyWhenEnabled: true);
        callReached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WaitUntilAsync(() => calls == 2);
        scheduler.Dispose();
        Assert.That(scheduler.IsRunning, Is.False);
    }

    [Test]
    public async Task Updater_IsUpdateInProgress_IsTrueDuringDownloadAndFalseAfterAsync()
    {
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeUpdateSession("2.1.50")
        {
            OnDownloadAsync = async () =>
            {
                downloadStarted.TrySetResult();
                await releaseDownload.Task;
            }
        };

        var api = CreateApiMock(out _, out _, out _);
        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true);

        Assert.That(updater.IsUpdateInProgress, Is.False);
        var task = updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(updater.IsUpdateInProgress, Is.True);

        releaseDownload.SetResult();
        var outcome = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(outcome, Is.EqualTo(UpdateCheckOutcome.AppliedPendingRestart));
        Assert.That(updater.IsUpdateInProgress, Is.False);
    }

    [Test]
    public async Task Updater_PortableSilentVerifyFailure_StagesOnlyAndAbortsRestartWithoutDeletingTargetAsync()
    {
        var session = new FakeUpdateSession("2.1.50");
        var api = CreateApiMock(out var msgBoxCalls, out var saveCalls, out _);
        var ops = new List<string>();
        var removedPaths = new List<string>();
        var movedPairs = new List<(string Src, string Dst)>();
        var restartCalled = false;
        const string expectedTarget = @"C:\fake\FlowLauncher\app-2.1.50\UserData";

        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            restartApp: _ => restartCalled = true,
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true,
            portableDataInUse: () => true,
            portableDataPath: () => @"C:\fake\FlowLauncher\UserData",
            copyPortableData: (_, dest, _) => ops.Add($"copy:{dest}"),
            verifyPortableData: (_, _, _) =>
            {
                ops.Add("verify:false");
                return false;
            },
            removeDirectory: (path, _) =>
            {
                ops.Add($"remove:{path}");
                removedPaths.Add(path);
            },
            directoryExists: path => string.Equals(path, expectedTarget, StringComparison.OrdinalIgnoreCase),
            moveDirectory: (src, dst) => movedPairs.Add((src, dst)));

        // Download/apply must not touch UserData prematurely before idle restart.
        var outcome = await updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(UpdateCheckOutcome.AppliedPendingRestart));
            Assert.That(updater.PendingRestartVersion, Is.EqualTo("2.1.50"));
            Assert.That(ops, Is.Empty);
            Assert.That(updater.IsPortableDataSyncedForPendingRestart, Is.False);
        });

        // Restart-time sync fails verification: only staging dir is removed; targetDestination and source are untouched.
        var restarted = updater.TrySilentRestartForPendingUpdate();
        Assert.Multiple(() =>
        {
            Assert.That(restarted, Is.False);
            Assert.That(restartCalled, Is.False);
            Assert.That(saveCalls, Has.Count.EqualTo(1));
            Assert.That(msgBoxCalls, Is.Empty);
            Assert.That(movedPairs, Is.Empty);
            Assert.That(removedPaths, Has.Count.EqualTo(1));
            Assert.That(removedPaths[0], Does.StartWith($"{expectedTarget}.staging-"));
            Assert.That(removedPaths, Does.Not.Contain(expectedTarget));
            Assert.That(updater.IsPortableDataSyncedForPendingRestart, Is.False);
        });
    }

    [Test]
    public async Task Updater_PortableAtomicSync_SwapsIdempotentlyAndRollsBackOnMoveFailureAsync()
    {
        var session = new FakeUpdateSession("2.1.50");
        var api = CreateApiMock(out _, out _, out _);
        const string expectedTarget = @"C:\fake\FlowLauncher\app-2.1.50\UserData";
        var existingDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { expectedTarget };
        var movedPairs = new List<(string Src, string Dst)>();
        var removedDirs = new List<string>();
        var copyCount = 0;
        var failStagingMove = true;
        var restartArgs = new List<bool>();

        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            restartApp: startHidden => restartArgs.Add(startHidden),
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true,
            portableDataInUse: () => true,
            portableDataPath: () => @"C:\fake\FlowLauncher\UserData",
            copyPortableData: (_, dest, _) =>
            {
                copyCount++;
                existingDirs.Add(dest);
            },
            verifyPortableData: (_, _, _) => true,
            removeDirectory: (path, _) =>
            {
                removedDirs.Add(path);
                existingDirs.Remove(path);
            },
            directoryExists: path => existingDirs.Contains(path),
            moveDirectory: (src, dst) =>
            {
                movedPairs.Add((src, dst));
                if (failStagingMove && src.Contains(".staging-", StringComparison.Ordinal))
                {
                    throw new IOException("simulated move failure");
                }

                existingDirs.Remove(src);
                existingDirs.Add(dst);
            });

        await updater.CheckAndApplyUpdateAsync(silentUpdate: true);

        // Failure moving staging -> target must roll back backup -> target and clean staging only.
        Assert.Multiple(() =>
        {
            Assert.That(updater.TrySilentRestartForPendingUpdate(), Is.False);
            Assert.That(restartArgs, Is.Empty);
            Assert.That(existingDirs.Contains(expectedTarget), Is.True);
            Assert.That(movedPairs.Exists(m => m.Dst == expectedTarget && m.Src.Contains(".backup-")), Is.True);
            Assert.That(removedDirs.Exists(p => p.StartsWith($"{expectedTarget}.staging-", StringComparison.Ordinal)), Is.True);
            Assert.That(updater.IsPortableDataSyncedForPendingRestart, Is.False);
        });

        // Now allow swap to succeed and verify idempotency via _portableDataSyncedVersion.
        failStagingMove = false;
        movedPairs.Clear();
        removedDirs.Clear();
        copyCount = 0;

        Assert.Multiple(() =>
        {
            Assert.That(updater.TrySilentRestartForPendingUpdate(), Is.True);
            Assert.That(restartArgs, Is.EqualTo(new[] { true }));
            Assert.That(copyCount, Is.EqualTo(1));
            Assert.That(updater.IsPortableDataSyncedForPendingRestart, Is.True);
            Assert.That(existingDirs.Contains(expectedTarget), Is.True);
            Assert.That(removedDirs.Exists(p => p.StartsWith($"{expectedTarget}.backup-", StringComparison.Ordinal)), Is.True);
        });

        // Second sync for the same PendingRestartVersion is a strict no-op (App.Dispose fallback during restart).
        Assert.Multiple(() =>
        {
            Assert.That(updater.SyncPortableDataForPendingRestart(silentMode: true), Is.True);
            Assert.That(copyCount, Is.EqualTo(1));
        });

        // Applying a newer version resets _portableDataSyncedVersion so the newer version syncs again.
        session.NextVersion = "2.1.51";
        await updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        Assert.That(updater.IsPortableDataSyncedForPendingRestart, Is.False);
        Assert.That(updater.SyncPortableDataForPendingRestart(silentMode: true), Is.True);
        Assert.That(copyCount, Is.EqualTo(2));
    }

    [TestCase("2.1.3.42", true, 2, 1, 3, 42)]
    [TestCase("2.1.3-ci42", true, 2, 1, 3, 0)]
    [TestCase("2.1.3", true, 2, 1, 3, 0)]
    [TestCase("not-a-version", false, 0, 0, 0, 0)]
    public void Updater_TryNormalizeVersion_HandlesFourPartDevCiAndSemVer(
        string raw,
        bool expectedOk,
        int major,
        int minor,
        int patch,
        int fourth)
    {
        var ok = Updater.TryNormalizeVersion(raw, out var semver, out var fourthPart);

        Assert.That(ok, Is.EqualTo(expectedOk));
        if (expectedOk)
        {
            Assert.Multiple(() =>
            {
                Assert.That(semver.Major, Is.EqualTo(major));
                Assert.That(semver.Minor, Is.EqualTo(minor));
                Assert.That(semver.Patch, Is.EqualTo(patch));
                Assert.That(fourthPart, Is.EqualTo(fourth));
            });
        }
    }

    [Test]
    public async Task Updater_FourPartDevCiVersions_CompareFourthNumericPartCorrectlyAsync()
    {
        var session = new FakeUpdateSession("2.1.3.41");
        var api = CreateApiMock(out _, out _, out _);
        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            currentVersionProvider: () => "2.1.3.41",
            canSquirrelRestart: () => true);

        Assert.That(await updater.CheckAndApplyUpdateAsync(silentUpdate: true), Is.EqualTo(UpdateCheckOutcome.AlreadyLatest));

        session.NextVersion = "2.1.3.42";
        Assert.That(await updater.CheckAndApplyUpdateAsync(silentUpdate: true), Is.EqualTo(UpdateCheckOutcome.AppliedPendingRestart));
        Assert.That(updater.PendingRestartVersion, Is.EqualTo("2.1.3"));

        // Re-checking same 4-part version after applying returns AlreadyAppliedPendingRestart.
        Assert.That(await updater.CheckAndApplyUpdateAsync(silentUpdate: true), Is.EqualTo(UpdateCheckOutcome.AlreadyAppliedPendingRestart));
    }

    [TestCase("2.1.3-ci42", true, 2, 1, 3, -1)]
    [TestCase("2.1.3.42", true, 2, 1, 3, 42)]
    [TestCase("2.1.3+meta", true, 2, 1, 3, -1)]
    [TestCase("", false, 0, 0, 0, 0)]
    [TestCase("invalid", false, 0, 0, 0, 0)]
    public void PluginManager_TryParseAppVersion_HandlesDevCiAndFourPartVersions(
        string raw,
        bool expectedOk,
        int major,
        int minor,
        int patch,
        int revision)
    {
        var ok = PluginManager.TryParseAppVersion(raw, out var version);
        Assert.That(ok, Is.EqualTo(expectedOk));
        if (expectedOk)
        {
            Assert.Multiple(() =>
            {
                Assert.That(version.Major, Is.EqualTo(major));
                Assert.That(version.Minor, Is.EqualTo(minor));
                Assert.That(version.Build, Is.EqualTo(patch));
                Assert.That(version.Revision, Is.EqualTo(revision));
            });
        }
    }

    [Test]
    public void PluginManager_IsMinimumAppVersionSatisfied_HandlesCiAndBounds()
    {
        Assert.Multiple(() =>
        {
            // Deterministic 3-arg overload tests (independent of local vs CI Constant.Version)
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", null, "1.8.0-ci5"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", string.Empty, "1.8.0-ci5"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "1.8.0", "1.8.0-ci5"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "1.8.0-ci3", "1.8.0-ci5"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "1.9.0-ci12", "1.8.0-ci5"), Is.False);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "2.1.3.42", "2.1.3.42"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "2.1.3.43", "2.1.3.42"), Is.False);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "2.1.3", "2.1.3-ci42"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "2.1.4-ci1", "2.1.3.42"), Is.False);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "not-a-version", "2.1.3.42"), Is.False);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "1.0.0", "invalid-current"), Is.False);

            // 2-arg Constant.Version overload: safe across both local (1.0.0) and CI (2.1.3.<run>)
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", null), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", string.Empty), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "1.0.0"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "1.0.0-ci12"), Is.True);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "99.0.0"), Is.False);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "99.0.0-ci1"), Is.False);
            Assert.That(PluginManager.IsMinimumAppVersionSatisfied("TestPlugin", "not-a-version"), Is.False);
        });
    }

    [Test]
    public async Task Updater_RestartAppGracefully_InvokesRestartAppWhenExitedOffCallerContextThenShutdownAsync()
    {
        var session = new FakeUpdateSession("2.1.50");
        var api = CreateApiMock(out _, out _, out _);
        api.Setup(a => a.ShowMsgBox(
                It.IsAny<string>(),
                It.IsAny<string>(),
                MessageBoxButton.YesNo,
                It.IsAny<MessageBoxImage>(),
                It.IsAny<MessageBoxResult>()))
            .Returns(MessageBoxResult.Yes);

        var events = new List<string>();
        var callerThreadId = Environment.CurrentManagedThreadId;
        int? restartHookThreadId = null;
        string capturedExe = null;
        string capturedArgs = null;
        var shutdownDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var updater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            restartApp: null,
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true,
            shutdownForRestartAsync: () =>
            {
                events.Add("shutdown");
                shutdownDone.TrySetResult();
                return Task.CompletedTask;
            },
            restartAppWhenExitedAsync: (exe, args) =>
            {
                restartHookThreadId = Environment.CurrentManagedThreadId;
                capturedExe = exe;
                capturedArgs = args;
                events.Add($"restartWhenExited:{args ?? "<null>"}");
                return Task.CompletedTask;
            });

        await updater.CheckAndApplyUpdateAsync(silentUpdate: true);
        Assert.That(updater.TrySilentRestartForPendingUpdate(), Is.True);
        await shutdownDone.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Multiple(() =>
        {
            Assert.That(capturedExe, Is.EqualTo(Flow.Launcher.Infrastructure.Constant.ApplicationFileName));
            Assert.That(capturedArgs, Is.EqualTo(Updater.StartHiddenArgument));
            Assert.That(restartHookThreadId, Is.Not.EqualTo(callerThreadId));
            Assert.That(events, Is.EqualTo(new[] { $"restartWhenExited:{Updater.StartHiddenArgument}", "shutdown" }));
        });

        // Manual restart passes null args (not --start-hidden) and still shuts down gracefully.
        events.Clear();
        shutdownDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await updater.CheckAndApplyUpdateAsync(silentUpdate: false);
        await shutdownDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(events, Is.EqualTo(new[] { "restartWhenExited:<null>", "shutdown" }));

        // If RestartAppWhenExited fails, shutdown callback must NOT be invoked.
        events.Clear();
        var failingUpdater = new Updater(
            api.Object,
            "https://github.com/MikeKen-Ken/Flow.Launcher",
            _ => Task.FromResult<Updater.IUpdateSession>(session),
            restartApp: null,
            currentVersionProvider: () => "2.1.49",
            canSquirrelRestart: () => true,
            shutdownForRestartAsync: () =>
            {
                events.Add("shutdown");
                return Task.CompletedTask;
            },
            restartAppWhenExitedAsync: (_, _) => Task.FromException(new InvalidOperationException("squirrel failed")));

        await failingUpdater.CheckAndApplyUpdateAsync(silentUpdate: true);
        await failingUpdater.RestartAppGracefullyAsync(startHidden: true);
        Assert.That(events, Is.Empty);
    }

    [Test]
    public void MainWindow_TryHandlePostUpdateNotification_SuppressesToastWhenStartHiddenAndUpdatesVersion()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-toast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsFile = Path.Combine(tempDir, "Settings.json");
            var settings = CreateSettingsWithTempStorage(settingsFile);
            settings.ReleaseNotesVersion = "2.1.49";
            var toastCalls = 0;

            var hiddenShown = MainWindow.TryHandlePostUpdateNotification(
                settings,
                currentVersion: "2.1.50",
                startHidden: true,
                showToast: () => toastCalls++);

            Assert.Multiple(() =>
            {
                Assert.That(hiddenShown, Is.False);
                Assert.That(toastCalls, Is.EqualTo(0));
                Assert.That(settings.ReleaseNotesVersion, Is.EqualTo("2.1.50"));
                Assert.That(File.Exists(settingsFile), Is.True);
                Assert.That(File.ReadAllText(settingsFile), Does.Contain("2.1.50"));
            });

            // Re-running with same version does not show toast either.
            Assert.That(MainWindow.TryHandlePostUpdateNotification(settings, "2.1.50", false, () => toastCalls++), Is.False);
            Assert.That(toastCalls, Is.EqualTo(0));

            // Normal launch on a new version shows toast once.
            var visibleShown = MainWindow.TryHandlePostUpdateNotification(settings, "2.1.51", false, () => toastCalls++);
            Assert.Multiple(() =>
            {
                Assert.That(visibleShown, Is.True);
                Assert.That(toastCalls, Is.EqualTo(1));
                Assert.That(settings.ReleaseNotesVersion, Is.EqualTo("2.1.51"));
            });

            // Version 1.0.0 never triggers post-update toast.
            Assert.That(MainWindow.TryHandlePostUpdateNotification(settings, "1.0.0", false, () => toastCalls++), Is.False);
            Assert.That(toastCalls, Is.EqualTo(1));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public void App_EvaluateSafeRestartState_BlocksEveryActiveOperationAndUiState()
    {
        static bool Eval(
            bool loadingOrExiting = false,
            bool hasMainWindow = true,
            bool autoUpdatesEnabled = true,
            bool isHoldingFolderSearchOpen = false,
            bool hasProgressOperations = false,
            bool hasPluginInstallerOperations = false,
            bool hasImportExportOperations = false,
            bool hasActiveTrackerOperations = false,
            bool isUpdateInProgress = false,
            bool isTrayContextMenuOpen = false,
            bool isHideOnLostFocusSuspended = false,
            bool isMainWindowEnabled = true,
            bool isMainWindowVisible = false,
            bool mainWindowVisibilityStatus = false,
            bool externalPreviewVisible = false,
            bool hasMainViewModel = true,
            bool hasOtherVisibleOrDisabledWpfWindows = false,
            bool hasOpenWinForms = false,
            bool hasVisibleThreadModalWindow = false) =>
            App.EvaluateSafeRestartState(
                loadingOrExiting,
                hasMainWindow,
                autoUpdatesEnabled,
                isHoldingFolderSearchOpen,
                hasProgressOperations,
                hasPluginInstallerOperations,
                hasImportExportOperations,
                hasActiveTrackerOperations,
                isUpdateInProgress,
                isTrayContextMenuOpen,
                isHideOnLostFocusSuspended,
                isMainWindowEnabled,
                isMainWindowVisible,
                mainWindowVisibilityStatus,
                externalPreviewVisible,
                hasMainViewModel,
                hasOtherVisibleOrDisabledWpfWindows,
                hasOpenWinForms,
                hasVisibleThreadModalWindow);

        Assert.Multiple(() =>
        {
            Assert.That(Eval(), Is.True);
            Assert.That(Eval(loadingOrExiting: true), Is.False);
            Assert.That(Eval(hasMainWindow: false), Is.False);
            Assert.That(Eval(autoUpdatesEnabled: false), Is.False);
            Assert.That(Eval(isHoldingFolderSearchOpen: true), Is.False);
            Assert.That(Eval(hasProgressOperations: true), Is.False);
            Assert.That(Eval(hasPluginInstallerOperations: true), Is.False);
            Assert.That(Eval(hasImportExportOperations: true), Is.False);
            Assert.That(Eval(hasActiveTrackerOperations: true), Is.False);
            Assert.That(Eval(isUpdateInProgress: true), Is.False);
            Assert.That(Eval(isTrayContextMenuOpen: true), Is.False);
            Assert.That(Eval(isHideOnLostFocusSuspended: true), Is.False);
            Assert.That(Eval(isMainWindowEnabled: false), Is.False);
            Assert.That(Eval(isMainWindowVisible: true), Is.False);
            Assert.That(Eval(mainWindowVisibilityStatus: true), Is.False);
            Assert.That(Eval(externalPreviewVisible: true), Is.False);
            Assert.That(Eval(hasMainViewModel: false), Is.False);
            Assert.That(Eval(hasOtherVisibleOrDisabledWpfWindows: true), Is.False);
            Assert.That(Eval(hasOpenWinForms: true), Is.False);
            Assert.That(Eval(hasVisibleThreadModalWindow: true), Is.False);
        });

        // Verify ActiveOperationTracker reference counting directly.
        var initialActive = ActiveOperationTracker.HasActiveOperations;
        using (ActiveOperationTracker.BeginOperation())
        {
            Assert.That(ActiveOperationTracker.HasActiveOperations, Is.True);
        }
        Assert.That(ActiveOperationTracker.HasActiveOperations, Is.EqualTo(initialActive));
    }

    private static Settings CreateSettingsWithTempStorage(string filePath)
    {
        var settings = new Settings();
        var storage = (FlowLauncherJsonStorage<Settings>)RuntimeHelpers.GetUninitializedObject(typeof(FlowLauncherJsonStorage<Settings>));
        typeof(JsonStorage<Settings>)
            .GetProperty("DirectoryPath", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(storage, Path.GetDirectoryName(filePath));
        typeof(JsonStorage<Settings>)
            .GetProperty("FilePath", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(storage, filePath);
        typeof(JsonStorage<Settings>)
            .GetField("Data", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(storage, settings);
        settings.SetStorage(storage);
        return settings;
    }

    [Test]
    public async Task IdleRestartCoordinator_RequiresContinuousIdleDwellRespectsDisarmAndRetriesRaceAsync()
    {
        using var shutdownCts = new CancellationTokenSource();
        var timeProvider = new ManualTimeProvider();
        var enabled = true;
        var safe = true;
        var restartCalls = new List<string>();
        var firstAttemptShouldAbortForRace = true;

        using var coordinator = new IdleRestartCoordinator(
            isAutoUpdateEnabled: () => enabled,
            isSafeToRestart: () => safe,
            performRestart: version =>
            {
                restartCalls.Add(version);
                if (firstAttemptShouldAbortForRace)
                {
                    firstAttemptShouldAbortForRace = false;
                    return false;
                }

                return true;
            },
            shutdownToken: shutdownCts.Token,
            idleDwell: TimeSpan.FromSeconds(10),
            pollInterval: TimeSpan.FromSeconds(2),
            timeProvider: timeProvider);

        coordinator.Arm("2.1.50");
        coordinator.Arm("2.1.50"); // Idempotent
        Assert.That(coordinator.IsArmed, Is.True);

        // t=0 -> safe (idleSince=0); advance to t=6 (6s elapsed < 10s).
        await timeProvider.WaitForTimerCountAsync(1);
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(2);
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(3);
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(4);
        Assert.That(restartCalls, Is.Empty);

        // User opens search window -> idle dwell resets.
        safe = false;
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await timeProvider.WaitForTimerCountAsync(5);
        safe = true;

        // First 10s dwell triggers restart attempt #1 which returns false (race) and resets dwell.
        var expectedTimers = 5;
        for (var i = 0; i < 6; i++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(2));
            expectedTimers++;
            await timeProvider.WaitForTimerCountAsync(expectedTimers);
        }

        Assert.That(restartCalls, Is.EqualTo(new[] { "2.1.50" }));
        Assert.That(coordinator.IsArmed, Is.True);

        // Second continuous 10s dwell succeeds and disarms after single handled restart.
        for (var i = 0; i < 6; i++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(2));
            if (i < 5)
            {
                expectedTimers++;
                await timeProvider.WaitForTimerCountAsync(expectedTimers);
            }
        }

        await WaitUntilAsync(() => restartCalls.Count == 2 && !coordinator.IsArmed);
        Assert.That(restartCalls, Is.EqualTo(new[] { "2.1.50", "2.1.50" }));

        // Disarm test on separate coordinator while enabled remains true.
        var disarmedCalls = 0;
        using var disarmedCoordinator = new IdleRestartCoordinator(
            () => true,
            () => true,
            _ =>
            {
                disarmedCalls++;
                return true;
            },
            shutdownCts.Token,
            TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(2),
            timeProvider);
        disarmedCoordinator.Arm("2.1.51");
        Assert.That(disarmedCoordinator.IsArmed, Is.True);
        disarmedCoordinator.Disarm();
        Assert.That(disarmedCoordinator.IsArmed, Is.False);
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(30);
        Assert.That(disarmedCalls, Is.EqualTo(0));
    }

    [Test]
    public async Task IdleRestartCoordinator_ArmDuringInFlightRestart_PreservesNewerVersionAsync()
    {
        using var shutdownCts = new CancellationTokenSource();
        var timeProvider = new ManualTimeProvider();
        var restartCalls = new List<string>();
        IdleRestartCoordinator coordinator = null;

        coordinator = new IdleRestartCoordinator(
            isAutoUpdateEnabled: () => true,
            isSafeToRestart: () => true,
            performRestart: version =>
            {
                restartCalls.Add(version);
                if (restartCalls.Count == 1)
                {
                    // Simulate a newer version finishing while the old restart is in flight.
                    coordinator.Arm("2.1.51");
                    throw new InvalidOperationException("transient restart failure");
                }

                return true;
            },
            shutdownToken: shutdownCts.Token,
            idleDwell: TimeSpan.FromSeconds(4),
            pollInterval: TimeSpan.FromSeconds(2),
            timeProvider: timeProvider);

        using (coordinator)
        {
            coordinator.Arm("2.1.50");
            await timeProvider.WaitForTimerCountAsync(1);
            timeProvider.Advance(TimeSpan.FromSeconds(2));
            await timeProvider.WaitForTimerCountAsync(2);
            timeProvider.Advance(TimeSpan.FromSeconds(2));

            await WaitUntilAsync(() => restartCalls.Count == 1);

            // Second idle dwell must pick up 2.1.51 instead of discarding it.
            await timeProvider.WaitForTimerCountAsync(3);
            timeProvider.Advance(TimeSpan.FromSeconds(2));
            await timeProvider.WaitForTimerCountAsync(4);
            timeProvider.Advance(TimeSpan.FromSeconds(2));

            await WaitUntilAsync(() => restartCalls.Count == 2 && !coordinator.IsArmed);
            Assert.That(restartCalls, Is.EqualTo(new[] { "2.1.50", "2.1.51" }));
        }
    }

    private static Mock<IPublicAPI> CreateApiMock(
        out List<(string Message, string Caption)> msgBoxCalls,
        out List<int> saveCalls,
        out List<string> logs)
    {
        var messages = new List<(string, string)>();
        var saves = new List<int>();
        var logEntries = new List<string>();
        msgBoxCalls = messages;
        saveCalls = saves;
        logs = logEntries;

        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.LogInfo(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((_, msg, _) => logEntries.Add(msg));
        api.Setup(a => a.LogError(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((_, msg, _) => logEntries.Add(msg));
        api.Setup(a => a.LogException(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception>(), It.IsAny<string>()))
            .Callback<string, string, Exception, string>((_, msg, _, _) => logEntries.Add(msg));
        api.Setup(a => a.SaveAppAllSettings()).Callback(() => saves.Add(1));
        api.Setup(a => a.ShowMsgBox(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<MessageBoxButton>(),
                It.IsAny<MessageBoxImage>(),
                It.IsAny<MessageBoxResult>()))
            .Callback<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((msg, caption, _, _, _) => messages.Add((msg, caption)))
            .Returns(MessageBoxResult.No);
        api.Setup(a => a.ShowProgressBoxAsync(
                It.IsAny<string>(),
                It.IsAny<Func<Action<double>, Task>>(),
                It.IsAny<Action>()))
            .Returns<string, Func<Action<double>, Task>, Action>((_, report, _) => report(_ => { }));
        return api;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                Assert.Fail($"Condition was not met within {timeoutMs}ms.");
            await Task.Delay(10);
        }
    }

    private sealed class FakeUpdateSession : Updater.IUpdateSession
    {
        public FakeUpdateSession(string nextVersion) => NextVersion = nextVersion;

        public string NextVersion { get; set; }
        public Func<Task> OnDownloadAsync { get; set; }
        public int DownloadCalls { get; private set; }
        public int ApplyCalls { get; private set; }
        public string RootAppDirectory => "C:\\fake\\FlowLauncher";

        public Task<Updater.UpdateCandidate> CheckForUpdateAsync(Action<int> progress)
        {
            progress?.Invoke(100);
            if (NextVersion == null)
                return Task.FromResult<Updater.UpdateCandidate>(null);

            return Task.FromResult(new Updater.UpdateCandidate(NextVersion, NextVersion));
        }

        public async Task DownloadReleasesAsync(Updater.UpdateCandidate candidate, Action<int> progress)
        {
            DownloadCalls++;
            if (OnDownloadAsync != null)
                await OnDownloadAsync();
            progress?.Invoke(100);
        }

        public Task ApplyReleasesAsync(Updater.UpdateCandidate candidate)
        {
            ApplyCalls++;
            return Task.CompletedTask;
        }

        public Task CreateUninstallerRegistryEntryAsync() => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        private TaskCompletionSource _timerWaiter;
        private int _targetTimerCount;

        public List<TimeSpan> RecordedDelays { get; } = [];

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock) return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            TaskCompletionSource waiterToSignal = null;
            ManualTimer timer;
            lock (_lock)
            {
                timer = new ManualTimer(
                    this,
                    callback,
                    state,
                    dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _now + dueTime,
                    period);
                _timers.Add(timer);
                if (dueTime != Timeout.InfiniteTimeSpan && dueTime > TimeSpan.Zero)
                {
                    RecordedDelays.Add(dueTime);
                    if (_timerWaiter != null && RecordedDelays.Count >= _targetTimerCount)
                    {
                        waiterToSignal = _timerWaiter;
                        _timerWaiter = null;
                    }
                }
            }

            waiterToSignal?.TrySetResult();
            return timer;
        }

        public Task WaitForTimerCountAsync(int expectedCount, int timeoutMs = 2000)
        {
            Task task;
            lock (_lock)
            {
                if (RecordedDelays.Count >= expectedCount)
                    return Task.CompletedTask;

                _targetTimerCount = expectedCount;
                _timerWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                task = _timerWaiter.Task;
            }

            return task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object State)> due = [];
            lock (_lock)
            {
                _now += delta;
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    var timer = _timers[i];
                    if (timer.Disposed)
                    {
                        _timers.RemoveAt(i);
                        continue;
                    }

                    if (timer.DueAt <= _now)
                    {
                        due.Add((timer.Callback, timer.State));
                        if (timer.Period == Timeout.InfiniteTimeSpan || timer.Period == TimeSpan.Zero)
                        {
                            timer.DueAt = DateTimeOffset.MaxValue;
                        }
                        else
                        {
                            timer.DueAt = _now + timer.Period;
                        }
                    }
                }
            }

            foreach (var item in due)
            {
                item.Callback(item.State);
            }
        }

        private void RecordDelay(TimeSpan dueTime)
        {
            TaskCompletionSource waiterToSignal = null;
            lock (_lock)
            {
                if (dueTime != Timeout.InfiniteTimeSpan && dueTime > TimeSpan.Zero)
                {
                    RecordedDelays.Add(dueTime);
                    if (_timerWaiter != null && RecordedDelays.Count >= _targetTimerCount)
                    {
                        waiterToSignal = _timerWaiter;
                        _timerWaiter = null;
                    }
                }
            }

            waiterToSignal?.TrySetResult();
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            public TimerCallback Callback { get; }
            public object State { get; }
            public DateTimeOffset DueAt { get; set; }
            public TimeSpan Period { get; private set; }
            public bool Disposed { get; private set; }

            public ManualTimer(
                ManualTimeProvider owner,
                TimerCallback callback,
                object state,
                DateTimeOffset dueAt,
                TimeSpan period)
            {
                _owner = owner;
                Callback = callback;
                State = state;
                DueAt = dueAt;
                Period = period;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (Disposed) return false;
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _owner._now + dueTime;
                    Period = period;
                }

                _owner.RecordDelay(dueTime);
                return true;
            }

            public void Dispose()
            {
                lock (_owner._lock) Disposed = true;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
