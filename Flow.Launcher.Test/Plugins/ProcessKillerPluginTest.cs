#nullable enable

using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.ProcessKiller;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test.Plugins;

[TestFixture]
public class ProcessKillerPluginTest
{
    [TestCase("")]
    [TestCase("   ")]
    public void LoadContextMenus_WithEmptyProcessPath_ReturnsEmptyAndNeverMatchesProtectedProcesses(string subTitle)
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.LoadSettingJsonStorage<Flow.Launcher.Plugin.ProcessKiller.Settings>())
            .Returns(new Flow.Launcher.Plugin.ProcessKiller.Settings());

        var plugin = new Flow.Launcher.Plugin.ProcessKiller.Main();
        plugin.Init(new PluginInitContext(new PluginMetadata { ID = "process-killer" }, api.Object));

        var menus = plugin.LoadContextMenus(new Result
        {
            Title = "Protected",
            SubTitle = subTitle
        });

        Assert.Multiple(() =>
        {
            Assert.That(menus, Is.Empty);
            Assert.That(new ProcessHelper().GetSimilarProcesses(subTitle), Is.Empty);
        });
    }

    [Test]
    public void MatchesExpectedProcess_RejectsReusedPidByNameOrStartTime()
    {
        var baseTicks = System.DateTime.UtcNow.Ticks;

        Assert.Multiple(() =>
        {
            Assert.That(ProcessHelper.MatchesExpectedProcess("notepad", baseTicks, "notepad", baseTicks), Is.True);
            Assert.That(ProcessHelper.MatchesExpectedProcess("NOTEPAD", baseTicks + System.TimeSpan.TicksPerMillisecond * 200, "notepad", baseTicks), Is.True);
            Assert.That(ProcessHelper.MatchesExpectedProcess("cmd", baseTicks, "notepad", baseTicks), Is.False);
            Assert.That(ProcessHelper.MatchesExpectedProcess("notepad", baseTicks + System.TimeSpan.TicksPerSecond * 5, "notepad", baseTicks), Is.False);
            Assert.That(ProcessHelper.MatchesExpectedProcess("notepad", null, "notepad", baseTicks), Is.True);
        });
    }

    [Test]
    public void ProcessHelper_ShortTtlCache_ReusesSnapshotsAndInvalidatesOnDemand()
    {
        var calls = 0;
        var helper = new ProcessHelper(
            System.TimeSpan.FromSeconds(5),
            processCollector: () =>
            {
                calls++;
                return [new ProcessSnapshot(1234, $"app-{calls}", @"C:\app.exe", 100L)];
            },
            windowTitleCollector: () => new System.Collections.Generic.Dictionary<int, string> { [1234] = $"Title-{calls}" });

        var first = helper.GetMatchingProcesses();
        var second = helper.GetMatchingProcesses();
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(second[0].Name, Is.EqualTo(first[0].Name));

        // Mutating the returned list must not corrupt the cached snapshot.
        second.Clear();
        Assert.That(helper.GetMatchingProcesses(), Has.Count.EqualTo(1));

        helper.InvalidateCache();
        var third = helper.GetMatchingProcesses();
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(third[0].Name, Is.EqualTo("app-2"));

        // GetSimilarProcesses must reuse the cached snapshot without re-collecting.
        var similar = helper.GetSimilarProcesses(@"C:\app.exe");
        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(similar, Has.Count.EqualTo(1));
            Assert.That(similar[0].Id, Is.EqualTo(1234));
        });
    }

    [Test]
    public void TryGetProcessStartTimeUtcTicks_ReturnsCurrentProcessCreationTime()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var expected = current.StartTime.ToUniversalTime().Ticks;
        var actual = ProcessHelper.TryGetProcessStartTimeUtcTicks(current.Id);

        Assert.That(actual, Is.Not.Null);
        Assert.That(System.Math.Abs(actual!.Value - expected), Is.LessThanOrEqualTo(System.TimeSpan.TicksPerMillisecond * 250));
    }

    [Test]
    public async System.Threading.Tasks.Task QueryAsync_HonorsCancellationTokenAsync()
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.LoadSettingJsonStorage<Flow.Launcher.Plugin.ProcessKiller.Settings>())
            .Returns(new Flow.Launcher.Plugin.ProcessKiller.Settings());

        var plugin = new Flow.Launcher.Plugin.ProcessKiller.Main();
        await plugin.InitAsync(new PluginInitContext(new PluginMetadata { ID = "process-killer" }, api.Object));

        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAsync<System.Threading.Tasks.TaskCanceledException>(() =>
            plugin.QueryAsync(new Query { Search = "note" }, cts.Token));
    }
}
