using System.Linq;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.SearchFilters;
using NUnit.Framework;

namespace Flow.Launcher.Test.SearchFilters;

public class QueryFilterBarViewModelTest
{
    [Test]
    [CancelAfter(2000)]
    public void Constructor_DoesNotRequireLocalizationOrPublicApi()
    {
        var settings = new Settings();

        var vm = new QueryFilterBarViewModel(settings, () => string.Empty, _ => { });

        Assert.That(vm.Filters.Count, Is.EqualTo(12));
        Assert.That(vm.BarItems.Select(Describe), Is.EqualTo(new[]
        {
            "History", "Path", "File", "Folder", "exe", "lnk", "Extension", "NameMatch", "CaseSensitive", "Menu"
        }));
        Assert.That(vm.PanelFilters.Select(filter => filter.Id), Is.EqualTo(new[]
        {
            QueryFilterId.Size,
            QueryFilterId.DateModified,
            QueryFilterId.DateCreated,
            QueryFilterId.DateAccessed,
            QueryFilterId.Hidden,
            QueryFilterId.Content
        }));
        Assert.That(vm.QuickExtensions.Select(item => item.Label), Is.EqualTo(new[] { ".exe", ".lnk" }));
        Assert.That(vm.Menu.IsSelected, Is.False);
        Assert.That(vm.IsVisible, Is.True);
        foreach (var filter in vm.Filters)
        {
            Assert.That(filter.DisplayText, Is.Empty);
        }
    }

    [Test]
    public void PinnedExtensions_ToggleTogetherAndLeaveThePanelIdle()
    {
        var query = string.Empty;
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);

        vm.ToggleQuickExtension("exe");
        vm.ToggleQuickExtension("lnk");
        vm.SyncQuickSelection(query);

        Assert.That(query, Is.EqualTo("ext:exe;lnk"));
        Assert.That(vm.QuickExtensions.Select(item => item.IsSelected), Is.EqualTo(new[] { true, true }));
        Assert.That(vm.Menu.IsSelected, Is.True);

        vm.ToggleQuickExtension("exe");
        vm.SyncQuickSelection(query);

        Assert.That(query, Is.EqualTo("ext:lnk"));
        Assert.That(vm.QuickExtensions.Single(item => item.Extension == "exe").IsSelected, Is.False);
        Assert.That(vm.QuickExtensions.Single(item => item.Extension == "lnk").IsSelected, Is.True);
    }

    [Test]
    public void OtherFilters_DoNotSelectTheExtensionPanel()
    {
        var query = "notes file:";
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);

        vm.SyncQuickSelection(query);

        Assert.That(vm.QuickExtensions.All(item => item.IsSelected), Is.False);
        Assert.That(vm.Menu.IsSelected, Is.False);

        vm.SyncQuickSelection("photos size:large dm:today");

        Assert.That(vm.Menu.IsSelected, Is.True);
        Assert.That(vm.QuickExtensions.All(item => item.IsSelected), Is.False);
    }

    [Test]
    public void HistorySearch_DisablesFileFiltersWhileActive()
    {
        var query = "chrome";
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);

        Assert.That(vm.AreFileFiltersEnabled, Is.True);

        vm.SyncHistorySearch(true);
        Assert.That(vm.AreFileFiltersEnabled, Is.False);

        vm.ToggleQuickExtension("exe");
        Assert.That(query, Is.EqualTo("chrome"));

        vm.SyncHistorySearch(false);
        Assert.That(vm.AreFileFiltersEnabled, Is.True);

        vm.ToggleQuickExtension("exe");
        Assert.That(query, Is.EqualTo("chrome ext:exe"));
    }

    [Test]
    public void ContentFilter_IsOfferedOnlyWhenPathOrExtensionScopesTheSearch()
    {
        var vm = new QueryFilterBarViewModel(new Settings(), () => string.Empty, _ => { });
        var content = vm.PanelFilters.Single(filter => filter.Id == QueryFilterId.Content);

        vm.SyncQuickSelection("report file:");
        Assert.That(content.IsAvailable, Is.False);

        vm.SyncQuickSelection("report ext:pdf");
        Assert.That(content.IsAvailable, Is.True);

        vm.SyncQuickSelection(@"C:\Docs\>report");
        Assert.That(content.IsAvailable, Is.True);
    }

    [Test]
    public void ContentFilter_WritesTokenAndMarksTheOtherPanel()
    {
        var query = "report ext:pdf";
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);
        var content = vm.PanelFilters.Single(filter => filter.Id == QueryFilterId.Content);

        vm.SyncQuickSelection(query);
        Assert.That(vm.Menu.IsSelected, Is.False);

        content.SetContentCommand.Execute("报价");
        vm.SyncQuickSelection(query);

        Assert.That(query, Is.EqualTo("report ext:pdf content:报价"));
        Assert.That(vm.Menu.IsSelected, Is.True);

        content.SetContentCommand.Execute(string.Empty);
        Assert.That(query, Is.EqualTo("report ext:pdf"));
    }

    [Test]
    public void MenuActiveCount_AndClearAllFilters_TrackAndResetAllActiveTokens()
    {
        var query = @"C:\Docs\>report size:large dm:today ext:pdf";
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);

        vm.SyncFromQuery(query);

        Assert.Multiple(() =>
        {
            Assert.That(vm.Menu.IsSelected, Is.True);
            Assert.That(vm.Menu.ActiveCount, Is.EqualTo(2));
            Assert.That(vm.Menu.HasActiveCount, Is.True);
            Assert.That(vm.Menu.ActiveCountText, Is.EqualTo("2"));
            Assert.That(vm.HasActiveFilters, Is.True);
            Assert.That(vm.ShowClearFilters, Is.True);
        });

        vm.ClearAllFilters();

        Assert.Multiple(() =>
        {
            Assert.That(query, Is.EqualTo("report"));
            Assert.That(vm.Menu.IsSelected, Is.False);
            Assert.That(vm.Menu.ActiveCount, Is.EqualTo(0));
            Assert.That(vm.Menu.HasActiveCount, Is.False);
            Assert.That(vm.HasActiveFilters, Is.False);
            Assert.That(vm.ShowClearFilters, Is.False);
        });
    }

    private static string Describe(object item) => item switch
    {
        QueryFilterItemViewModel filter => filter.Id.ToString(),
        QueryFilterQuickExtensionViewModel quick => quick.Extension,
        QueryFilterHistorySearchState => "History",
        QueryFilterMenuState => "Menu",
        _ => item.GetType().Name
    };
}
