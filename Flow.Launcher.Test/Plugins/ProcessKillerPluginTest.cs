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
}
