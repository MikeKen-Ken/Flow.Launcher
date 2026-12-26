using System;
using System.Threading;
using Flow.Launcher.Plugin;
using Flow.Launcher.ViewModel;
using NUnit.Framework;

namespace Flow.Launcher.Test;

public class ResultUpdatePolicyTest
{
    [Test]
    public void RouteChange_ClearsResultsFromPluginsThatAreNoLongerQueried()
    {
        var clear = ResultClearPolicy.ShouldClear(
            previousIsHome: false, currentIsHome: false,
            previousActionKeyword: "", currentActionKeyword: "",
            previousRoute: "explorer,program,websearch", currentRoute: "explorer");

        Assert.That(clear, Is.True);
    }

    [Test]
    public void SameRoute_KeepsResultsFromOtherPluginsInTheRoute()
    {
        var clear = ResultClearPolicy.ShouldClear(false, false, "", "", "explorer+program", "explorer+program");

        Assert.That(clear, Is.False);
    }

    [Test]
    public void UpdateWithoutRoute_DoesNotClear()
    {
        // Results pushed by a plugin outside a query (ResultsUpdated) carry no route.
        var clear = ResultClearPolicy.ShouldClear(false, false, "", "", "explorer", null);

        Assert.That(clear, Is.False);
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public void HomeQuery_AlwaysClears(bool previousIsHome, bool currentIsHome)
    {
        Assert.That(ResultClearPolicy.ShouldClear(previousIsHome, currentIsHome, "", "", "all", "all"), Is.True);
    }

    [Test]
    public void ActionKeywordChange_Clears()
    {
        Assert.That(ResultClearPolicy.ShouldClear(false, false, "", "doc", "all", "all"), Is.True);
    }

    [Test]
    public void FirstBatchAfterIdle_IsFlushedQuickly()
    {
        Assert.That(ResultBatchWindow.DelayAfter(TimeSpan.FromSeconds(2)), Is.EqualTo(ResultBatchWindow.FirstBatchDelay));
    }

    [Test]
    public void BatchesDuringABurst_AreCoalesced()
    {
        Assert.That(ResultBatchWindow.DelayAfter(TimeSpan.FromMilliseconds(10)), Is.EqualTo(ResultBatchWindow.BurstDelay));
        Assert.That(ResultBatchWindow.BurstDelay, Is.GreaterThan(ResultBatchWindow.FirstBatchDelay));
    }

    [Test]
    public void PrepareResultBatch_HandlesMixedAndCancelledTokensSafely()
    {
        using var activeCts = new CancellationTokenSource();
        using var activeCts2 = new CancellationTokenSource();
        using var canceledCts1 = new CancellationTokenSource();
        using var canceledCts2 = new CancellationTokenSource();
        canceledCts1.Cancel();
        canceledCts2.Cancel();

        var meta = new PluginMetadata { ID = "p" };
        var query = new Query { OriginalQuery = "q", TrimmedQuery = "q" };
        var noneUpdate = new ResultsForUpdate([], meta, query, CancellationToken.None);
        var activeUpdate = new ResultsForUpdate([], meta, query, activeCts.Token);
        var activeUpdate2 = new ResultsForUpdate([], meta, query, activeCts2.Token);
        var canceledUpdate1 = new ResultsForUpdate([], meta, query, canceledCts1.Token);
        var canceledUpdate2 = new ResultsForUpdate([], meta, query, canceledCts2.Token);

        var mixedNoneAndActive = MainViewModel.PrepareResultBatch([noneUpdate, activeUpdate]);
        var mixedCanceledAndActive = MainViewModel.PrepareResultBatch([canceledUpdate1, activeUpdate]);
        var twoDistinctActive = MainViewModel.PrepareResultBatch([activeUpdate, activeUpdate2]);
        var allCanceled = MainViewModel.PrepareResultBatch([canceledUpdate1, canceledUpdate2]);

        Assert.Multiple(() =>
        {
            Assert.That(mixedNoneAndActive.ActiveUpdates, Has.Count.EqualTo(2));
            Assert.That(mixedNoneAndActive.Token, Is.EqualTo(activeCts.Token));
            Assert.That(mixedCanceledAndActive.ActiveUpdates, Is.EqualTo(new[] { activeUpdate }));
            Assert.That(mixedCanceledAndActive.Token, Is.EqualTo(activeCts.Token));
            Assert.That(twoDistinctActive.ActiveUpdates, Has.Count.EqualTo(2));
            Assert.That(twoDistinctActive.Token, Is.EqualTo(CancellationToken.None));
            Assert.That(allCanceled.ActiveUpdates, Is.Empty);
            Assert.That(allCanceled.Token.IsCancellationRequested, Is.True);
        });
    }
}
