using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using Flow.Launcher.Plugin.ProcessKiller.ViewModels;
using Flow.Launcher.Plugin.ProcessKiller.Views;

namespace Flow.Launcher.Plugin.ProcessKiller
{
    public class Main : IAsyncPlugin, IPlugin, IPluginI18n, IContextMenu, ISettingProvider
    {
        internal static PluginInitContext Context { get; private set; }

        private Settings _settings;

        private readonly ProcessHelper processHelper = new();

        internal Func<int, string, long?, (bool Success, string Error)> KillProcessInvoker { get; set; } = DefaultKillProcess;

        private static (bool Success, string Error) DefaultKillProcess(int pid, string name, long? startTicks)
        {
            var ok = ProcessHelper.TryKill(pid, name, startTicks, out var error);
            return (ok, error);
        }

        private SettingsViewModel _viewModel;

        public Task InitAsync(PluginInitContext context)
        {
            Init(context);
            return Task.CompletedTask;
        }

        public void Init(PluginInitContext context)
        {
            Context = context;
            _settings = context.API.LoadSettingJsonStorage<Settings>();
            _viewModel = new SettingsViewModel(_settings);
        }

        public Task<List<Result>> QueryAsync(Query query, CancellationToken token)
        {
            if (token.IsCancellationRequested)
                return Task.FromCanceled<List<Result>>(token);

            return Task.Run(() => CreateResultsFromQuery(query, token), token);
        }

        public List<Result> Query(Query query)
        {
            return CreateResultsFromQuery(query, CancellationToken.None);
        }

        public string GetTranslatedPluginTitle()
        {
            return Localize.flowlauncher_plugin_processkiller_plugin_name();
        }

        public string GetTranslatedPluginDescription()
        {
            return Localize.flowlauncher_plugin_processkiller_plugin_description();
        }

        public List<Result> LoadContextMenus(Result result)
        {
            var menuOptions = new List<Result>();
            var processPath = result.SubTitle;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                return menuOptions;
            }

            // get all non-system processes whose file path matches that of the given result (processPath)
            var similarProcesses = processHelper.GetSimilarProcesses(processPath);

            if (similarProcesses.Count > 0)
            {
                menuOptions.Add(new Result
                {
                    Title = Localize.flowlauncher_plugin_processkiller_kill_instances(),
                    SubTitle = processPath,
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "process.kill-instances",
                        Label = Localize.flowlauncher_plugin_processkiller_kill_instances(),
                        Kind = HistoryActionKind.Destructive,
                        ReplayMode = HistoryReplayMode.ShowQuery
                    },
                    AsyncAction = async _ =>
                    {
                        var killedAll = await Task.Run(() => KillProcesses(similarProcesses));
                        Context?.API?.ReQuery();
                        return killedAll;
                    },
                    IcoPath = processPath
                });
            }

            return menuOptions;
        }

        private List<Result> CreateResultsFromQuery(Query query, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // Get all non-system processes
            var allProcessList = processHelper.GetMatchingProcesses();
            if (allProcessList.Count == 0)
            {
                return null;
            }

            token.ThrowIfCancellationRequested();
            // Filter processes based on search term
            var searchTerm = query.Search;
            var processlist = new List<ProcessResult>();
            var processWindowTitle =
                _settings.ShowWindowTitle || _settings.PutVisibleWindowProcessesTop ?
                processHelper.GetProcessesWithNonEmptyWindowTitleCached() :
                [];
            if (string.IsNullOrWhiteSpace(searchTerm))
            {
                foreach (var p in allProcessList)
                {
                    token.ThrowIfCancellationRequested();
                    var progressNameIdTitle = ProcessHelper.GetProcessNameIdTitle(p);

                    if (processWindowTitle.TryGetValue(p.Id, out var windowTitle))
                    {
                        // Add score to prioritize processes with visible windows
                        // Use window title for those processes if enabled
                        processlist.Add(new ProcessResult(
                            p,
                            _settings.PutVisibleWindowProcessesTop ? 200 : 0,
                            _settings.ShowWindowTitle ? windowTitle : progressNameIdTitle,
                            null,
                            progressNameIdTitle));
                    }
                    else
                    {
                        processlist.Add(new ProcessResult(
                            p,
                            0,
                            progressNameIdTitle,
                            null,
                            progressNameIdTitle));
                    }
                }
            }
            else
            {
                foreach (var p in allProcessList)
                {
                    token.ThrowIfCancellationRequested();
                    var progressNameIdTitle = ProcessHelper.GetProcessNameIdTitle(p);

                    if (processWindowTitle.TryGetValue(p.Id, out var windowTitle))
                    {
                        // Get max score from searching process name, window title and process id
                        var windowTitleMatch = Context.API.FuzzySearch(searchTerm, windowTitle);
                        var processNameIdMatch = Context.API.FuzzySearch(searchTerm, progressNameIdTitle);
                        var score = Math.Max(windowTitleMatch.Score, processNameIdMatch.Score);
                        if (score > 0)
                        {
                            // Add score to prioritize processes with visible windows
                            // Use window title for those processes
                            if (_settings.PutVisibleWindowProcessesTop)
                            {
                                score += 200;
                            }
                            processlist.Add(new ProcessResult(
                                p,
                                score,
                                _settings.ShowWindowTitle ? windowTitle : progressNameIdTitle,
                                score == windowTitleMatch.Score ? windowTitleMatch : null,
                                progressNameIdTitle));
                        }
                    }
                    else
                    {
                        var processNameIdMatch = Context.API.FuzzySearch(searchTerm, progressNameIdTitle);
                        var score = processNameIdMatch.Score;
                        if (score > 0)
                        {
                            processlist.Add(new ProcessResult(
                                p,
                                score,
                                progressNameIdTitle,
                                processNameIdMatch,
                                progressNameIdTitle));
                        }
                    }
                }
            }

            var results = new List<Result>();
            foreach (var pr in processlist)
            {
                var p = pr.Process;
                var path = p.Path;
                results.Add(new Result()
                {
                    IcoPath = path,
                    Title = pr.Title,
                    TitleToolTip = pr.Tooltip,
                    SubTitle = path,
                    TitleHighlightData = pr.TitleMatch?.MatchData,
                    Score = pr.Score,
                    ContextData = p.Name,
                    AutoCompleteText = $"{Context.CurrentPluginMetadata.ActionKeyword}{Plugin.Query.TermSeparator}{p.Name}",
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "process.kill-one",
                        Label = Localize.flowlauncher_plugin_processkiller_kill_process(),
                        Kind = HistoryActionKind.Destructive,
                        ReplayMode = HistoryReplayMode.ShowQuery
                    },
                    AsyncAction = async _ =>
                    {
                        var killed = await Task.Run(() => KillProcesses([p]));
                        // Re-query to refresh process list
                        Context?.API?.ReQuery();
                        return killed;
                    }
                });
            }

            // Order results by process name for processes without visible windows
            var sortedResults = results.OrderBy(x => x.Title).ToList();

            // When there are multiple results AND all of them are instances of the same executable
            // add a quick option to kill them all at the top of the results.
            var firstResult = sortedResults.FirstOrDefault(x => !string.IsNullOrEmpty(x.SubTitle));
            if (processlist.Count > 1 && !string.IsNullOrEmpty(searchTerm) && sortedResults.All(r => r.SubTitle == firstResult?.SubTitle))
            {
                sortedResults.Insert(0, new Result()
                {
                    IcoPath = firstResult?.IcoPath,
                    Title = Localize.flowlauncher_plugin_processkiller_kill_all(firstResult?.ContextData),
                    SubTitle = Localize.flowlauncher_plugin_processkiller_kill_all_count(processlist.Count),
                    Score = 200,
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "process.kill-all",
                        Label = Localize.flowlauncher_plugin_processkiller_kill_instances(),
                        Kind = HistoryActionKind.Destructive,
                        ReplayMode = HistoryReplayMode.ShowQuery
                    },
                    AsyncAction = async _ =>
                    {
                        var targets = processlist.Select(x => x.Process).ToList();
                        var killedAll = await Task.Run(() => KillProcesses(targets));
                        // Re-query to refresh process list
                        Context?.API?.ReQuery();
                        return killedAll;
                    }
                });
            }

            return sortedResults;
        }

        private bool KillProcesses(IEnumerable<ProcessSnapshot> targets)
        {
            string firstError = null;
            var failedCount = 0;

            try
            {
                var invoker = KillProcessInvoker;
                foreach (var target in targets)
                {
                    var (success, error) = invoker(target.Id, target.Name, target.StartTimeUtcTicks);
                    if (!success)
                    {
                        failedCount++;
                        firstError ??= $"{target.Name} ({target.Id}): {error}";
                    }
                }
            }
            catch (Exception e)
            {
                var api = Context?.API;
                api?.ShowMsgError(Localize.flowlauncher_plugin_processkiller_plugin_name(), e.Message);
                api?.LogError(nameof(Main), $"Failed to kill process: {e}");
                return false;
            }
            finally
            {
                processHelper.InvalidateCache();
            }

            if (failedCount > 0)
            {
                var message = failedCount == 1
                    ? firstError
                    : $"{firstError} (+{failedCount - 1})";
                Context?.API?.ShowMsgError(Localize.flowlauncher_plugin_processkiller_plugin_name(), message);
                return false;
            }

            return true;
        }

        public Control CreateSettingPanel()
        {
            return new SettingsControl(_viewModel);
        }
    }
}
