#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Core.ImportExport;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.History;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Storage;
using Flow.Launcher.ViewModel;
using Moq;
using NUnit.Framework;
using InfraJsonStorage = Flow.Launcher.Infrastructure.Storage.JsonStorage<System.Collections.Generic.Dictionary<string, int>>;

namespace Flow.Launcher.Test;

[TestFixture]
public class AuditRegressionTests
{
    private IPublicAPI? _previousApi;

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
        SetApi(api.Object);
    }

    [TearDown]
    public void TearDown()
    {
        SetApi(_previousApi);
    }
    [Test]
    public void StringMatcher_WhitespaceOnlyQuery_ReturnsUnmatchedWithoutThrowing()
    {
        var matcher = new StringMatcher(null!, new Settings());

        var result = matcher.FuzzyMatch("   ", "notepad");

        Assert.That(result.Success, Is.False);
    }

    [Test]
    public void QueryBuilder_DisabledExactCaseKeyword_FallsBackToCaseInsensitiveEnabledPlugin()
    {
        var nonGlobalPlugins = new Dictionary<string, List<PluginPair>>
        {
            ["foo"] = [new PluginPair { Metadata = new PluginMetadata { ActionKeywords = ["foo"], Disabled = true } }],
            ["FOO"] = [new PluginPair { Metadata = new PluginMetadata { ActionKeywords = ["FOO"], Disabled = false } }]
        };

        var query = QueryBuilder.Build("foo test", "foo test", nonGlobalPlugins);

        Assert.Multiple(() =>
        {
            Assert.That(query.ActionKeyword, Is.EqualTo("FOO"));
            Assert.That(query.Search, Is.EqualTo("test"));
        });
    }

    [Test]
    public void QueryHistory_RemoveMatchingResults_PreservesContextMenuEntriesAndCapsHistoryAt300()
    {
        var history = new Storage.History();
        var plain = new Result
        {
            Title = "notes.exe",
            SubTitle = @"C:\apps",
            PluginID = "program",
            RecordKey = @"C:\apps\notes.exe",
            OriginQuery = new Query { TrimmedQuery = "notes", Search = "notes" }
        };
        var menu = new Result
        {
            Title = "Run as administrator",
            PluginID = "program",
            OriginQuery = plain.OriginQuery,
            HistoryAction = new HistoryActionDescriptor
            {
                Id = "program.run-as-administrator",
                Label = "Run as administrator"
            }
        };
        var recordedMenu = ContextMenuHistory.TryCreate(plain, menu)!;

        history.Add(plain);
        history.Add(recordedMenu, fromContextMenu: true);

        var plainHistoryEntry = history.LastOpenedHistoryItems[0];
        var removedCount = history.Remove(plainHistoryEntry, removeAllMatchingResults: true);

        Assert.Multiple(() =>
        {
            Assert.That(removedCount, Is.EqualTo(1));
            Assert.That(history.LastOpenedHistoryItems, Has.Count.EqualTo(1));
            Assert.That(history.LastOpenedHistoryItems[0].Provenance?.FromContextMenu, Is.True);
        });

        for (var i = 0; i < 310; i++)
        {
            history.Add(new Result
            {
                Title = $"item-{i}",
                SubTitle = "sub",
                PluginID = "program",
                OriginQuery = new Query { TrimmedQuery = $"q-{i}", Search = $"q-{i}" }
            });
        }

        Assert.That(history.LastOpenedHistoryItems, Has.Count.LessThanOrEqualTo(300));
    }

    [Test]
    public void ImportExportFileCopy_ReplaceDirectory_RestoresOriginalDestinationWhenCopyFails()
    {
        var root = Path.Combine(Path.GetTempPath(), $"FlowAuditTest_{Guid.NewGuid():N}");
        var source = Path.Combine(root, "src");
        var dest = Path.Combine(root, "dest");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(dest);

        var srcFile = Path.Combine(source, "plugin.dll");
        var dstExisting = Path.Combine(dest, "existing.txt");
        File.WriteAllText(srcFile, "new");
        File.WriteAllText(dstExisting, "keep-me");

        try
        {
            // Hold exclusive lock on source file so CopyFile throws IOException mid-replacement.
            using var exclusiveLock = new FileStream(srcFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Throws<IOException>(() => ImportExportFileCopy.ReplaceDirectory(source, dest));
            Assert.That(File.Exists(dstExisting), Is.True);
            Assert.That(File.ReadAllText(dstExisting), Is.EqualTo("keep-me"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public void ResultsViewModel_EmptyBatchUpdate_PreservesExistingResults()
    {
        using var vm = new ResultsViewModel(new Settings(), null);
        var existing = new Result
        {
            Title = "existing",
            PluginID = "plugin-a"
        };
        vm.AddResults([existing], "plugin-a");

        vm.AddResults(Array.Empty<ResultsForUpdate>(), CancellationToken.None, reselect: false);
        vm.AddResults([], "plugin-b");

        Assert.Multiple(() =>
        {
            Assert.That(vm.Results, Has.Count.EqualTo(1));
            Assert.That(vm.Results[0].Result.Title, Is.EqualTo("existing"));
        });
    }

    [Test]
    public async Task JsonStorage_ConcurrentSaveAsync_CompletesWithoutTempCollisionAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"FlowJsonStorageTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "settings.json");

        try
        {
            var storage = new InfraJsonStorage(path);
            await storage.LoadAsync();
            var tasks = Enumerable.Range(0, 12).Select(_ => storage.SaveAsync());
            await Task.WhenAll(tasks);

            Assert.That(File.Exists(path), Is.True);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void SetApi(IPublicAPI? api)
    {
        typeof(App)
            .GetProperty(nameof(App.API), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!
            .SetValue(null, api);
    }
}
