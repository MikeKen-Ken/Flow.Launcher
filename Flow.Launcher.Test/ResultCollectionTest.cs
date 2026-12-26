using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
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

    [Test]
    public void AddResults_PreservesRelativeOrderForMoreThan16EqualScoreItems()
    {
        var settings = new Settings();
        using var vm = new ResultsViewModel(settings, null);
        var raw = new List<Result>();
        for (var i = 0; i < 30; i++)
        {
            raw.Add(new Result { Title = $"item-{i:D2}", PluginID = "ctx", Score = 0 });
        }
        raw.Add(new Result { Title = "top-most-action", PluginID = "ctx", Score = 0 });
        raw.Add(new Result { Title = "plugin-settings", PluginID = "ctx", Score = 0 });
        raw.Add(new Result { Title = "plugin-info", PluginID = "ctx", Score = 0 });
        // Force IntroSort branch by injecting extreme high/low scores at the tail.
        raw.Add(new Result { Title = "min-score", PluginID = "ctx", Score = int.MinValue });
        raw.Add(new Result { Title = "max-score", PluginID = "ctx", Score = int.MaxValue });

        vm.AddResults(raw, "ctx");

        var zeroScoreTitles = vm.Results.Where(r => r.Result.Score == 0).Select(r => r.Result.Title).ToList();
        var expectedZeroTitles = Enumerable.Range(0, 30).Select(i => $"item-{i:D2}")
            .Concat(["top-most-action", "plugin-settings", "plugin-info"])
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(vm.Results[0].Result.Title, Is.EqualTo("max-score"));
            Assert.That(vm.Results[^1].Result.Title, Is.EqualTo("min-score"));
            Assert.That(zeroScoreTitles, Is.EqualTo(expectedZeroTitles));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AddResults_BatchUpdate_PreservesStableOrderAcross100InterleavedItems(bool shouldClear)
    {
        var apiProp = typeof(App).GetProperty(nameof(App.API), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!;
        var previousApi = App.API;
        apiProp.SetValue(null, Moq.Mock.Of<IPublicAPI>());
        try
        {
            var settings = new Settings();
            using var vm = new ResultsViewModel(settings, null);
            if (!shouldClear)
            {
                var existing = Enumerable.Range(0, 20)
                    .Select(i => new Result { Title = $"keep-{i:D2}", PluginID = "other", Score = 10 })
                    .ToList();
                vm.AddResults(existing, "other");
            }

            var incoming = Enumerable.Range(0, 80)
                .Select(i => new Result
                {
                    Title = $"new-{i:D2}",
                    PluginID = "batch",
                    Score = i % 3 == 0 ? 10 : i % 3 == 1 ? 50 : 0
                })
                .ToList();

            var update = new ResultsForUpdate(
                incoming,
                new PluginMetadata { ID = "batch" },
                new Query { OriginalQuery = "q", TrimmedQuery = "q" },
                CancellationToken.None)
            {
                ShouldClearExistingResults = shouldClear
            };

            vm.AddResults([update], CancellationToken.None, reselect: false);

            var expected = new List<Result>();
            if (!shouldClear)
            {
                expected.AddRange(Enumerable.Range(0, 20).Select(i => new Result { Title = $"keep-{i:D2}", Score = 10 }));
            }
            expected.AddRange(incoming);
            var expectedTitles = expected.OrderByDescending(r => r.Score).Select(r => r.Title).ToList();

            Assert.That(vm.Results.Select(r => r.Result.Title).ToList(), Is.EqualTo(expectedTitles));
        }
        finally
        {
            apiProp.SetValue(null, previousApi);
        }
    }
}
