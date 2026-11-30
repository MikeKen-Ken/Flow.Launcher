using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.ViewModel;
using NUnit.Framework;

namespace Flow.Launcher.Test;

public class ResultCollectionTest
{
    private static ResultViewModel Item(string title) => new(new Result { Title = title }, new Settings());

    [Test]
    public void Update_WithCancelledToken_ClearsAndStillNotifiesTheView()
    {
        var collection = new ResultsViewModel.ResultCollection { Item("old") };
        var resets = 0;
        collection.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };

        collection.Update(new List<ResultViewModel> { Item("new") }, new CancellationToken(canceled: true));

        Assert.That(collection, Is.Empty);
        Assert.That(resets, Is.EqualTo(1), "the view must be told the old row is gone");
    }

    [Test]
    public void Update_ReplacesItemsWithASingleReset()
    {
        var collection = new ResultsViewModel.ResultCollection { Item("old") };
        var resets = 0;
        collection.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };

        collection.Update(new List<ResultViewModel> { Item("a"), Item("b") });

        Assert.That(collection.Count, Is.EqualTo(2));
        Assert.That(resets, Is.EqualTo(1));
    }
}
