using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Helper;
using Flow.Launcher.History;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.DialogJump;
using Flow.Launcher.Infrastructure.Hotkey;
using Flow.Launcher.Infrastructure.Storage;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.SearchFilters;
using Flow.Launcher.Storage;
using iNKORE.UI.WPF.Modern;
using Microsoft.VisualStudio.Threading;

namespace Flow.Launcher.ViewModel
{
    // File-level alias loses to the enclosing Flow.Launcher.History namespace (CS0118).
    using History = global::Flow.Launcher.Storage.History;

    public partial class MainViewModel : BaseModel, ISavable, IDisposable, IResultUpdateRegister
    {
        #region Private Fields

        private static readonly string ClassName = nameof(MainViewModel);
        private const string ShellPluginId = "D409510CD0D2481F853690A07E6DC426";

        private Query _lastQuery;
        private string _lastRouteKey;
        private bool _previousIsHomeQuery;
        private readonly ConcurrentDictionary<Guid, Query> _progressQueryDict = new(); // Used for QueryResultAsync
        private Query _updateQuery; // Used for ResultsUpdated
        private string _queryTextBeforeLeaveResults;
        private string _ignoredQueryText; // Used to ignore query text change when switching between context menu and query results
        private bool _preserveQueryTextInHistory;

        private ResultsQuerySelection _selectionBeforeContextMenu;

        private readonly FlowLauncherJsonStorage<History> _historyItemsStorage;
        private readonly History _history;
        private int lastHistoryIndex = 1;
        private readonly FlowLauncherJsonStorage<UserSelectedRecord> _userSelectedRecordStorage;
        private readonly FlowLauncherJsonStorageTopMostRecord _topMostRecord;
        private readonly UserSelectedRecord _userSelectedRecord;

        private CancellationTokenSource _updateSource; // Used to cancel old query flows
        private CancellationToken _updateToken; // Used to avoid ObjectDisposedException of _updateSource.Token

        private ChannelWriter<ResultsForUpdate> _resultsUpdateChannelWriter;
        private Task _resultsViewUpdateTask;

        private readonly IReadOnlyList<Result> _emptyResult = new List<Result>();
        private readonly IReadOnlyList<DialogJumpResult> _emptyDialogJumpResult = new List<DialogJumpResult>();

        private readonly PluginMetadata _historyMetadata = new()
        {
            ID = "298303A65D128A845D28A7B83B3968C2", // ID is for identifying the update plugin in UpdateActionAsync
            Priority = 0 // Priority is for calculating scores in UpdateResultView
        };

        private bool _taskbarShownByFlow = false;
        private CancellationTokenSource _clockCts;
        private PeriodicTimer _clockTimer;
        private readonly SemaphoreSlim _clockWakeSignal = new(0, 1);
        private readonly Lock _historySaveLock = new();
        private CancellationTokenSource _historySaveCts;
        private bool _historyDirty;

        private sealed record ResultsQuerySelection(
            ResultsViewModel Source,
            string QueryText,
            Result SelectedResult,
            int SelectedIndex);

        #endregion

        #region Constructor

        public MainViewModel()
        {
            _queryTextBeforeLeaveResults = "";
            _queryText = "";
            _lastQuery = new Query();
            _ignoredQueryText = null; // null as invalid value

            Settings = Ioc.Default.GetRequiredService<Settings>();
            Settings.PropertyChanged += HandleSettingsPropertyChanged;

            _historyItemsStorage = new FlowLauncherJsonStorage<History>();
            _history = _historyItemsStorage.Load();
            _userSelectedRecordStorage = new FlowLauncherJsonStorage<UserSelectedRecord>();
            _userSelectedRecord = _userSelectedRecordStorage.Load();
            _topMostRecord = new FlowLauncherJsonStorageTopMostRecord();

            ContextMenu = new ResultsViewModel(Settings, this)
            {
                LeftClickResultCommand = OpenResultCommand,
                RightClickResultCommand = LoadContextMenuCommand,
                IsPreviewOn = Settings.AlwaysPreview
            };
            Results = new ResultsViewModel(Settings, this)
            {
                LeftClickResultCommand = OpenResultCommand,
                RightClickResultCommand = LoadContextMenuCommand,
                IsPreviewOn = Settings.AlwaysPreview
            };
            History = new ResultsViewModel(Settings, this)
            {
                LeftClickResultCommand = OpenResultCommand,
                RightClickResultCommand = LoadContextMenuCommand,
                IsPreviewOn = Settings.AlwaysPreview
            };
            _selectedResults = Results;

            QueryFilters = new QueryFilterBarViewModel(
                Settings,
                () => QueryText,
                query => ChangeQueryText(query),
                ToggleHistorySearch);

            ResultAreaColumn = Settings.AlwaysPreview ? ResultAreaColumnPreviewShown : ResultAreaColumnPreviewHidden;

            Results.PropertyChanged += HandleResultsPropertyChanged;
            History.PropertyChanged += HandleHistoryPropertyChanged;
            ContextMenu.PropertyChanged += HandleContextMenuPropertyChanged;
            Results.Results.CollectionChanged += HandleResultsCollectionChanged;
            History.Results.CollectionChanged += HandleResultsCollectionChanged;
            ContextMenu.Results.CollectionChanged += HandleResultsCollectionChanged;
            Results.BatchUpdateCompleted += NotifyUiStatusChanged;
            History.BatchUpdateCompleted += NotifyUiStatusChanged;
            ContextMenu.BatchUpdateCompleted += NotifyUiStatusChanged;

            RegisterViewUpdate();
            _ = RegisterClockAndDateUpdateAsync();

            ThemeManager.Current.ActualApplicationThemeChanged += ThemeManager_ActualApplicationThemeChanged;
        }

        private void ThemeManager_ActualApplicationThemeChanged(ThemeManager sender, object args)
        {
            ActualApplicationThemeChanged?.Invoke(
                Application.Current,
                new ActualApplicationThemeChangedEventArgs()
                {
                    IsDark = sender.ActualApplicationTheme == ApplicationTheme.Dark
                });
        }

        private void RegisterViewUpdate()
        {
            var resultUpdateChannel = Channel.CreateUnbounded<ResultsForUpdate>();
            _resultsUpdateChannelWriter = resultUpdateChannel.Writer;
            _resultsViewUpdateTask =
                Task.Run(UpdateActionAsync).ContinueWith(continueAction,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

            async Task UpdateActionAsync()
            {
                var queue = new Dictionary<string, ResultsForUpdate>();
                var channelReader = resultUpdateChannel.Reader;
                long lastFlush = 0;

                // it is not supposed to be false because it won't be complete
                while (await channelReader.WaitToReadAsync().ConfigureAwait(false))
                {
                    var sinceLastFlush = lastFlush == 0
                        ? TimeSpan.MaxValue
                        : System.Diagnostics.Stopwatch.GetElapsedTime(lastFlush);
                    await ResultBatchWindow.WaitForNextBatchAsync(sinceLastFlush).ConfigureAwait(false);
                    while (channelReader.TryRead(out var item))
                    {
                        if (!item.Token.IsCancellationRequested)
                        {
                            // Indicate if to clear existing results so to show only ones from plugins with action keywords
                            var query = item.Query;
                            var currentIsHomeQuery = query.IsHomeQuery;
                            var shouldClearExistingResults = ShouldClearExistingResultsForQuery(query, currentIsHomeQuery, item.RouteKey);
                            _lastQuery = item.Query;
                            if (item.RouteKey is not null)
                                _lastRouteKey = item.RouteKey;
                            _previousIsHomeQuery = currentIsHomeQuery;

                            // If the queue already has the item, we need to pass the shouldClearExistingResults flag
                            if (queue.TryGetValue(item.ID, out var existingItem))
                            {
                                item.ShouldClearExistingResults = shouldClearExistingResults || existingItem.ShouldClearExistingResults;
                            }
                            else
                            {
                                item.ShouldClearExistingResults = shouldClearExistingResults;
                            }

                            queue[item.ID] = item;
                        }
                    }

                    if (queue.Count > 0)
                    {
                        UpdateResultView(queue.Values);
                        queue.Clear();
                        lastFlush = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                }

                if (!_disposed)
                    App.API.LogError(ClassName, "Unexpected ResultViewUpdate ends");
            }

            void continueAction(Task t)
            {
#if DEBUG
                throw t.Exception;
#else
                App.API.LogError(ClassName, $"Error happen in task dealing with viewupdate for results. {t.Exception}");
                _resultsViewUpdateTask =
                    Task.Run(UpdateActionAsync).ContinueWith(continueAction, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
#endif
            }
        }

        public void RegisterResultsUpdatedEvent(PluginPair pair)
        {
            if (pair.Plugin is not IResultUpdated plugin) return;

            plugin.ResultsUpdated += (s, e) =>
            {
                if (_updateQuery == null || e.Query.OriginalQuery != _updateQuery.OriginalQuery || e.Token.IsCancellationRequested)
                {
                    return;
                }

                var token = e.Token == default ? _updateToken : e.Token;

                IReadOnlyList<Result> resultsCopy;
                if (e.Results == null)
                {
                    resultsCopy = _emptyResult;
                }
                else
                {
                    // make a clone to avoid possible issue that plugin will also change the list and items when updating view model
                    resultsCopy = DeepCloneResults(e.Results, false, token);
                }

                foreach (var result in resultsCopy)
                {
                    if (string.IsNullOrEmpty(result.BadgeIcoPath))
                    {
                        result.BadgeIcoPath = pair.Metadata.IcoPath;
                    }
                }

                PluginManager.UpdatePluginMetadata(resultsCopy, pair.Metadata, e.Query);

                if (token.IsCancellationRequested) return;

                App.API.LogDebug(ClassName, $"Update results for plugin <{pair.Metadata.Name}>");

                if (!_resultsUpdateChannelWriter.TryWrite(new ResultsForUpdate(resultsCopy, pair.Metadata, e.Query,
                    token)))
                {
                    App.API.LogError(ClassName, "Unable to add item to Result Update Queue");
                }
            };
        }

        private void UpdateClockAndDateText()
        {
            var now = DateTime.Now;
            if (Settings?.UseClock == true)
                ClockText = now.ToString(Settings.TimeFormat, CultureInfo.CurrentCulture);
            if (Settings?.UseDate == true)
                DateText = now.ToString(Settings.DateFormat, CultureInfo.CurrentCulture);
        }

        private async Task RegisterClockAndDateUpdateAsync()
        {
            _clockCts = new CancellationTokenSource();
            _clockTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var token = _clockCts.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (!MainWindowVisibilityStatus)
                    {
                        if (_clockWakeSignal != null)
                        {
                            await _clockWakeSignal.WaitAsync(token).ConfigureAwait(false);
                            continue;
                        }
                        break;
                    }

                    UpdateClockAndDateText();
                    if (!await _clockTimer.WaitForNextTickAsync(token).ConfigureAwait(false))
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on dispose
            }
            catch (ObjectDisposedException)
            {
                // Expected on dispose
            }
        }

        internal event Action FocusFilterBarRequested;

        [RelayCommand]
        private void FocusFilterBar()
        {
            if (FocusFilterBarRequested is not null)
            {
                FocusFilterBarRequested.Invoke();
                return;
            }

            if (Application.Current?.MainWindow is MainWindow window
                && window.SearchFilterBar.IsVisible
                && !window.IsFilterPopupOpen)
            {
                window.SearchFilterBar.FocusFirstChip();
            }
        }

        [RelayCommand]
        private async Task ReloadPluginDataAsync()
        {
            Hide();

            await PluginManager.ReloadDataAsync().ConfigureAwait(false);
            App.API.ShowMsg(Localize.success(),
                Localize.completedSuccessfully());
        }

        [RelayCommand]
        private void ToggleHistorySearch()
        {
            if (HistorySelected())
            {
                SelectResults(Results, preserveQueryText: _preserveQueryTextInHistory || !string.IsNullOrEmpty(QueryText));
                return;
            }

            SelectResults(History, preserveQueryText: true);
            if (History.Results.Count > 0)
            {
                History.SelectedIndex = 0;
                History.SelectedItem = History.Results[0];
            }
            else
            {
                History.SelectedItem = null;
                PreviewSelectedItem = null;
            }
        }

        [RelayCommand]
        private async Task LoadHistoryAsync()
        {
            if (QueryResultsSelected())
            {
                SelectedResults = History;
                if (History.Results.Count > 0)
                {
                    SelectedResults.SelectedIndex = 0;
                    SelectedResults.SelectedItem = History.Results[0];
                }
            }
            else
            {
                SelectedResults = Results;
                PreviewSelectedItem = Results.SelectedItem;
                await UpdatePreviewAsync();
            }
        }

        [RelayCommand]
        private void RemoveSelectedHistoryItem()
        {
            if (!CanRemoveSelectedHistoryItem()
                || SelectedResults.SelectedItem?.Result is not LastOpenedHistoryResult selected)
                return;

            RemoveHistoryItem(selected);
        }

        internal void RemoveHistoryItem(Result result)
        {
            if (result is not LastOpenedHistoryResult selectedHistoryItem || _historyItemsStorage == null)
                return;

            var storedHistoryItem = selectedHistoryItem.SourceHistoryItem ?? selectedHistoryItem;
            var selectedResults = SelectedResults;
            var selectedIndex = selectedResults?.SelectedIndex ?? 0;

            if (_history.Remove(storedHistoryItem, removeAllMatchingResults: Settings.HistoryStyle == HistoryStyle.LastOpened) == 0)
                return;

            ScheduleHistorySave();
            if (HistorySelected())
            {
                QueryHistory();

                if (History.Results.Count == 0)
                {
                    History.SelectedItem = null;
                    PreviewSelectedItem = null;
                    return;
                }

                var nextSelectedIndex = Math.Clamp(selectedIndex, 0, History.Results.Count - 1);
                History.SelectedIndex = nextSelectedIndex;
                History.SelectedItem = History.Results[nextSelectedIndex];
                return;
            }

            Query(false, isReQuery: true);
        }

        [RelayCommand]
        public void ReQuery()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    _ = dispatcher.BeginInvoke(ReQuery);
                }
                return;
            }

            if (QueryResultsSelected())
            {
                // When we are re-querying, we should not delay the query
                _ = QueryResultsAsync(false, isReQuery: true);
            }
        }

        public void ReQuery(bool reselect)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    _ = dispatcher.BeginInvoke(() => ReQuery(reselect));
                }
                return;
            }

            BackToQueryResults();
            // When we are re-querying, we should not delay the query
            _ = QueryResultsAsync(false, isReQuery: true, reSelect: reselect);
        }

        [RelayCommand]
        public void ReverseHistory()
        {
            var historyItems = _history.GetLastOpenedHistoryItemsSnapshot();
            if (historyItems.Count > 0)
            {
                var index = Math.Clamp(lastHistoryIndex, 1, historyItems.Count);
                ChangeQueryText(historyItems[^index].Query);
                if (index < historyItems.Count)
                {
                    lastHistoryIndex = index + 1;
                }
            }
        }

        [RelayCommand]
        public void ForwardHistory()
        {
            var historyItems = _history.GetLastOpenedHistoryItemsSnapshot();
            if (historyItems.Count > 0)
            {
                var index = Math.Clamp(lastHistoryIndex, 1, historyItems.Count);
                ChangeQueryText(historyItems[^index].Query);
                if (index > 1)
                {
                    lastHistoryIndex = index - 1;
                }
            }
        }

        [RelayCommand]
        private async Task LoadContextMenuAsync(Result result)
        {
            if (ContextMenuSelected())
            {
                await ReturnFromContextMenuAsync();
                return;
            }

            // For Dialog Jump and right click mode, we need to navigate to the path
            if (_isDialogJump && Settings.DialogJumpResultBehaviour == DialogJumpResultBehaviours.RightClick)
            {
                if (SelectedResults.SelectedItem != null && DialogWindowHandle != nint.Zero)
                {
                    var dialogResult = SelectedResults.SelectedItem.Result;
                    if (dialogResult is DialogJumpResult dialogJumpResult)
                    {
                        Win32Helper.SetForegroundWindow(DialogWindowHandle);
                        _ = Task.Run(() => DialogJump.JumpToPathAsync(DialogWindowHandle, dialogJumpResult.DialogJumpPath));
                    }
                }
                return;
            }

            // History rows have no plugin menu. Right-click fills the box with the saved query text.
            if (TryRestoreHistorySearch(result))
                return;

            // For query mode, we load context menu
            if (QueryResultsSelected())
            {
                // When switch to ContextMenu from QueryResults, but no item being chosen, should do nothing
                // i.e. Shift+Enter/Ctrl+O right after Alt + Space should do nothing
                var selected = SelectedResults.SelectedItem?.Result;
                if (selected != null &&
                    !string.IsNullOrEmpty(selected.PluginID)) // Do not show context menu for history results
                {
                    _selectionBeforeContextMenu = new ResultsQuerySelection(
                        SelectedResults,
                        QueryText,
                        selected,
                        SelectedResults.SelectedIndex);
                    SelectedResults = ContextMenu;
                }
            }
            else
            {
                SelectedResults = Results;
                PreviewSelectedItem = Results.SelectedItem;
                await UpdatePreviewAsync();
            }
        }

        private async Task ReturnFromContextMenuAsync()
        {
            var previousSelection = _selectionBeforeContextMenu;
            var source = previousSelection?.Source ?? Results;

            // Return to the previous results view and restore the query text
            SelectedResults = source;
            if (source == History)
            {
                await ChangeQueryTextAsync(previousSelection?.QueryText);

                // Returning to History rebuilds its results and selects the first row. Locate the rebuilt
                // context-menu target, falling back to its previous index if the history context menu changed meanwhile.
                var restoredIndex = previousSelection?.SelectedResult == null
                    ? -1
                    : source.Results.FindIndex(item =>
                        item.Result != null &&
                        ResultEqual(item.Result, previousSelection.SelectedResult));
                if (restoredIndex < 0 && previousSelection?.SelectedIndex >= 0 && source.Results.Count > 0)
                {
                    restoredIndex = Math.Min(previousSelection.SelectedIndex, source.Results.Count - 1);
                }
                if (restoredIndex >= 0)
                {
                    source.SelectedIndex = restoredIndex;
                    source.SelectedItem = source.Results[restoredIndex];
                }
            }

            // Refresh the preview panel to show the previously selected result
            PreviewSelectedItem = source.SelectedItem;
            await UpdatePreviewAsync();

            _selectionBeforeContextMenu = null;
        }

        private static bool ResultEqual(Result result1, Result result2)
        {
            if (string.IsNullOrEmpty(result1.RecordKey) || string.IsNullOrEmpty(result2.RecordKey))
            {
                return result1.Title == result2.Title
                    && result1.SubTitle == result2.SubTitle
                    && result1.PluginID == result2.PluginID;
            }
            else
            {
                return result1.RecordKey == result2.RecordKey
                    && result1.PluginID == result2.PluginID;
            }
        }

        /// <summary>
        /// Right arrow in the query list, on a history row, fills the search box with that row's saved text.
        /// </summary>
        internal bool RestoreSelectedHistorySearch()
        {
            return TryRestoreHistorySearch(null);
        }

        private bool TryRestoreHistorySearch(Result result)
        {
            return ResultHelper.TryRestoreHistorySearch(result ?? SelectedResults.SelectedItem?.Result);
        }

        [RelayCommand]
        private void Backspace(object index)
        {
            var query = QueryBuilder.Build(QueryText, QueryText.Trim(), PluginManager.GetNonGlobalPlugins());

            // GetPreviousExistingDirectory does not require trailing '\', otherwise will return empty string
            var path = FilesFolders.GetPreviousExistingDirectory((_) => true, query.Search.TrimEnd('\\'));

            var actionKeyword = string.IsNullOrEmpty(query.ActionKeyword) ? string.Empty : $"{query.ActionKeyword} ";

            ChangeQueryText($"{actionKeyword}{path}");
        }

        [RelayCommand]
        private void AutocompleteQuery()
        {
            var result = SelectedResults.SelectedItem?.Result;
            if (result != null && QueryResultsSelected()) // SelectedItem returns null if selection is empty.
            {
                var autoCompleteText = result.Title;

                if (!string.IsNullOrEmpty(result.AutoCompleteText))
                {
                    autoCompleteText = result.AutoCompleteText;
                }
                else if (!string.IsNullOrEmpty(SelectedResults.SelectedItem?.QuerySuggestionText))
                {
                    //var defaultSuggestion = SelectedResults.SelectedItem.QuerySuggestionText;
                    //// check if result.actionkeywordassigned is empty
                    //if (!string.IsNullOrEmpty(result.ActionKeywordAssigned))
                    //{
                    //    autoCompleteText = $"{result.ActionKeywordAssigned} {defaultSuggestion}";
                    //}

                    autoCompleteText = SelectedResults.SelectedItem.QuerySuggestionText;
                }

                var specialKeyState = GlobalHotkey.CheckModifiers();
                if (specialKeyState.ShiftPressed)
                {
                    autoCompleteText = result.SubTitle;
                }

                ChangeQueryText(autoCompleteText);
            }
        }

        [RelayCommand]
        private async Task OpenResultAsync(string index)
        {
            // Must check query results selected before executing the action
            var queryResultsSelected = QueryResultsSelected();
            var results = SelectedResults;
            if (results == null)
            {
                return;
            }

            if (index is not null)
            {
                if (!int.TryParse(index, out var targetIndex) || targetIndex < 0 || targetIndex >= results.Results.Count)
                {
                    return;
                }

                results.SelectedIndex = targetIndex;
            }

            var result = results.SelectedItem?.Result;
            if (result == null)
            {
                return;
            }

            // New history result must be recorded before ExecuteAsync and Hide() is called, otherwise when in 'Empty Last Query' query style mode
            // the QueryAsync call will reconstruct the result list without the new item.
            // This must happen before ExecuteAsync because some plugin actions call HideMainWindow() inside their action,
            // which triggers a home query that reads history before _history.Add would have been called.
            // Record query results and refresh selected history entries before the next home query.
            // Context-menu commands are saved as an action on the result they belong to.
            // not null means pressing modifier key + number, should ignore the modifier key
            var specialKeyState = index is not null ? SpecialKeyState.Default : GlobalHotkey.CheckModifiers();
            if (queryResultsSelected || HistorySelected())
            {
                var runAsAdministrator = queryResultsSelected && HistoryReplay.IsElevatedShortcut(result, specialKeyState);
                if (_history.Add(result, runAsAdministrator: runAsAdministrator))
                    ScheduleHistorySave();
                lastHistoryIndex = 1;
            }
            else if (ContextMenuSelected())
            {
                var source = _contextMenuSource ?? Results.SelectedItem?.Result;
                var recorded = ContextMenuHistory.TryCreate(source, result);
                if (recorded != null && _history.Add(recorded, fromContextMenu: true))
                    ScheduleHistorySave();
                lastHistoryIndex = 1;
            }

            var hideWindow = false;
            var isDialogJumpLeftClick = _isDialogJump && Settings.DialogJumpResultBehaviour == DialogJumpResultBehaviours.LeftClick;

            // For Dialog Jump and left click mode, we need to navigate to the path
            if (isDialogJumpLeftClick)
            {
                if (result is DialogJumpResult dialogJumpResult)
                {
                    Win32Helper.SetForegroundWindow(DialogWindowHandle);
                    _ = Task.Run(() => DialogJump.JumpToPathAsync(DialogWindowHandle, dialogJumpResult.DialogJumpPath));
                }
                else
                {
                    App.API.LogError(ClassName, "DialogJumpResult expected but got a different result type.");
                }
            }
            // For query mode, we execute the result
            else
            {
                hideWindow = await result.ExecuteAsync(new ActionContext
                {
                    SpecialKeyState = specialKeyState
                });
            }

            // Only hide for query results (not Dialog Jump left-click mode)
            if (!isDialogJumpLeftClick && hideWindow)
            {
                Hide();
            }

            // Record user selected result for result ranking
            _userSelectedRecord.Add(result);
        }

        private static IReadOnlyList<Result> DeepCloneResults(IReadOnlyList<Result> results, bool isDialogJump, CancellationToken token = default)
        {
            var resultsCopy = new List<Result>();

            if (isDialogJump)
            {
                foreach (var result in results.ToList())
                {
                    if (token.IsCancellationRequested) break;

                    var resultCopy = ((DialogJumpResult)result).Clone();
                    resultsCopy.Add(resultCopy);
                }
            }
            else
            {
                foreach (var result in results.ToList())
                {
                    if (token.IsCancellationRequested) break;

                    var resultCopy = result.Clone();
                    resultsCopy.Add(resultCopy);
                }
            }

            return resultsCopy;
        }

        #endregion

        #region BasicCommands

        [RelayCommand]
        private void OpenSetting()
        {
            App.API.OpenSettingDialog();
        }

        [RelayCommand]
        private void SelectHelp()
        {
            App.API.OpenUrl("https://www.flowlauncher.com/docs/#/usage-tips");
        }

        [RelayCommand]
        private void SelectFirstResult()
        {
            SelectedResults.SelectFirstResult();
        }

        [RelayCommand]
        private void SelectLastResult()
        {
            SelectedResults.SelectLastResult();
        }

        [RelayCommand]
        private void SelectPrevPage()
        {
            SelectedResults.SelectPrevPage();
        }

        [RelayCommand]
        private void SelectNextPage()
        {
            SelectedResults.SelectNextPage();
        }

        [RelayCommand]
        private void SelectPrevItem()
        {
            var historyItems = _history.GetLastOpenedHistoryItemsSnapshot();
            if (QueryResultsSelected() // Results selected
                && string.IsNullOrEmpty(QueryText) // No input
                && Results.Visibility != Visibility.Visible // No items in result list, e.g. when home page is off and no query text is entered, therefore the view is collapsed.
                && historyItems.Count > 0) // Have history items
            {
                lastHistoryIndex = 1;
                ReverseHistory();
            }
            else
            {
                SelectedResults.SelectPrevResult();
            }
        }

        [RelayCommand]
        private void SelectNextItem()
        {
            SelectedResults.SelectNextResult();
        }

        [RelayCommand]
        private async Task EscAsync()
        {
            if (ContextMenuSelected())
            {
                await ReturnFromContextMenuAsync();
            }
            else if (!QueryResultsSelected())
            {
                SelectedResults = Results;
                PreviewSelectedItem = Results.SelectedItem;
                await UpdatePreviewAsync();
            }
            else
            {
                Hide();
            }
        }

        public void BackToQueryResults()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    _ = dispatcher.BeginInvoke(BackToQueryResults);
                }
                return;
            }

            if (!QueryResultsSelected())
            {
                SelectedResults = Results;
            }
        }

        [RelayCommand]
        public void ToggleGameMode()
        {
            GameModeStatus = !GameModeStatus;
        }

        [RelayCommand]
        public void CopyAlternative()
        {
            var result = SelectedResults?.SelectedItem?.Result?.CopyText;

            if (result != null)
            {
                App.API.CopyToClipboard(result, directCopy: false);
            }
        }

        #endregion

        #region ViewModel Properties

        public Settings Settings { get; }
        public string ClockText { get; private set; }
        public string DateText { get; private set; }

        public ResultsViewModel Results { get; private set; }

        public ResultsViewModel ContextMenu { get; private set; }

        public ResultsViewModel History { get; private set; }

        public QueryFilterBarViewModel QueryFilters { get; }

        public bool GameModeStatus { get; set; } = false;

        private string _queryText;
        public string QueryText
        {
            get => _queryText;
            set
            {
                if (_queryText != value)
                {
                    _hasCompletedQueryForCurrentText = false;
                }
                _queryText = value;
                QueryFilters?.SyncFromQuery(value);
                OnPropertyChanged();
                NotifyUiStatusChanged();
            }
        }

        [RelayCommand]
        private void IncreaseWidth()
        {
            MainWindowWidth += 100;
            Settings.WindowLeft -= 50;
            OnPropertyChanged(nameof(MainWindowWidth));
        }

        [RelayCommand]
        private void DecreaseWidth()
        {
            if (MainWindowWidth - 100 < 400 || MainWindowWidth == 400)
            {
                MainWindowWidth = 400;
            }
            else
            {
                MainWindowWidth -= 100;
                Settings.WindowLeft += 50;
            }

            OnPropertyChanged(nameof(MainWindowWidth));
        }

        [RelayCommand]
        private void IncreaseMaxResult()
        {
            if (Settings.MaxResultsToShow == 17)
                return;

            Settings.MaxResultsToShow += 1;
        }

        [RelayCommand]
        private void DecreaseMaxResult()
        {
            if (Settings.MaxResultsToShow == 2)
                return;

            Settings.MaxResultsToShow -= 1;
        }

        /// <summary>
        /// we need move cursor to end when we manually changed query
        /// but we don't want to move cursor to end when query is updated from TextBox
        /// </summary>
        /// <param name="queryText"></param>
        /// <param name="isReQuery">Force query even when Query Text doesn't change</param>
        public void ChangeQueryText(string queryText, bool isReQuery = false)
        {
            // Must check access so that we will not block the UI thread which causes window visibility issue
            if (!Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.Invoke(() => ChangeQueryText(queryText, isReQuery));
                return;
            }

            if (QueryText != queryText)
            {
                // Change query text first
                QueryText = queryText;
                // When we are changing query from codes, we should not delay the query
                Query(false, isReQuery: false);

                // set to false so the subsequent set true triggers
                // PropertyChanged and MoveQueryTextToEnd is called
                QueryTextCursorMovedToEnd = false;
            }
            else if (isReQuery)
            {
                // When we are re-querying, we should not delay the query
                Query(false, isReQuery: true);
            }

            QueryTextCursorMovedToEnd = true;
        }

        /// <summary>
        /// Async version of <see cref="ChangeQueryText"/>
        /// </summary>
        private long _visibilityVersion;
        private static readonly Func<TimeSpan, Task> DefaultHideDelayAsync = static delay => Task.Delay(delay);
        internal bool BypassLoadingOrExitingCheck { get; set; }
        internal Func<TimeSpan, Task> HideDelayAsync { get; set; } = DefaultHideDelayAsync;

        private async Task ChangeQueryTextAsync(string queryText, bool isReQuery = false)
        {
            // Must check access so that we will not block the UI thread which causes window visibility issue
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                await dispatcher.InvokeAsync(() => ChangeQueryTextAsync(queryText, isReQuery));
                return;
            }

            if (QueryText != queryText)
            {
                // Change query text first
                QueryText = queryText;
                // When we are changing query from codes, we should not delay the query
                await QueryAsync(false, isReQuery: false);

                // set to false so the subsequent set true triggers
                // PropertyChanged and MoveQueryTextToEnd is called
                QueryTextCursorMovedToEnd = false;
            }
            else if (isReQuery)
            {
                // When we are re-querying, we should not delay the query
                await QueryAsync(false, isReQuery: true);
            }

            QueryTextCursorMovedToEnd = true;
        }

        public bool LastQuerySelected { get; set; }

        // This is not a reliable indicator of the cursor's position, it is manually set for a specific purpose.
        public bool QueryTextCursorMovedToEnd { get; set; }

        private ResultsViewModel _selectedResults;

        internal ResultsViewModel SelectedResults
        {
            get => _selectedResults;
            set => SelectResults(value);
        }

        private void SelectResults(ResultsViewModel value, bool? preserveQueryText = null)
        {
            var isReturningFromQueryResults = QueryResultsSelected();
            var isReturningFromContextMenu = ContextMenuSelected();
            var isReturningFromHistory = HistorySelected();
            var shouldPreserveQueryText = value == History
                ? preserveQueryText ?? false
                : value == Results && isReturningFromHistory && (preserveQueryText ?? _preserveQueryTextInHistory);

            if (_selectedResults != value)
                ResetContextMenuSession();
            _selectedResults = value;
            if (QueryResultsSelected())
            {
                _preserveQueryTextInHistory = false;
                Results.Visibility = Visibility.Visible;
                ContextMenu.Visibility = Visibility.Collapsed;
                History.Visibility = Visibility.Collapsed;

                // QueryText setter (used in ChangeQueryText) runs the query again, resetting the selected
                // result from the one that was selected before going into the context menu to the first result.
                // The code below correctly restores QueryText and puts the text caret at the end without
                // running the query again when returning from the context menu.
                if (isReturningFromContextMenu)
                {
                    _queryText = _queryTextBeforeLeaveResults;
                    // When executing OnPropertyChanged, QueryTextBox_TextChanged1 and Query will be called
                    // So we need to ignore it so that we will not call Query again
                    _ignoredQueryText = _queryText;
                    OnPropertyChanged(nameof(QueryText));
                    QueryTextCursorMovedToEnd = true;
                }
                else if (shouldPreserveQueryText)
                {
                    Query(false);
                }
                else
                {
                    ChangeQueryText(_queryTextBeforeLeaveResults);
                }

                // If we are returning from history and we have not set select item yet,
                // we need to clear the preview selected item
                if (isReturningFromHistory && _selectedItemFromQueryResults.HasValue && (!_selectedItemFromQueryResults.Value))
                {
                    PreviewSelectedItem = null;
                }
            }
            else
            {
                _preserveQueryTextInHistory = HistorySelected() && shouldPreserveQueryText;
                Results.Visibility = Visibility.Collapsed;
                if (HistorySelected())
                {
                    ContextMenu.Visibility = Visibility.Collapsed;
                    History.Visibility = Visibility.Visible;
                }
                else
                {
                    ContextMenu.Visibility = Visibility.Visible;
                    History.Visibility = Visibility.Collapsed;
                }

                if (!shouldPreserveQueryText)
                {
                    if (isReturningFromQueryResults)
                    {
                        _queryTextBeforeLeaveResults = QueryText;
                    }

                    // Because of Fody's optimization
                    // setter won't be called when property value is not changed.
                    // so we need manually call Query()
                    // http://stackoverflow.com/posts/25895769/revisions
                    QueryText = string.Empty;
                }

                // When we are changing query because selected results are changed to history or context menu,
                // we should not delay the query
                Query(false);

                if (HistorySelected())
                {
                    // If we are returning from query results and we have not set select item yet,
                    // we need to clear the preview selected item
                    if (isReturningFromQueryResults && _selectedItemFromQueryResults.HasValue && _selectedItemFromQueryResults.Value)
                    {
                        PreviewSelectedItem = null;
                    }
                }
            }

            QueryFilters?.SyncHistorySearch(HistorySelected());
            OnPropertyChanged(nameof(IsQueryResultsActive));
            NotifyUiStatusChanged();
        }

        private UserControl _activeCustomizedPreview;
        private IHostedPreviewDescriptor _activeHostedPreviewDescriptor;
        private volatile bool _customizedPreviewDirty;

        public Visibility ShowCustomizedPreview
            => InternalPreviewVisible && (PreviewSelectedItem?.Result.HostedPreview != null || PreviewSelectedItem?.Result.PreviewPanel != null)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public UserControl CustomizedPreviewControl
        {
            get
            {
                if (_customizedPreviewDirty
                    && (Application.Current?.Dispatcher?.CheckAccess() ?? Thread.CurrentThread.GetApartmentState() == ApartmentState.STA))
                {
                    SyncCustomizedPreview();
                }

                return ShowCustomizedPreview == Visibility.Visible ? _activeCustomizedPreview : null;
            }
        }

        private void InvalidateCustomizedPreview()
        {
            _customizedPreviewDirty = true;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null)
            {
                if (dispatcher.CheckAccess())
                {
                    SyncCustomizedPreview();
                    OnPropertyChanged(nameof(ShowCustomizedPreview));
                    OnPropertyChanged(nameof(CustomizedPreviewControl));
                }
                else
                {
                    _ = dispatcher.BeginInvoke(() =>
                    {
                        SyncCustomizedPreview();
                        OnPropertyChanged(nameof(ShowCustomizedPreview));
                        OnPropertyChanged(nameof(CustomizedPreviewControl));
                    });
                }
                return;
            }

            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                SyncCustomizedPreview();
            }

            OnPropertyChanged(nameof(ShowCustomizedPreview));
            OnPropertyChanged(nameof(CustomizedPreviewControl));
        }

        private void SyncCustomizedPreview()
        {
            if (!_customizedPreviewDirty)
                return;

            _customizedPreviewDirty = false;
            var isInternalVisible = _resultAreaColumn == ResultAreaColumnPreviewShown;
            var result = _previewSelectedItem?.Result;

            var prevDescriptor = _activeHostedPreviewDescriptor;
            var prevControl = _activeCustomizedPreview;

            if (!isInternalVisible || result == null)
            {
                _activeHostedPreviewDescriptor = null;
                _activeCustomizedPreview = null;
                prevDescriptor?.UnbindHostedPreview(prevControl);
                return;
            }

            if (result.HostedPreview is { } descriptor)
            {
                if (!ReferenceEquals(prevDescriptor, descriptor))
                {
                    var nextControl = descriptor.BindHostedPreview();
                    if (prevDescriptor != null && !ReferenceEquals(prevControl, nextControl))
                    {
                        _activeHostedPreviewDescriptor = descriptor;
                        _activeCustomizedPreview = nextControl;
                        prevDescriptor.UnbindHostedPreview(prevControl);
                        return;
                    }

                    _activeHostedPreviewDescriptor = descriptor;
                    _activeCustomizedPreview = nextControl;
                }

                return;
            }

            if (result.PreviewPanel is { } legacyPanel)
            {
                _activeHostedPreviewDescriptor = null;
                _activeCustomizedPreview = legacyPanel.Value;
                prevDescriptor?.UnbindHostedPreview(prevControl);
                return;
            }

            _activeHostedPreviewDescriptor = null;
            _activeCustomizedPreview = null;
            prevDescriptor?.UnbindHostedPreview(prevControl);
        }

        public Visibility ProgressBarVisibility { get; set; }
        public Visibility MainWindowVisibility { get; set; }

        // This is to be used for determining the visibility status of the main window instead of MainWindowVisibility
        // because it is more accurate and reliable representation than using Visibility as a condition check
        public bool MainWindowVisibilityStatus { get; set; } = true;

        public event VisibilityChangedEventHandler VisibilityChanged;
        public event ActualApplicationThemeChangedEventHandler ActualApplicationThemeChanged;

        public Visibility ClockPanelVisibility { get; set; }
        public Visibility SearchIconVisibility { get; set; }
        public double ClockPanelOpacity { get; set; } = 1;
        public double SearchIconOpacity { get; set; } = 1;

        private string _placeholderText;
        public string PlaceholderText
        {
            get => string.IsNullOrEmpty(_placeholderText) ? Localize.queryTextBoxPlaceholder() : _placeholderText;
            set
            {
                _placeholderText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EffectivePlaceholderText));
            }
        }

        public double MainWindowWidth
        {
            get => Settings.WindowSize;
            set
            {
                if (!MainWindowVisibilityStatus) return;
                Settings.WindowSize = value;
            }
        }

        public double MainWindowHeight
        {
            get => Settings.WindowHeightSize;
            set => Settings.WindowHeightSize = value;
        }

        public double QueryBoxFontSize
        {
            get => Settings.QueryBoxFontSize;
            set => Settings.QueryBoxFontSize = value;
        }

        public double ItemHeightSize
        {
            get => Settings.ItemHeightSize;
            set => Settings.ItemHeightSize = value;
        }

        public double ResultItemFontSize
        {
            get => Settings.ResultItemFontSize;
            set => Settings.ResultItemFontSize = value;
        }

        public double ResultSubItemFontSize
        {
            get => Settings.ResultSubItemFontSize;
            set => Settings.ResultSubItemFontSize = value;
        }

        public ImageSource PluginIconSource { get; private set; } = null;

        public string PluginIconPath { get; set; } = null;

        public string OpenResultCommandModifiers => Settings.OpenResultModifiers;

        private static string VerifyOrSetDefaultHotkey(string hotkey, string defaultHotkey)
        {
            try
            {
                var converter = new KeyGestureConverter();
                var key = (KeyGesture)converter.ConvertFromString(hotkey);
            }
            catch (Exception e) when (e is NotSupportedException || e is ArgumentException)
            {
                return defaultHotkey;
            }

            return hotkey;
        }

        private string _cachedPreviewHotkey;
        private string _cachedPreviewHotkeySource;

        public string PreviewHotkey
        {
            get
            {
                var raw = Settings?.PreviewHotkey;
                if (_cachedPreviewHotkey != null && string.Equals(_cachedPreviewHotkeySource, raw, StringComparison.Ordinal))
                    return _cachedPreviewHotkey;

                var resolved = VerifyOrSetDefaultHotkey(raw, "F1");
                _cachedPreviewHotkeySource = raw;
                _cachedPreviewHotkey = resolved;
                return resolved;
            }
        }
        public string AutoCompleteHotkey => VerifyOrSetDefaultHotkey(Settings.AutoCompleteHotkey, "Ctrl+Tab");
        public string AutoCompleteHotkey2 => VerifyOrSetDefaultHotkey(Settings.AutoCompleteHotkey2, "");
        public string SelectNextItemHotkey => VerifyOrSetDefaultHotkey(Settings.SelectNextItemHotkey, "Tab");
        public string SelectNextItemHotkey2 => VerifyOrSetDefaultHotkey(Settings.SelectNextItemHotkey2, "");
        public string SelectPrevItemHotkey => VerifyOrSetDefaultHotkey(Settings.SelectPrevItemHotkey, "Shift+Tab");
        public string SelectPrevItemHotkey2 => VerifyOrSetDefaultHotkey(Settings.SelectPrevItemHotkey2, "");
        public string SelectNextPageHotkey => VerifyOrSetDefaultHotkey(Settings.SelectNextPageHotkey, "");
        public string SelectPrevPageHotkey => VerifyOrSetDefaultHotkey(Settings.SelectPrevPageHotkey, "");
        public string OpenContextMenuHotkey => VerifyOrSetDefaultHotkey(Settings.OpenContextMenuHotkey, "Ctrl+O");
        public string SettingWindowHotkey => VerifyOrSetDefaultHotkey(Settings.SettingWindowHotkey, "Ctrl+I");
        public string OpenHistoryHotkey => VerifyOrSetDefaultHotkey(Settings.OpenHistoryHotkey, "Ctrl+H");
        public string CycleHistoryUpHotkey => VerifyOrSetDefaultHotkey(Settings.CycleHistoryUpHotkey, "Alt+Up");
        public string CycleHistoryDownHotkey => VerifyOrSetDefaultHotkey(Settings.CycleHistoryDownHotkey, "Alt+Down");

        public bool StartWithEnglishMode => Settings.AlwaysStartEn;

        private bool _isWindowVisibleForIme;
        public bool ApplyEnglishImeOnActivation { get; private set; }
        public bool IsImeComposing { get; internal set; }
        public bool IsQueryResultsActive => QueryResultsSelected();

        internal void ConsumeEnglishImeActivation()
        {
            ApplyEnglishImeOnActivation = false;
        }

        #endregion

        private void HandleSettingsPropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            switch (args.PropertyName)
            {
                case nameof(Settings.WindowSize):
                    OnPropertyChanged(nameof(MainWindowWidth));
                    break;
                case nameof(Settings.WindowHeightSize):
                    OnPropertyChanged(nameof(MainWindowHeight));
                    break;
                case nameof(Settings.QueryBoxFontSize):
                    OnPropertyChanged(nameof(QueryBoxFontSize));
                    break;
                case nameof(Settings.ItemHeightSize):
                    OnPropertyChanged(nameof(ItemHeightSize));
                    break;
                case nameof(Settings.ResultItemFontSize):
                    OnPropertyChanged(nameof(ResultItemFontSize));
                    break;
                case nameof(Settings.ResultSubItemFontSize):
                    OnPropertyChanged(nameof(ResultSubItemFontSize));
                    break;
                case nameof(Settings.AlwaysStartEn):
                    OnPropertyChanged(nameof(StartWithEnglishMode));
                    break;
                case nameof(Settings.OpenResultModifiers):
                    OnPropertyChanged(nameof(OpenResultCommandModifiers));
                    break;
                case nameof(Settings.PreviewHotkey):
                    _cachedPreviewHotkey = null;
                    _cachedPreviewHotkeySource = null;
                    OnPropertyChanged(nameof(PreviewHotkey));
                    OnPropertyChanged(nameof(FooterHintText));
                    break;
                case nameof(Settings.Language):
                    NotifyUiStatusChanged();
                    break;
                case nameof(Settings.AutoCompleteHotkey):
                    OnPropertyChanged(nameof(AutoCompleteHotkey));
                    break;
                case nameof(Settings.CycleHistoryUpHotkey):
                    OnPropertyChanged(nameof(CycleHistoryUpHotkey));
                    break;
                case nameof(Settings.CycleHistoryDownHotkey):
                    OnPropertyChanged(nameof(CycleHistoryDownHotkey));
                    break;
                case nameof(Settings.AutoCompleteHotkey2):
                    OnPropertyChanged(nameof(AutoCompleteHotkey2));
                    break;
                case nameof(Settings.SelectNextItemHotkey):
                    OnPropertyChanged(nameof(SelectNextItemHotkey));
                    break;
                case nameof(Settings.SelectNextItemHotkey2):
                    OnPropertyChanged(nameof(SelectNextItemHotkey2));
                    break;
                case nameof(Settings.SelectPrevItemHotkey):
                    OnPropertyChanged(nameof(SelectPrevItemHotkey));
                    break;
                case nameof(Settings.SelectPrevItemHotkey2):
                    OnPropertyChanged(nameof(SelectPrevItemHotkey2));
                    break;
                case nameof(Settings.SelectNextPageHotkey):
                    OnPropertyChanged(nameof(SelectNextPageHotkey));
                    break;
                case nameof(Settings.SelectPrevPageHotkey):
                    OnPropertyChanged(nameof(SelectPrevPageHotkey));
                    break;
                case nameof(Settings.OpenContextMenuHotkey):
                    OnPropertyChanged(nameof(OpenContextMenuHotkey));
                    break;
                case nameof(Settings.SettingWindowHotkey):
                    OnPropertyChanged(nameof(SettingWindowHotkey));
                    break;
                case nameof(Settings.OpenHistoryHotkey):
                    OnPropertyChanged(nameof(OpenHistoryHotkey));
                    break;
            }
        }

        private void HandleContextMenuPropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ResultsViewModel.Visibility))
                NotifyUiStatusChanged();
        }

        private void HandleResultsCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (sender is ResultsViewModel.ResultCollection { IsBatchUpdating: true })
                return;

            NotifyUiStatusChanged();
        }

        private async void HandleResultsPropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            switch (args.PropertyName)
            {
                case nameof(Results.SelectedItem):
                    _selectedItemFromQueryResults = true;
                    PreviewSelectedItem = Results.SelectedItem;
                    try
                    {
                        await UpdatePreviewAsync();
                    }
                    catch (Exception e)
                    {
                        App.API.LogError(ClassName,
                            $"Error updating preview on result selection: {e}");
                    }

                    break;
                case nameof(Results.Visibility):
                    NotifyUiStatusChanged();
                    break;
            }
        }

        private async void HandleHistoryPropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            switch (args.PropertyName)
            {
                case nameof(History.SelectedItem):
                    _selectedItemFromQueryResults = false;
                    PreviewSelectedItem = History.SelectedItem;
                    try
                    {
                        await UpdatePreviewAsync();
                    }
                    catch (Exception e)
                    {
                        App.API.LogError(ClassName,
                            $"Error updating preview on history selection: {e}");
                    }

                    break;
                case nameof(History.Visibility):
                    NotifyUiStatusChanged();
                    break;
            }
        }

        #region Preview

        private static readonly int ResultAreaColumnPreviewShown = 1;
        private static readonly int ResultAreaColumnPreviewHidden = 3;

        private bool? _selectedItemFromQueryResults;

        // User explicitly toggled the preview on or off via hotkey.
        // null means it's unset (so will fall back to the global AlwaysPreview setting).
        private bool? _previewPreferenceFromToggle;

        private ResultViewModel _previewSelectedItem;
        public ResultViewModel PreviewSelectedItem
        {
            get => _previewSelectedItem;
            set
            {
                _previewSelectedItem = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreviewItem));
                InvalidateCustomizedPreview();
            }
        }

        public ResultViewModel ActivePreviewItem => InternalPreviewVisible ? PreviewSelectedItem : null;

        public bool InternalPreviewVisible
        {
            get
            {
                if (ResultAreaColumn == ResultAreaColumnPreviewShown)
                    return true;

                if (ResultAreaColumn == ResultAreaColumnPreviewHidden)
                    return false;
#if DEBUG
                throw new NotImplementedException("ResultAreaColumn should match ResultAreaColumnPreviewShown/ResultAreaColumnPreviewHidden value");
#else
                App.API.LogError(ClassName, "ResultAreaColumnPreviewHidden/ResultAreaColumnPreviewShown int value not implemented", "InternalPreviewVisible");
                return false;
#endif
            }
        }

        private int _resultAreaColumn = ResultAreaColumnPreviewShown;
        public int ResultAreaColumn
        {
            get => _resultAreaColumn;
            set
            {
                if (_resultAreaColumn == value)
                    return;

                _resultAreaColumn = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(InternalPreviewVisible));
                OnPropertyChanged(nameof(ActivePreviewItem));
                InvalidateCustomizedPreview();
            }
        }

        // Tracks whether Flow opened an external preview.
        // This can be stale if external preview program closes the preview or exit without notifying Flow.
        public bool ExternalPreviewVisible { get; private set; }

        private async Task ShowPreviewAsync()
        {
            if (PreviewSelectedItem == null)
                return;

            var useExternalPreview = PluginManager.UseExternalPreview();

            switch (useExternalPreview)
            {
                case true
                    when CanExternalPreviewSelectedResult(out var path):
                    // Internal preview may still be on when user switches to external
                    if (InternalPreviewVisible)
                        HideInternalPreview();

                    await OpenExternalPreviewAsync(path);
                    break;

                case true
                    when !CanExternalPreviewSelectedResult(out var _):
                    if (ExternalPreviewVisible)
                        await CloseExternalPreviewAsync();

                    ShowInternalPreview();
                    break;

                case false:
                    ShowInternalPreview();
                    break;
            }
        }

        private async Task HidePreviewAsync()
        {
            if (ExternalPreviewVisible)
                await CloseExternalPreviewAsync();

            if (InternalPreviewVisible)
                HideInternalPreview();
        }

        [RelayCommand]
        private async Task TogglePreviewAsync()
        {
            if (InternalPreviewVisible || ExternalPreviewVisible)
            {
                _previewPreferenceFromToggle = false;
                await HidePreviewAsync();
            }
            else
            {
                _previewPreferenceFromToggle = true;
                await ShowPreviewAsync();
            }
        }

        private async Task OpenExternalPreviewAsync(string path, bool sendFailToast = true)
        {
            await PluginManager.OpenExternalPreviewAsync(path, sendFailToast).ConfigureAwait(false);
            ExternalPreviewVisible = true;
        }

        private async Task CloseExternalPreviewAsync()
        {
            await PluginManager.CloseExternalPreviewAsync().ConfigureAwait(false);
            ExternalPreviewVisible = false;
        }

        private static async Task SwitchExternalPreviewAsync(string path, bool sendFailToast = true)
        {
            await PluginManager.SwitchExternalPreviewAsync(path, sendFailToast).ConfigureAwait(false);
        }

        private void ShowInternalPreview()
        {
            ResultAreaColumn = ResultAreaColumnPreviewShown;
            if (Results is not null) Results.IsPreviewOn = true;
            if (History is not null) History.IsPreviewOn = true;
            if (ContextMenu is not null) ContextMenu.IsPreviewOn = true;
            PreviewSelectedItem?.LoadPreviewImage();
        }

        private void HideInternalPreview()
        {
            ResultAreaColumn = ResultAreaColumnPreviewHidden;
            if (Results is not null) Results.IsPreviewOn = false;
            if (History is not null) History.IsPreviewOn = false;
            if (ContextMenu is not null) ContextMenu.IsPreviewOn = false;
        }

        // Determines whether the preview pane should be visible.
        private bool ShouldShowPreview()
        {
            if (PreviewSelectedItem == null) return false;
            if (PreviewSelectedItem.Result.PreviewVisibility == PreviewVisibility.Never) return false;
            if (PreviewSelectedItem.Result.PreviewVisibility == PreviewVisibility.Always) return true;
            return _previewPreferenceFromToggle ?? Settings.AlwaysPreview;
        }

        // Shows or hides the correct preview panel. Called on each selection change.
        private async Task UpdatePreviewAsync()
        {
            if (ShouldShowPreview())
                await ShowPreviewAsync();
            else if (InternalPreviewVisible || ExternalPreviewVisible)
                await HidePreviewAsync();
        }

        private bool CanExternalPreviewSelectedResult(out string path)
        {
            path = QueryResultsPreviewed() ? Results.SelectedItem?.Result?.Preview.FilePath : string.Empty;
            return !string.IsNullOrEmpty(path);
        }

        private bool QueryResultsPreviewed()
        {
            return PreviewSelectedItem == Results.SelectedItem;
        }

        // Clears the manual toggle then reevaluates preview
        // Called when the window reopens. 
        public async Task ResetPreviewAsync()
        {
            _previewPreferenceFromToggle = null;

            if (ShouldShowPreview())
            {
                if (PluginManager.AllowAlwaysPreview() && CanExternalPreviewSelectedResult(out var path))
                {
                    // OpenExternalPreviewAsync may not be safe when one is already showing.
                    if (InternalPreviewVisible)
                        HideInternalPreview();
                    if (ExternalPreviewVisible)
                        await CloseExternalPreviewAsync();

                    await OpenExternalPreviewAsync(path);
                }
                else
                {
                    // Close stale external then show internal.
                    // ShowInternalPreview is safe to call even when already visible.
                    if (ExternalPreviewVisible)
                        await CloseExternalPreviewAsync();

                    ShowInternalPreview();
                }
            }
            else
            {
                await HidePreviewAsync();
            }
        }

        #endregion

        #region Query

        public void QueryResults()
        {
            _ = QueryResultsAsync(false);
        }

        public void Query(bool searchDelay, bool isReQuery = false)
        {
            if (QueryResultsSelected())
            {
                // We use this to skip creating a new result set and keep the old results.
                // This matching is used for programmatic QueryText changes (not user typing), 
                // such as when returning to the results from the context menu
                if (_ignoredQueryText != null)
                {
                    if (_ignoredQueryText == QueryText)
                    {
                        _ignoredQueryText = null;
                        return;
                    }
                    else
                    {
                        // If _ignoredQueryText does not match current QueryText, we should still execute Query
                        _ignoredQueryText = null;
                    }
                }

                _ = QueryResultsAsync(searchDelay, isReQuery);
            }
            else if (ContextMenuSelected())
            {
                _ = QueryContextMenuAsync();
            }
            else if (HistorySelected())
            {
                QueryHistory();
            }
        }

        private async Task QueryAsync(bool searchDelay, bool isReQuery = false)
        {
            if (QueryResultsSelected())
            {
                await QueryResultsAsync(searchDelay, isReQuery);
            }
            else if (ContextMenuSelected())
            {
                await QueryContextMenuAsync();
            }
            else if (HistorySelected())
            {
                QueryHistory();
            }
        }

        private void QueryHistory()
        {
            const string id = "Query History ID";
            var query = QueryText.ToLower().Trim();
            History.Clear();

            var results = GetHistoryItems(_history.GetLastOpenedHistoryItemsSnapshot());

            if (!string.IsNullOrEmpty(query))
            {
                var filtered = new List<Result>(results.Count);
                foreach (var r in results)
                {
                    var bestScore = int.MinValue;
                    var matched = false;

                    if (!string.IsNullOrEmpty(r.Title))
                    {
                        var titleMatch = App.API.FuzzySearch(query, r.Title);
                        if (titleMatch.IsSearchPrecisionScoreMet())
                        {
                            matched = true;
                            bestScore = Math.Max(bestScore, titleMatch.Score);
                            r.TitleHighlightData = titleMatch.MatchData;
                        }
                    }

                    if (!string.IsNullOrEmpty(r.SubTitle))
                    {
                        var subTitleMatch = App.API.FuzzySearch(query, r.SubTitle);
                        if (subTitleMatch.IsSearchPrecisionScoreMet())
                        {
                            matched = true;
                            bestScore = Math.Max(bestScore, subTitleMatch.Score);
                        }
                    }

                    if (r is LastOpenedHistoryResult historyResult)
                    {
                        if (!string.IsNullOrEmpty(historyResult.Query))
                        {
                            var queryMatch = App.API.FuzzySearch(query, historyResult.Query);
                            if (queryMatch.IsSearchPrecisionScoreMet())
                            {
                                matched = true;
                                bestScore = Math.Max(bestScore, queryMatch.Score);
                            }
                        }

                        var pluginName = historyResult.Provenance?.PluginName;
                        if (!string.IsNullOrEmpty(pluginName))
                        {
                            var pluginMatch = App.API.FuzzySearch(query, pluginName);
                            if (pluginMatch.IsSearchPrecisionScoreMet())
                            {
                                matched = true;
                                bestScore = Math.Max(bestScore, pluginMatch.Score);
                            }
                        }

                        var actionLabel = HistoryPresentation.From(historyResult)?.ActionLabel
                            ?? historyResult.Provenance?.ActionLabel;
                        if (!string.IsNullOrEmpty(actionLabel))
                        {
                            var actionMatch = App.API.FuzzySearch(query, actionLabel);
                            if (actionMatch.IsSearchPrecisionScoreMet())
                            {
                                matched = true;
                                bestScore = Math.Max(bestScore, actionMatch.Score);
                            }
                        }
                    }

                    if (matched)
                    {
                        r.Score = bestScore;
                        filtered.Add(r);
                    }
                }

                if (filtered.Count == 0)
                {
                    History.SelectedIndex = -1;
                    History.SelectedItem = null;
                }
                else
                {
                    History.AddResults(filtered, id);
                }
            }
            else
            {
                if (results.Count == 0)
                {
                    History.SelectedIndex = -1;
                    History.SelectedItem = null;
                }
                else
                {
                    History.AddResults(results, id);
                }
            }

            NotifyUiStatusChanged();
        }

        private List<Result> GetHistoryItems(
            IEnumerable<LastOpenedHistoryResult> historyItems,
            int? maxResult = null,
            HistorySortOrder sortOrder = HistorySortOrder.NewestFirst)
        {
            var results = new List<LastOpenedHistoryResult>();

            historyItems = HistoryResultSorter.Prepare(historyItems, Settings.HistoryStyle, sortOrder, maxResult);

            foreach (var item in historyItems)
            {
                // Query style normally shows only the search text. A context-menu command or elevated run
                // still needs the file name and action label, in either history style.
                var replayContextMenu = item.Provenance?.FromContextMenu == true;
                var replayElevated = item.Provenance?.RunAsAdministrator == true;
                var copiedItem = item.DeepCopyForHistoryStyle(
                    Settings.HistoryStyle == HistoryStyle.LastOpened || replayContextMenu || replayElevated);
                copiedItem.ContextData = item;

                if (Settings.HistoryStyle == HistoryStyle.LastOpened || replayContextMenu || replayElevated)
                {
                    copiedItem.AsyncAction = async c =>
                    {
                        // Unknown future replay modes and destructive actions take the safer query-only path.
                        if (ShouldBlockDirectHistoryReplay(item))
                        {
                            ResultHelper.NavigateToHistoryQuery(item);
                            return false;
                        }

                        if (item.Provenance?.FromContextMenu == true)
                        {
                            var replay = await ResultHelper.TryExecuteContextMenuAsync(item, c);
                            if (replay == null)
                            {
                                ResultHelper.NavigateToHistoryQuery(item);
                                return false;
                            }

                            return replay.Value;
                        }

                        // Use original history item to reflect correct result because properties like subtitle have been modified in copiedItem
                        var reflectResult = await ResultHelper.PopulateResultsAsync(item);
                        if (reflectResult != null)
                        {
                            // Re-validate the live plugin result in case it became Destructive or ShowQuery since recording.
                            if (reflectResult.HistoryAction != null
                                && (reflectResult.HistoryAction.Kind == HistoryActionKind.Destructive
                                    || reflectResult.HistoryAction.ReplayMode != HistoryReplayMode.Execute))
                            {
                                ResultHelper.NavigateToHistoryQuery(item);
                                return false;
                            }

                            // Since some actions may need to hide the Flow window to execute
                            // So let us populate the results of them
                            return await reflectResult.ExecuteAsync(HistoryReplay.CreateActionContext(item, c));
                        }

                        // If we cannot get the result, fallback to re-query
                        ResultHelper.NavigateToHistoryQuery(item);
                        return false;
                    };
                }

                results.Add(copiedItem);
            }

            // Result lists are ranked by Score; lock in the prepared order and skip selection-count boosts.
            HistoryResultSorter.AssignDisplayRanking(results);
            return new List<Result>(results);
        }

        /// <summary>
        /// Refreshes the last-opened history storage by migrating legacy entries and
        /// updating stored icon paths to their resolved (absolute) locations.
        /// </summary>
        /// <remarks>
        /// Calls <see cref="History.UpdateIcoPathAbsolute"/> to refresh absolute icon
        /// paths on the migrated/saved history entries by updating each item's
        /// <c>PluginDirectory</c> (which in turn resolves <c>IcoPathAbsolute</c>).
        ///
        /// Important:
        /// - Plugins must be initialized (their metadata and <c>PluginDirectory</c> set)
        ///   before calling this method; otherwise icon resolution cannot be performed.
        /// </remarks>
        internal void RefreshLastOpenedHistoryResults()
        {
            _history.PopulateHistoryFromLegacyHistory();

            _history.UpdateIcoPathAbsolute();
        }

        private async Task QueryResultsAsync(bool searchDelay, bool isReQuery = false, bool reSelect = true)
        {
            _updateSource?.Cancel();

            App.API.LogDebug(ClassName, $"Start query with text: <{QueryText}>");

            var query = await ConstructQueryAsync(QueryText, Settings.CustomShortcuts, Settings.BuiltinShortcuts);

            if (query == null) // shortcut expanded
            {
                ClearResults();
                return;
            }

            App.API.LogDebug(ClassName, $"Start query with ActionKeyword <{query.ActionKeyword}> and TrimmedQuery <{query.TrimmedQuery}>");

            var currentIsHomeQuery = query.IsHomeQuery;
            var currentIsDialogJump = _isDialogJump;

            // Do not show home page for Dialog Jump window
            if (currentIsHomeQuery && currentIsDialogJump)
            {
                ClearResults();
                return;
            }

            // Create a Guid for this update session so that we can filter out in progress checking
            var updateGuid = Guid.NewGuid();
            Query programFilterQuery = null;
            string routeKey = null;
            const string explorerPluginId = "572be03c74c642baae319fc283e561a8";
            const string programPluginId = "791FC278BA414111B8D1886DFE447410";

            try
            {
                _updateSource?.Dispose();

                var currentUpdateSource = new CancellationTokenSource();
                _updateSource = currentUpdateSource;
                var currentCancellationToken = _updateSource.Token;
                _updateToken = currentCancellationToken;

                ProgressBarVisibility = Visibility.Hidden;

                _progressQueryDict.TryAdd(updateGuid, query);
                _updateQuery = query;

                // Switch to ThreadPool thread
                await TaskScheduler.Default;

                if (currentCancellationToken.IsCancellationRequested) return;

                // Update the query's IsReQuery property to true if this is a re-query
                query.IsReQuery = isReQuery;

                ICollection<PluginPair> plugins = Array.Empty<PluginPair>();

                if (currentIsHomeQuery)
                {
                    if (Settings.ShowHomePage)
                    {
                        plugins = PluginManager.ValidPluginsForHomeQuery();
                    }

                    PluginIconPath = null;
                    PluginIconSource = null;
                    SearchIconVisibility = Visibility.Visible;
                }
                else
                {
                    plugins = PluginManager.ValidPluginsForQuery(query, currentIsDialogJump);

                    if (!currentIsDialogJump &&
                        string.IsNullOrEmpty(query.ActionKeyword) &&
                        QueryFilterSyntax.AnalyzeQueryFilters(
                            query.TrimmedQuery,
                            out var hasExplorerFilters,
                            out var isExecutableOnlyExtensionFilter,
                            out var strippedQuery) &&
                        hasExplorerFilters)
                    {
                        var explorerPlugin = plugins.FirstOrDefault(p =>
                            string.Equals(p.Metadata.ID, explorerPluginId, StringComparison.OrdinalIgnoreCase) &&
                            !p.Metadata.Disabled);

                        if (explorerPlugin is not null)
                        {
                            if (isExecutableOnlyExtensionFilter && !string.IsNullOrWhiteSpace(strippedQuery))
                            {
                                var programPlugin = plugins.FirstOrDefault(p =>
                                    string.Equals(p.Metadata.ID, programPluginId, StringComparison.OrdinalIgnoreCase) &&
                                    !p.Metadata.Disabled);

                                if (programPlugin is not null)
                                {
                                    programFilterQuery = QueryBuilder.Build(
                                        strippedQuery,
                                        strippedQuery.Trim(),
                                        new Dictionary<string, List<PluginPair>>());
                                    programFilterQuery.IsReQuery = query.IsReQuery;
                                    plugins = [explorerPlugin, programPlugin];
                                }
                                else
                                {
                                    plugins = [explorerPlugin];
                                }
                            }
                            else
                            {
                                plugins = [explorerPlugin];
                            }
                        }
                    }

                    routeKey = ResultClearPolicy.RouteOf(plugins);

                    if (plugins.Count == 1)
                    {
                        var iconPath = plugins.Single().Metadata.IcoPath;
                        PluginIconPath = iconPath;
                        SearchIconVisibility = Visibility.Hidden;
                        _ = LoadPluginIconAsync(iconPath, currentCancellationToken);
                    }
                    else
                    {
                        PluginIconPath = null;
                        PluginIconSource = null;
                        SearchIconVisibility = Visibility.Visible;
                    }
                }

                async Task LoadPluginIconAsync(string iconPath, CancellationToken token)
                {
                    var icon = await App.API.LoadImageAsync(iconPath);
                    if (!token.IsCancellationRequested && PluginIconPath == iconPath)
                    {
                        PluginIconSource = icon;
                    }
                }

                App.API.LogDebug(ClassName, $"Valid <{plugins.Count}> plugins: {string.Join(" ", plugins.Select(x => $"<{x.Metadata.Name}>"))}");

                // Do not wait for performance improvement
                /*if (string.IsNullOrEmpty(query.ActionKeyword))
                {
                    // Wait 15 millisecond for query change in global query
                    // if query changes, return so that it won't be calculated
                    await Task.Delay(15, currentCancellationToken);
                    if (currentCancellationToken.IsCancellationRequested) return;
                }*/

                _ = Task.Delay(200, currentCancellationToken).ContinueWith(_ =>
                {
                    // start the progress bar if query takes more than 200 ms and this is the current running query and it didn't finish yet
                    if (_progressQueryDict.TryGetValue(updateGuid, out var progressQuery) &&
                        progressQuery.OriginalQuery == query.OriginalQuery)
                    {
                        ProgressBarVisibility = Visibility.Visible;
                    }
                },
                currentCancellationToken,
                TaskContinuationOptions.NotOnCanceled,
                TaskScheduler.Default);

                // plugins are ICollection, meaning LINQ will get the Count and preallocate Array

                Task[] tasks;
                if (currentIsHomeQuery)
                {
                    if (ShouldClearExistingResultsForNonQuery(plugins))
                    {
                        // there are no update tasks and so we can directly return
                        ClearResults();
                        return;
                    }

                    tasks = plugins.Select(plugin => plugin.Metadata.HomeDisabled switch
                    {
                        false => QueryTaskAsync(plugin, currentCancellationToken),
                        true => Task.CompletedTask
                    }).ToArray();

                    // Query history results for home page firstly so it will be put on top of the results
                    if (Settings.ShowHistoryResultsForHomePage)
                    {
                        QueryHistoryTask(currentCancellationToken);
                    }
                }
                else
                {
                    _isQueryInFlight = true;
                    _hasCompletedQueryForCurrentText = false;
                    NotifyUiStatusChanged();
                    tasks = plugins.Select(plugin => plugin.Metadata.Disabled switch
                    {
                        false => QueryTaskAsync(plugin, currentCancellationToken),
                        true => Task.CompletedTask
                    }).ToArray();
                }

                try
                {
                    // Check the code, WhenAll will translate all type of IEnumerable or Collection to Array, so make an array at first
                    await Task.WhenAll(tasks);
                }
                catch (OperationCanceledException)
                {
                    // nothing to do here
                }

                if (currentCancellationToken.IsCancellationRequested) return;

                // this should happen once after all queries are done so progress bar should continue
                // until the end of all querying
                _progressQueryDict.Remove(updateGuid, out _);

                if (!currentCancellationToken.IsCancellationRequested)
                {
                    // update to hidden if this is still the current query
                    ProgressBarVisibility = Visibility.Hidden;
                    _isQueryInFlight = false;
                    if (!currentIsHomeQuery && Results.Results.Count == 0)
                    {
                        await Task.Delay(50, currentCancellationToken);
                    }
                    if (!currentCancellationToken.IsCancellationRequested)
                    {
                        _hasCompletedQueryForCurrentText = !currentIsHomeQuery;
                        NotifyUiStatusChanged();
                    }
                }
            }
            finally
            {
                // this ensures the query is removed from the progress tracking dictionary when this query is canceled or completes
                _progressQueryDict.Remove(updateGuid, out _);
                if (_progressQueryDict.IsEmpty)
                {
                    _isQueryInFlight = false;
                }
            }

            // Local function
            void ClearResults()
            {
                App.API.LogDebug(ClassName, $"Clear query results");

                // Hide and clear results again because running query may show and add some results
                Results.Visibility = Visibility.Collapsed;
                Results.Clear();

                // Reset plugin icon
                PluginIconPath = null;
                PluginIconSource = null;
                SearchIconVisibility = Visibility.Visible;

                // Hide progress bar again because running query may set this to visible
                ProgressBarVisibility = Visibility.Hidden;
            }

            async Task QueryTaskAsync(PluginPair plugin, CancellationToken token)
            {
                App.API.LogDebug(ClassName, $"Wait for querying plugin <{plugin.Metadata.Name}>");

                if (searchDelay && !currentIsHomeQuery) // Do not delay for home query
                {
                    var searchDelayTime = plugin.Metadata.SearchDelayTime ?? Settings.SearchDelayTime;

                    await Task.Delay(searchDelayTime, token);

                    if (token.IsCancellationRequested) return;
                }

                // Since it is wrapped within a ThreadPool Thread, the synchronous context is null
                // Task.Yield will force it to run in ThreadPool, so a plugin whose query starts with
                // synchronous work (e.g. Everything IPC) cannot block the other plugins from starting.
                await Task.Yield();

                var pluginQuery = programFilterQuery is not null &&
                    string.Equals(plugin.Metadata.ID, programPluginId, StringComparison.OrdinalIgnoreCase)
                    ? programFilterQuery
                    : query;

                IReadOnlyList<Result> results = currentIsDialogJump ?
                    await PluginManager.QueryDialogJumpForPluginAsync(plugin, pluginQuery, token) :
                        currentIsHomeQuery ?
                            await PluginManager.QueryHomeForPluginAsync(plugin, pluginQuery, token) :
                            await PluginManager.QueryForPluginAsync(plugin, pluginQuery, token);

                if (token.IsCancellationRequested) return;

                IReadOnlyList<Result> resultsCopy;
                if (results == null)
                {
                    resultsCopy = currentIsDialogJump ? _emptyDialogJumpResult : _emptyResult;
                }
                else
                {
                    // make a copy of results to avoid possible issue that FL changes some properties of the records, like score, etc.
                    resultsCopy = DeepCloneResults(results, currentIsDialogJump, token);
                }

                foreach (var result in resultsCopy)
                {
                    if (string.IsNullOrEmpty(result.BadgeIcoPath))
                    {
                        result.BadgeIcoPath = plugin.Metadata.IcoPath;
                    }
                }

                if (token.IsCancellationRequested) return;

                App.API.LogDebug(ClassName, $"Update results for plugin <{plugin.Metadata.Name}>");

                if (!_resultsUpdateChannelWriter.TryWrite(new ResultsForUpdate(resultsCopy, plugin.Metadata, query,
                    token, reSelect, RouteKey: routeKey)))
                {
                    App.API.LogError(ClassName, "Unable to add item to Result Update Queue");
                }
            }

            void QueryHistoryTask(CancellationToken token)
            {
                // Select last history results
                var results = GetHistoryItems(
                    _history.GetLastOpenedHistoryItemsSnapshot(),
                    Settings.MaxHistoryResultsToShowForHomePage,
                    Settings.HistorySortOrderForHomePage);

                if (token.IsCancellationRequested) return;

                App.API.LogDebug(ClassName, $"Update results for history");

                if (!_resultsUpdateChannelWriter.TryWrite(new ResultsForUpdate(results, _historyMetadata, query,
                    token, reSelect)))
                {
                    App.API.LogError(ClassName, "Unable to add item to Result Update Queue");
                }
            }
        }

        private async Task<Query> ConstructQueryAsync(string queryText, IEnumerable<CustomShortcutModel> customShortcuts,
            IEnumerable<BaseBuiltinShortcutModel> builtInShortcuts)
        {
            if (string.IsNullOrWhiteSpace(queryText))
            {
                return QueryBuilder.Build(string.Empty, string.Empty, PluginManager.GetNonGlobalPlugins());
            }

            var queryBuilder = new StringBuilder(queryText);
            var queryBuilderTmp = new StringBuilder(queryText);

            // Sorting order is important here, the reason is for matching longest shortcut by default
            foreach (var shortcut in customShortcuts.OrderByDescending(x => x.Key.Length))
            {
                if (queryBuilder.Equals(shortcut.Key))
                {
                    queryBuilder.Replace(shortcut.Key, shortcut.Expand());
                }

                queryBuilder.Replace('@' + shortcut.Key, shortcut.Expand());
            }

            // Applying builtin shortcuts
            await BuildQueryAsync(builtInShortcuts, queryBuilder, queryBuilderTmp);

            return QueryBuilder.Build(queryText, queryBuilder.ToString().Trim(), PluginManager.GetNonGlobalPlugins());
        }

        private async Task BuildQueryAsync(IEnumerable<BaseBuiltinShortcutModel> builtInShortcuts,
            StringBuilder queryBuilder, StringBuilder queryBuilderTmp)
        {
            var customExpanded = queryBuilder.ToString();

            var queryChanged = false;

            foreach (var shortcut in builtInShortcuts)
            {
                try
                {
                    if (customExpanded.Contains(shortcut.Key))
                    {
                        string expansion;
                        if (shortcut is BuiltinShortcutModel syncShortcut)
                        {
                            expansion = syncShortcut.Expand();
                        }
                        else if (shortcut is AsyncBuiltinShortcutModel asyncShortcut)
                        {
                            expansion = await asyncShortcut.ExpandAsync();
                        }
                        else
                        {
                            continue;
                        }
                        queryBuilder.Replace(shortcut.Key, expansion);
                        queryBuilderTmp.Replace(shortcut.Key, expansion);
                        queryChanged = true;
                    }
                }
                catch (Exception e)
                {
                    App.API.LogException(ClassName, $"Error when expanding shortcut {shortcut.Key}", e);
                }
            }

            // Show expanded builtin shortcuts
            if (queryChanged)
            {
                // Use private field to avoid infinite recursion
                _queryText = queryBuilderTmp.ToString();
                // When executing OnPropertyChanged, QueryTextBox_TextChanged1 and Query will be called
                // So we need to ignore it so that we will not call Query again
                _ignoredQueryText = _queryText;
                OnPropertyChanged(nameof(QueryText));
            }
        }

        /// <summary>
        /// Determines whether the existing search results should be cleared based on the current query and the previous query type.
        /// This is used to indicate to QueryTaskAsync or QueryHistoryTask whether to clear results. If both QueryTaskAsync and QueryHistoryTask
        /// are not called then use ShouldClearExistingResultsForNonQuery instead.
        /// This method needed because of the design that treats plugins with action keywords and global action keywords separately. Results are gathered
        /// either from plugins with matching action keywords or global action keyword, but not both. So when the current results are from plugins
        /// with a matching action keyword and a new result set comes from a new query with the global action keyword, the existing results need to be cleared,
        /// and vice versa. The same applies to home page query results.
        /// 
        /// There is no need to clear results from global action keyword if a new set of results comes along that is also from global action keywords.
        /// This is because the removal of obsolete results is handled in ResultsViewModel.NewResults(ICollection<ResultsForUpdate>).
        /// </summary>
        /// <param name="query">The current query.</param>
        /// <param name="currentIsHomeQuery">A flag indicating if the current query is a home query.</param>
        /// <returns>True if the existing results should be cleared, false otherwise.</returns>
        private bool ShouldClearExistingResultsForQuery(Query query, bool currentIsHomeQuery, string routeKey)
        {
            // Home query, action keyword and plugin route changes all mean that some old results
            // would never be replaced by a new batch, so they have to be cleared.
            var shouldClear = ResultClearPolicy.ShouldClear(
                _previousIsHomeQuery,
                currentIsHomeQuery,
                _lastQuery?.ActionKeyword,
                query?.ActionKeyword,
                _lastRouteKey,
                routeKey);

            if (shouldClear)
            {
                App.API.LogDebug(ClassName, $"Existing results should be cleared for query");
            }

            return shouldClear;
        }

        /// <summary>
        /// Determines whether existing results should be cleared for non-query calls.
        /// A non-query call is where QueryTaskAsync and QueryHistoryTask methods are both not called.
        /// QueryTaskAsync and QueryHistoryTask both handle result updating (clearing if required) so directly calling
        /// Results.Clear() is not required. However when both are not called, we need to directly clear results and this
        /// method determines on the condition when clear results should happen.
        /// </summary>
        /// <param name="plugins">The collection of plugins to check.</param>
        /// <returns>True if existing results should be cleared, false otherwise.</returns>
        private bool ShouldClearExistingResultsForNonQuery(ICollection<PluginPair> plugins)
        {
            if (!Settings.ShowHistoryResultsForHomePage && (plugins.Count == 0 || plugins.All(x => x.Metadata.HomeDisabled == true)))
            {
                App.API.LogDebug(ClassName, $"Existing results should be cleared for non-query");
                return true;
            }

            return false;
        }

        private Result ContextMenuTopMost(Result result)
        {
            Result menu;
            if (_topMostRecord.IsTopMost(result))
            {
                menu = new Result
                {
                    Title = Localize.cancelTopMostInThisQuery(),
                    IcoPath = "Images\\down.png",
                    PluginDirectory = Constant.ProgramDirectory,
                    Action = _ =>
                    {
                        _topMostRecord.Remove(result);
                        App.API.ShowMsg(Localize.success());
                        App.API.ReQuery();
                        return false;
                    },
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\uE74B"),
                    OriginQuery = result.OriginQuery
                };
            }
            else
            {
                menu = new Result
                {
                    Title = Localize.setAsTopMostInThisQuery(),
                    IcoPath = "Images\\up.png",
                    PluginDirectory = Constant.ProgramDirectory,
                    Action = _ =>
                    {
                        _topMostRecord.AddOrUpdate(result);
                        App.API.ShowMsg(Localize.success());
                        App.API.ReQuery();
                        return false;
                    },
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\uE74A"),
                    OriginQuery = result.OriginQuery
                };
            }

            return menu;
        }

        private static Result ContextMenuPluginSettings(Result result)
        {
            var id = result.PluginID;
            var metadata = PluginManager.GetPluginForId(id).Metadata;

            var menu = new Result
            {
                Title = Localize.pluginSettingsWindowTitle(metadata.Name),
                IcoPath = Constant.SettingsIcon,
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\uE713"),
                PluginDirectory = Constant.ProgramDirectory,
                Action = _ =>
                {
                    return App.API.OpenPluginSettingsWindow(id);
                },
                OriginQuery = result.OriginQuery
            };
            return menu;
        }

        private static Result ContextMenuPluginInfo(Result result)
        {
            var id = result.PluginID;
            var metadata = PluginManager.GetPluginForId(id).Metadata;
            var translator = App.API;

            var author = Localize.author();
            var website = Localize.website();
            var version = Localize.version();
            var plugin = Localize.plugin();
            var title = $"{plugin}: {metadata.Name}";
            var icon = metadata.IcoPath;
            var subtitle = $"{author} {metadata.Author}";

            var menu = new Result
            {
                Title = title,
                IcoPath = icon,
                SubTitle = subtitle,
                PluginDirectory = metadata.PluginDirectory,
                Action = _ =>
                {
                    App.API.OpenUrl(metadata.Website);
                    return true;
                },
                OriginQuery = result.OriginQuery
            };
            return menu;
        }

        internal bool QueryResultsSelected()
        {
            var selected = SelectedResults == Results;
            return selected;
        }

        private bool ContextMenuSelected()
        {
            var selected = SelectedResults == ContextMenu;
            return selected;
        }

        internal bool HistorySelected()
        {
            var selected = SelectedResults == History;
            return selected;
        }

        internal bool CanRemoveSelectedHistoryItem(bool isCaretAtEnd = true)
        {
            if (SelectedResults?.SelectedItem?.Result is not LastOpenedHistoryResult)
                return false;

            if (QueryResultsSelected())
                return string.IsNullOrEmpty(QueryText);

            if (HistorySelected())
                return string.IsNullOrEmpty(QueryText) || isCaretAtEnd;

            return false;
        }

        internal bool ResultsSelected(ResultsViewModel results)
        {
            var selected = SelectedResults == results;
            return selected;
        }

        #endregion

        #region Hotkey

        public void ToggleFlowLauncher()
        {
            if (!MainWindowVisibilityStatus)
            {
                Show();
            }
            else
            {
                Hide();
            }
        }

        /// <summary>
        /// Checks if Flow Launcher should ignore any hotkeys
        /// </summary>
        public bool ShouldIgnoreHotkeys()
        {
            return Settings.IgnoreHotkeysOnFullscreen && Win32Helper.IsForegroundWindowFullscreen() || GameModeStatus;
        }

        #endregion

        #region Dialog Jump

        public nint DialogWindowHandle { get; private set; } = nint.Zero;

        private bool _isDialogJump = false;

        private bool _previousMainWindowVisibilityStatus;

        private CancellationTokenSource _dialogJumpSource;

        public void InitializeVisibilityStatus(bool visibilityStatus)
        {
            _previousMainWindowVisibilityStatus = visibilityStatus;
        }

        public bool IsDialogJumpWindowUnderDialog()
        {
            return _isDialogJump && DialogJump.DialogJumpWindowPosition == DialogJumpWindowPositions.UnderDialog;
        }

        public async Task SetupDialogJumpAsync(nint handle)
        {
            if (handle == nint.Zero) return;

            // Only set flag & reset window once for one file dialog
            var dialogWindowHandleChanged = false;
            if (DialogWindowHandle != handle)
            {
                DialogWindowHandle = handle;
                _previousMainWindowVisibilityStatus = MainWindowVisibilityStatus;
                _isDialogJump = true;

                dialogWindowHandleChanged = true;

                // If don't give a time, Positioning will be weird
                await Task.Delay(300);
            }

            // If handle is cleared, which means the dialog is closed, clear Dialog Jump state
            if (DialogWindowHandle == nint.Zero)
            {
                _isDialogJump = false;
                return;
            }

            // Initialize Dialog Jump window
            if (MainWindowVisibilityStatus)
            {
                if (dialogWindowHandleChanged)
                {
                    // Only update the position
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        (Application.Current?.MainWindow as MainWindow)?.UpdatePosition();
                    });

                    _ = ResetWindowAsync();
                }
            }
            else
            {
                if (DialogJump.DialogJumpWindowPosition == DialogJumpWindowPositions.UnderDialog)
                {
                    // We wait for window to be reset before showing it because if window has results,
                    // showing it before resetting will cause flickering when results are clearing
                    if (dialogWindowHandleChanged)
                    {
                        await ResetWindowAsync();
                    }

                    Show();
                }
                else
                {
                    if (dialogWindowHandleChanged)
                    {
                        _ = ResetWindowAsync();
                    }
                }
            }

            if (DialogJump.DialogJumpWindowPosition == DialogJumpWindowPositions.UnderDialog)
            {
                // Cancel and dispose the previous Dialog Jump task
                _dialogJumpSource?.Cancel();
                _dialogJumpSource?.Dispose();

                // Create a new cancellation token source
                var source = new CancellationTokenSource();
                _dialogJumpSource = source;
                var token = source.Token;

                _ = Task.Run(() =>
                {
                    try
                    {
                        // Check task cancellation
                        if (token.IsCancellationRequested) return;

                        // Check dialog handle
                        if (DialogWindowHandle == nint.Zero) return;

                        // Wait 150ms to check if Dialog Jump window gets the focus
                        var timeOut = !SpinWait.SpinUntil(() => !Win32Helper.IsForegroundWindow(DialogWindowHandle), 150);
                        if (timeOut) return;

                        // Bring focus back to the dialog
                        Win32Helper.SetForegroundWindow(DialogWindowHandle);
                    }
                    catch (Exception e)
                    {
                        App.API?.LogError(ClassName, $"Failed to focus on dialog window: {e}");
                    }
                });
            }
        }

#pragma warning disable VSTHRD100 // Avoid async void methods

        public async void ResetDialogJump()
        {
            // Cache original dialog window handle
            var dialogWindowHandle = DialogWindowHandle;

            // Reset the Dialog Jump state
            DialogWindowHandle = nint.Zero;
            _isDialogJump = false;

            // If dialog window handle is not set, we should not reset the main window visibility
            if (dialogWindowHandle == nint.Zero) return;

            if (_previousMainWindowVisibilityStatus != MainWindowVisibilityStatus)
            {
                // We wait for window to be reset before showing it because if window has results,
                // showing it before resetting will cause flickering when results are clearing
                await ResetWindowAsync();

                // Show or hide to change visibility
                if (_previousMainWindowVisibilityStatus)
                {
                    Show();
                }
                else
                {
                    Hide(false);
                }
            }
            else
            {
                if (_previousMainWindowVisibilityStatus)
                {
                    // Only update the position
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        (Application.Current?.MainWindow as MainWindow)?.UpdatePosition();
                    });

                    _ = ResetWindowAsync();
                }
                else
                {
                    _ = ResetWindowAsync();
                }
            }
        }

#pragma warning restore VSTHRD100 // Avoid async void methods

        public void HideDialogJump()
        {
            if (DialogWindowHandle != nint.Zero)
            {
                if (DialogJump.DialogJumpWindowPosition == DialogJumpWindowPositions.UnderDialog)
                {
                    // Warning: Main window is already in foreground
                    // This is because if you click popup menus in other applications to hide Dialog Jump window,
                    // they can steal focus before showing main window
                    if (MainWindowVisibilityStatus)
                    {
                        Hide();
                    }
                }
            }
        }

        // Reset index & preview & selected results & query text
        private async Task ResetWindowAsync()
        {
            lastHistoryIndex = 1;

            if (ExternalPreviewVisible)
            {
                await CloseExternalPreviewAsync();
            }

            if (!QueryResultsSelected())
            {
                SelectedResults = Results;
            }

            await ChangeQueryTextAsync(string.Empty, true);
        }

        #endregion

        #region Public Methods

#pragma warning disable VSTHRD100 // Avoid async void methods

        public void Show()
        {
            // When application is exiting, we should not show the main window
            if (!BypassLoadingOrExitingCheck && App.LoadingOrExiting) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                try
                {
                    dispatcher.Invoke(Show, DispatcherPriority.Render);
                }
                catch (OperationCanceledException)
                {
                    // Dispatcher is shutting down
                }
                catch (InvalidOperationException)
                {
                    // Dispatcher is unavailable during shutdown
                }
                return;
            }

            var transitioningFromHidden = !_isWindowVisibleForIme;
            _isWindowVisibleForIme = true;

            Interlocked.Increment(ref _visibilityVersion);

            // When application is exiting, the Application.Current will be null
            if (Application.Current?.MainWindow is MainWindow mainWindow)
            {
                // 📌 Remove DWM Cloak (Make the window visible normally)
                Win32Helper.DWMSetCloakForWindow(mainWindow, false);

                // Set clock and search icon opacity
                var opacity = (Settings.UseAnimation && !_isDialogJump) ? 0.0 : 1.0;
                ClockPanelOpacity = opacity;
                SearchIconOpacity = opacity;

                // Set clock and search icon visibility
                ClockPanelVisibility = string.IsNullOrEmpty(QueryText) ? Visibility.Visible : Visibility.Collapsed;
                if (PluginIconSource != null)
                {
                    SearchIconOpacity = 0.0;
                }
                else
                {
                    SearchIconVisibility = Visibility.Visible;
                }
            }

            // Switch keyboard layout on the UI Dispatcher thread only when transitioning from hidden to shown,
            // before MainWindowVisibilityStatus triggers Focus() and schedules consumption.
            if (transitioningFromHidden && StartWithEnglishMode)
            {
                ApplyEnglishImeOnActivation = true;
                Win32Helper.SwitchToEnglishKeyboardLayout(true);
            }

            // Update WPF properties
            MainWindowVisibility = Visibility.Visible;
            MainWindowVisibilityStatus = true;
            UpdateClockAndDateText();
            if (_clockWakeSignal is { CurrentCount: 0 } signal)
            {
                try
                {
                    signal.Release();
                }
                catch (SemaphoreFullException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
            VisibilityChanged?.Invoke(this, new VisibilityChangedEventArgs { IsVisible = true });

            // Show the taskbar if the setting is enabled
            if (Settings.ShowTaskbarWhenInvoked && !_taskbarShownByFlow)
            {
                Win32Helper.ShowTaskbar();
                _taskbarShownByFlow = true;
            }
        }

        public async void Hide(bool reset = true)
        {
            try
            {
                await HideAsync(reset);
            }
            catch (Exception e)
            {
                App.API?.LogError(ClassName, $"Failed to hide main window: {e}");
            }
        }

        internal async Task HideAsync(bool reset = true)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                await (await dispatcher.InvokeAsync(() => HideAsync(reset))).ConfigureAwait(false);
                return;
            }

            var hideVersion = Interlocked.Increment(ref _visibilityVersion);

            // Cloak the window first so it disappears on frame 0 before any reset/re-query work runs.
            // When application is exiting, Application.Current will be null.
            Application.Current?.Dispatcher.Invoke(() =>
            {
                if (Application.Current?.MainWindow is MainWindow mainWindow)
                {
                    // Set clock and search icon opacity
                    var opacity = (Settings.UseAnimation && !_isDialogJump) ? 0.0 : 1.0;
                    ClockPanelOpacity = opacity;
                    SearchIconOpacity = opacity;

                    // Set clock and search icon visibility
                    ClockPanelVisibility = Visibility.Hidden;
                    SearchIconVisibility = Visibility.Hidden;

                    // 📌 Apply DWM Cloak (Completely hide the window)
                    Win32Helper.DWMSetCloakForWindow(mainWindow, true);
                }
            }, DispatcherPriority.Render);

            // Flip logical visibility status immediately once cloaked so ToggleFlowLauncher()
            // never requires two presses while async reset/delay completes.
            _isWindowVisibleForIme = false;
            ApplyEnglishImeOnActivation = false;
            MainWindowVisibilityStatus = false;
            VisibilityChanged?.Invoke(this, new VisibilityChangedEventArgs { IsVisible = false });
            if (Volatile.Read(ref _visibilityVersion) != hideVersion)
                return;

            // Switch keyboard layout
            if (StartWithEnglishMode)
            {
                Win32Helper.RestorePreviousKeyboardLayout();
            }

            // Hide the taskbar if the setting is enabled
            if (_taskbarShownByFlow)
            {
                Win32Helper.HideTaskbar();
                _taskbarShownByFlow = false;
            }

            if (reset && ExternalPreviewVisible)
            {
                await CloseExternalPreviewAsync();
                if (Volatile.Read(ref _visibilityVersion) != hideVersion)
                    return;
            }

            if (reset)
            {
                if (Volatile.Read(ref _visibilityVersion) != hideVersion)
                    return;

                lastHistoryIndex = 1;

                BackToQueryResults();

                switch (Settings.LastQueryMode)
                {
                    case LastQueryMode.Empty:
                        // Re-query even when the box is already empty so a history click
                        // that did not change the query still rebuilds newest-first order.
                        await ChangeQueryTextAsync(string.Empty, true);
                        break;
                    case LastQueryMode.Preserved:
                    case LastQueryMode.Selected:
                        LastQuerySelected = Settings.LastQueryMode == LastQueryMode.Preserved;
                        break;
                    case LastQueryMode.ActionKeywordPreserved:
                    case LastQueryMode.ActionKeywordSelected:
                        var newQuery = _lastQuery.ActionKeyword;

                        if (!string.IsNullOrEmpty(newQuery))
                            newQuery += " ";
                        await ChangeQueryTextAsync(newQuery);

                        if (Settings.LastQueryMode == LastQueryMode.ActionKeywordSelected)
                            LastQuerySelected = false;
                        break;
                }

                if (Volatile.Read(ref _visibilityVersion) != hideVersion)
                    return;
            }

            // Delay for a while to make sure clock will not flicker
            if (Application.Current?.MainWindow != null || !ReferenceEquals(HideDelayAsync, DefaultHideDelayAsync))
            {
                await HideDelayAsync(TimeSpan.FromMilliseconds(50));
            }

            if (Volatile.Read(ref _visibilityVersion) != hideVersion)
                return;

            MainWindowVisibility = Visibility.Hidden;
        }

#pragma warning restore VSTHRD100 // Avoid async void methods

        private void ScheduleHistorySave()
        {
            if (_historyItemsStorage == null || _disposed)
                return;

            if (_historySaveLock == null)
            {
                _historyItemsStorage.Save();
                return;
            }

            CancellationToken token;
            lock (_historySaveLock)
            {
                _historyDirty = true;
                _historySaveCts?.Cancel();
                _historySaveCts?.Dispose();
                var cts = new CancellationTokenSource();
                _historySaveCts = cts;
                token = cts.Token;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                        return;

                    bool shouldSave;
                    lock (_historySaveLock)
                    {
                        shouldSave = _historyDirty && !token.IsCancellationRequested;
                        if (shouldSave)
                            _historyDirty = false;
                    }

                    if (shouldSave)
                    {
                        _historyItemsStorage.Save();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Debounced by a newer save or flushed synchronously
                }
                catch (Exception e)
                {
                    App.API?.LogError(ClassName, $"Failed to save history asynchronously: {e}");
                }
            }, CancellationToken.None);
        }

        /// <summary>
        /// Save history, user selected records and top most records
        /// </summary>
        public void Save()
        {
            if (_historySaveLock != null)
            {
                lock (_historySaveLock)
                {
                    _historySaveCts?.Cancel();
                    _historySaveCts?.Dispose();
                    _historySaveCts = null;
                    _historyDirty = false;
                }
            }
            _historyItemsStorage.Save();
            _userSelectedRecordStorage.Save();
            _topMostRecord.Save();
        }

        internal static bool ShouldBlockDirectHistoryReplay(LastOpenedHistoryResult item)
        {
            if (item?.Provenance != null
                && (item.Provenance.ReplayMode != HistoryReplayMode.Execute
                    || item.Provenance.ActionKind == HistoryActionKind.Destructive))
            {
                return true;
            }

            if (string.Equals(item?.PluginID, ShellPluginId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(item?.Provenance?.ActionId, "shell.copy", StringComparison.Ordinal))
            {
                return true;
            }

            if (item?.Provenance?.FromContextMenu == true
                && (item.Provenance.ActionId?.StartsWith("explorer.native-context-menu:", StringComparison.Ordinal) == true
                    || item.Provenance.ActionId?.StartsWith(ContextMenuHistory.ActionIdPrefix, StringComparison.Ordinal) == true))
            {
                return true;
            }

            return false;
        }

        internal static (ICollection<ResultsForUpdate> ActiveUpdates, CancellationToken Token) PrepareResultBatch(
            ICollection<ResultsForUpdate> resultsForUpdates)
        {
            if (resultsForUpdates == null || resultsForUpdates.Count == 0)
                return ([], CancellationToken.None);

            var cancelledCount = 0;
            CancellationToken firstCancelledToken = default;
            CancellationToken uniqueActiveToken = CancellationToken.None;
            var hasMultipleDistinctActiveTokens = false;

            foreach (var update in resultsForUpdates)
            {
                if (update.Token.IsCancellationRequested)
                {
                    if (cancelledCount == 0)
                        firstCancelledToken = update.Token;
                    cancelledCount++;
                    continue;
                }

                if (update.Token.CanBeCanceled)
                {
                    if (!uniqueActiveToken.CanBeCanceled)
                    {
                        uniqueActiveToken = update.Token;
                    }
                    else if (uniqueActiveToken != update.Token)
                    {
                        hasMultipleDistinctActiveTokens = true;
                    }
                }
            }

            var batchToken = hasMultipleDistinctActiveTokens ? CancellationToken.None : uniqueActiveToken;

            if (cancelledCount == 0)
                return (resultsForUpdates, batchToken);

            if (cancelledCount == resultsForUpdates.Count)
                return ([], firstCancelledToken);

            var active = new List<ResultsForUpdate>(resultsForUpdates.Count - cancelledCount);
            foreach (var update in resultsForUpdates)
            {
                if (!update.Token.IsCancellationRequested)
                    active.Add(update);
            }

            return (active, batchToken);
        }

        /// <summary>
        /// To avoid deadlock, this method should not be called from main thread
        /// </summary>
        public void UpdateResultView(ICollection<ResultsForUpdate> resultsForUpdates)
        {
            if (!resultsForUpdates.Any())
                return;

            var reSelect = resultsForUpdates.First().ReSelectFirstResult;
            var (batchUpdates, token) = PrepareResultBatch(resultsForUpdates);
            if (token.IsCancellationRequested)
            {
                Results.AddResults(batchUpdates, token, reSelect);
                return;
            }

            resultsForUpdates = batchUpdates;

            foreach (var metaResults in resultsForUpdates)
            {
                foreach (var result in metaResults.Results)
                {
                    var deviationIndex = _topMostRecord.GetTopMostIndex(result);
                    if (deviationIndex != -1)
                    {
                        // Adjust the score based on the result's position in the top-most list.
                        // A lower deviationIndex (closer to the top) results in a higher score.
                        result.Score = Result.MaxScore - deviationIndex;
                    }
                    else
                    {
                        var priorityScore = metaResults.Metadata.Priority * 150;
                        if (result.AddSelectedCount)
                        {
                            if ((long)result.Score + _userSelectedRecord.GetSelectedCount(result) + priorityScore > Result.MaxScore)
                            {
                                result.Score = Result.MaxScore;
                            }
                            else
                            {
                                result.Score += _userSelectedRecord.GetSelectedCount(result) + priorityScore;
                            }
                        }
                        else
                        {
                            if ((long)result.Score + priorityScore > Result.MaxScore)
                            {
                                result.Score = Result.MaxScore;
                            }
                            else
                            {
                                result.Score += priorityScore;
                            }
                        }
                    }
                }
            }

            Results.AddResults(resultsForUpdates, token, reSelect);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "<Pending>")]
        public void FocusQueryTextBox()
        {
            // When application is exiting, the Application.Current will be null
            Application.Current?.Dispatcher.Invoke(() =>
            {
                // When application is exiting, the Application.Current will be null
                if (Application.Current?.MainWindow is MainWindow window)
                {
                    window.QueryTextBox.Focus();
                    Keyboard.Focus(window.QueryTextBox);
                }
            });
        }

        #endregion

        #region IDisposable

        private bool _disposed = false;

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    ResetContextMenuSession();
                    Settings.PropertyChanged -= HandleSettingsPropertyChanged;
                    Results.PropertyChanged -= HandleResultsPropertyChanged;
                    History.PropertyChanged -= HandleHistoryPropertyChanged;
                    ContextMenu.PropertyChanged -= HandleContextMenuPropertyChanged;
                    Results.Results.CollectionChanged -= HandleResultsCollectionChanged;
                    History.Results.CollectionChanged -= HandleResultsCollectionChanged;
                    ContextMenu.Results.CollectionChanged -= HandleResultsCollectionChanged;
                    Results.BatchUpdateCompleted -= NotifyUiStatusChanged;
                    History.BatchUpdateCompleted -= NotifyUiStatusChanged;
                    ContextMenu.BatchUpdateCompleted -= NotifyUiStatusChanged;
                    Results.Dispose();
                    History.Dispose();
                    ContextMenu.Dispose();
                    QueryFilters?.Dispose();
                    if (_historySaveLock != null)
                    {
                        bool flushDirty;
                        lock (_historySaveLock)
                        {
                            _historySaveCts?.Cancel();
                            _historySaveCts?.Dispose();
                            _historySaveCts = null;
                            flushDirty = _historyDirty;
                            _historyDirty = false;
                        }

                        if (flushDirty)
                        {
                            _historyItemsStorage?.Save();
                        }
                    }
                    _clockCts?.Cancel();
                    _clockCts?.Dispose();
                    _clockTimer?.Dispose();
                    _clockWakeSignal?.Dispose();
                    _updateSource?.Dispose();
                    _dialogJumpSource?.Dispose();
                    _resultsUpdateChannelWriter?.Complete();
                    if (_resultsViewUpdateTask?.IsCompleted == true)
                    {
                        _resultsViewUpdateTask.Dispose();
                    }
                    ThemeManager.Current.ActualApplicationThemeChanged -= ThemeManager_ActualApplicationThemeChanged;
                    _disposed = true;
                }
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        #endregion
    }
}
