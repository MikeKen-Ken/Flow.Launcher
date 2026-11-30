using System;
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
}
