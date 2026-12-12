#nullable enable

using System.Collections.Generic;
using System.Linq;
using Flow.Launcher.Plugin;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test.Plugins;

[TestFixture]
public class SysPluginTest
{
    private static readonly string[] DestructiveIds =
    [
        "sys.shutdown",
        "sys.restart",
        "sys.restart-advanced",
        "sys.logoff",
        "sys.lock",
        "sys.sleep",
        "sys.hibernate",
        "sys.empty-recycle-bin",
        "sys.exit",
        "sys.restart-flow"
    ];

    [Test]
    public void Query_AssignsHistoryActionToAllCommandsAndGuardsDestructiveReplay()
    {
        var plugin = CreatePlugin(new Flow.Launcher.Plugin.Sys.Settings());

        var results = plugin.Query(new Query { Search = string.Empty, SearchTerms = [] });

        Assert.That(results, Has.Count.EqualTo(21));
        Assert.That(results.All(r => !string.IsNullOrEmpty(r.HistoryAction?.Id)), Is.True);

        var byId = results.ToDictionary(r => r.HistoryAction!.Id);
        foreach (var id in DestructiveIds)
        {
            Assert.Multiple(() =>
            {
                Assert.That(byId.ContainsKey(id), Is.True, $"Missing command {id}");
                Assert.That(byId[id].HistoryAction!.Kind, Is.EqualTo(HistoryActionKind.Destructive), id);
                Assert.That(byId[id].HistoryAction!.ReplayMode, Is.EqualTo(HistoryReplayMode.ShowQuery), id);
            });
        }
    }

    [Test]
    public void Query_WithMissingCommandKeysInUpgradedSettings_DoesNotThrow()
    {
        var settings = new Flow.Launcher.Plugin.Sys.Settings
        {
            Commands = []
        };
        var plugin = CreatePlugin(settings);

        var results = plugin.Query(new Query { Search = string.Empty, SearchTerms = [] });

        Assert.Multiple(() =>
        {
            Assert.That(results, Has.Count.EqualTo(21));
            Assert.That(settings.Commands, Has.Count.EqualTo(21));
        });
    }

    private static Flow.Launcher.Plugin.Sys.Main CreatePlugin(Flow.Launcher.Plugin.Sys.Settings settings)
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.LoadSettingJsonStorage<Flow.Launcher.Plugin.Sys.Settings>()).Returns(settings);
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);

        var plugin = new Flow.Launcher.Plugin.Sys.Main();
        plugin.Init(new PluginInitContext(new PluginMetadata { ID = "sys" }, api.Object));
        return plugin;
    }
}
