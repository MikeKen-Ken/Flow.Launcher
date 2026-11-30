using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.SearchFilters;
using Flow.Launcher.Storage;
using Flow.Launcher.ViewModel;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
public class HistorySearchToggleTest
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
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key switch
        {
            "executeQuery" => "Execute {0}",
            "lastExecuteTime" => "Last executed {0}",
            _ => key
        });
        api.Setup(a => a.FuzzySearch(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string query, string text) =>
            {
                var matched = !string.IsNullOrEmpty(text)
                    && text.Contains(query, StringComparison.OrdinalIgnoreCase);
                return new MatchResult(matched, SearchPrecisionScore.Regular)
                {
                    RawScore = matched ? 100 : 0
                };
            });
        SetApi(api.Object);
    }

    [TearDown]
    public void TearDown()
    {
        SetApi(_previousApi);
    }

    [Test]
    public void ToggleHistorySearch_WithExistingQueryAndFilter_PreservesBothAndFiltersHistory()
    {
        var viewModel = CreateViewModel(
            HistoryItem("Notepad", "notepad.exe", "notepad ext:exe", minutesAgo: 2),
            HistoryItem("Calculator", "calc.exe", "calc", minutesAgo: 1));
        viewModel.Settings.HistoryStyle = HistoryStyle.Query;
        viewModel.QueryText = "notepad ext:exe";

        viewModel.QueryFilters.ToggleHistorySearch();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HistorySelected(), Is.True);
            Assert.That(viewModel.QueryText, Is.EqualTo("notepad ext:exe"));
            Assert.That(viewModel.QueryFilters.HistorySearch.IsSelected, Is.True);
            Assert.That(viewModel.QueryFilters.QuickExtensions.Single(item => item.Extension == "exe").IsSelected, Is.True);
            Assert.That(viewModel.History.Results.Select(item => item.Result.Title), Is.EqualTo(new[] { "Execute notepad ext:exe" }));
            Assert.That(viewModel.History.SelectedIndex, Is.EqualTo(0));
            Assert.That(viewModel.History.SelectedItem?.Result.Title, Is.EqualTo("Execute notepad ext:exe"));
        });
    }

    [Test]
    public void ToggleHistorySearch_WithNoMatchingHistory_ClearsSelectionAndPreview()
    {
        var viewModel = CreateViewModel(
            HistoryItem("Notepad", "notepad.exe", "notepad", minutesAgo: 1));
        viewModel.PreviewSelectedItem = new ResultViewModel(new Result { Title = "Previous" }, viewModel.Settings);
        viewModel.QueryText = "missing";

        viewModel.QueryFilters.ToggleHistorySearch();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HistorySelected(), Is.True);
            Assert.That(viewModel.QueryText, Is.EqualTo("missing"));
            Assert.That(viewModel.History.Results, Is.Empty);
            Assert.That(viewModel.History.SelectedItem, Is.Null);
            Assert.That(viewModel.PreviewSelectedItem, Is.Null);
        });
    }

    [Test]
    public void ToggleHistorySearch_WhenReturningToResults_KeepsEditedQueryText()
    {
        var viewModel = CreateViewModel(
            HistoryItem("Notepad", "notepad.exe", "notepad", minutesAgo: 2),
            HistoryItem("Calculator", "calc.exe", "calc", minutesAgo: 1));
        viewModel.QueryText = "notepad";

        viewModel.QueryFilters.ToggleHistorySearch();
        viewModel.QueryText = "calc";
        viewModel.QueryFilters.ToggleHistorySearch();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.QueryResultsSelected(), Is.True);
            Assert.That(viewModel.QueryFilters.HistorySearch.IsSelected, Is.False);
            Assert.That(viewModel.QueryText, Is.EqualTo("calc"));
        });
    }

    [Test]
    public async Task EscCommand_AfterToggleHistorySearch_KeepsQueryTextAsync()
    {
        var viewModel = CreateViewModel(
            HistoryItem("Notepad", "notepad.exe", "notepad", minutesAgo: 2),
            HistoryItem("Calculator", "calc.exe", "calc", minutesAgo: 1));
        viewModel.QueryText = "notepad";

        viewModel.QueryFilters.ToggleHistorySearch();
        viewModel.QueryText = "calc";
        await viewModel.EscCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.QueryResultsSelected(), Is.True);
            Assert.That(viewModel.QueryFilters.HistorySearch.IsSelected, Is.False);
            Assert.That(viewModel.QueryText, Is.EqualTo("calc"));
        });
    }

    [Test]
    public async Task LoadHistoryCommand_WithExistingQuery_StillClearsAndRestoresQueryTextAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
        await application.Dispatcher.InvokeAsync(async () =>
        {
            var viewModel = CreateViewModel(
                HistoryItem("Notepad", "notepad.exe", "notepad", minutesAgo: 2),
                HistoryItem("Calculator", "calc.exe", "calc", minutesAgo: 1));
            viewModel.QueryText = "notepad";

            await viewModel.LoadHistoryCommand.ExecuteAsync(null);

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HistorySelected(), Is.True);
                Assert.That(viewModel.QueryText, Is.Empty);
                Assert.That(viewModel.History.Results.Select(item => item.Result.Title), Is.EqualTo(new[] { "Calculator", "Notepad" }));
            });

            await viewModel.LoadHistoryCommand.ExecuteAsync(null);

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.QueryResultsSelected(), Is.True);
                Assert.That(viewModel.QueryText, Is.EqualTo("notepad"));
            });
        }).Task.Unwrap();
#pragma warning restore VSTHRD001
    }

    private static LastOpenedHistoryResult HistoryItem(string title, string subTitle, string query, int minutesAgo) => new()
    {
        Title = title,
        SubTitle = subTitle,
        Query = query,
        PluginID = "plugin",
        ExecutedDateTime = DateTime.Now.AddMinutes(-minutesAgo)
    };

    private static MainViewModel CreateViewModel(params LastOpenedHistoryResult[] historyItems)
    {
        var settings = new Settings
        {
            ShowHomePage = false,
            ShowHistoryResultsForHomePage = false,
            AlwaysPreview = false,
            HistoryStyle = HistoryStyle.LastOpened
        };

        var viewModel = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        SetField(viewModel, "<Settings>k__BackingField", settings);
        viewModel.ResultAreaColumn = 3; // ResultAreaColumnPreviewHidden

        var results = new ResultsViewModel(settings, viewModel);
        var contextMenu = new ResultsViewModel(settings, viewModel);
        var history = new ResultsViewModel(settings, viewModel);

        SetField(viewModel, "<Results>k__BackingField", results);
        SetField(viewModel, "<ContextMenu>k__BackingField", contextMenu);
        SetField(viewModel, "<History>k__BackingField", history);
        SetField(viewModel, "_selectedResults", results);

        var historyStorage = new Storage.History();
        foreach (var item in historyItems)
        {
            historyStorage.LastOpenedHistoryItems.Add(item);
        }

        SetField(viewModel, "_history", historyStorage);
        SetField(viewModel, "_queryTextBeforeLeaveResults", string.Empty);
        SetField(viewModel, "_queryText", string.Empty);
        SetField(viewModel, "_lastQuery", new Query());
        SetField(viewModel, "_progressQueryDict", new ConcurrentDictionary<Guid, Query>());
        SetField(viewModel, "_emptyResult", new List<Result>());
        SetField(viewModel, "_emptyDialogJumpResult", new List<DialogJumpResult>());

        var queryFilters = new QueryFilterBarViewModel(
            settings,
            () => viewModel.QueryText,
            query => viewModel.ChangeQueryText(query),
            () => viewModel.ToggleHistorySearchCommand.Execute(null));
        SetField(viewModel, "<QueryFilters>k__BackingField", queryFilters);

        return viewModel;
    }

    private static void SetField(object target, string name, object value)
    {
        typeof(MainViewModel)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);
    }

    private static void SetApi(IPublicAPI api)
    {
        typeof(App)
            .GetProperty(nameof(App.API), BindingFlags.Static | BindingFlags.Public)!
            .SetValue(null, api);
    }

    private static Task<Application> GetApplicationAsync()
    {
        var current = Application.Current;
        if (current != null)
        {
            if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished ||
                !current.Dispatcher.Thread.IsAlive)
            {
                throw new InvalidOperationException(
                    "The existing WPF application dispatcher is unavailable.");
            }

            return Task.FromResult(current);
        }

        var ready = new TaskCompletionSource<Application>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ready.SetResult(application);
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }
}
