using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Plugin.Explorer.Exceptions;
using Flow.Launcher.Plugin.Explorer.Search.DirectoryInfo;
using Flow.Launcher.Plugin.Explorer.Search.Everything;
using Flow.Launcher.Plugin.Explorer.Search.QuickAccessLinks;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using Flow.Launcher.Plugin.SharedCommands;
using static Flow.Launcher.Plugin.Explorer.Settings;
using Path = System.IO.Path;

namespace Flow.Launcher.Plugin.Explorer.Search
{
    public class SearchManager
    {
        internal PluginInitContext Context;

        internal Settings Settings;

        private readonly Dictionary<ActionKeyword, ResultType[]> _allowedTypesByActionKeyword = new()
        {
            { ActionKeyword.FileSearchActionKeyword, [ResultType.File] },
            { ActionKeyword.FolderSearchActionKeyword, [ResultType.Folder, ResultType.Volume] },
            { ActionKeyword.SearchActionKeyword, [ResultType.File, ResultType.Folder, ResultType.Volume] },
        };


        public SearchManager(Settings settings, PluginInitContext context)
        {
            Context = context;
            Settings = settings;
        }

        /// <summary>
        /// Note: A path that ends with "\" and one that doesn't will not be regarded as equal.
        /// </summary>
        public class PathEqualityComparator : IEqualityComparer<Result>
        {
            private static PathEqualityComparator instance;
            public static PathEqualityComparator Instance => instance ??= new PathEqualityComparator();

            public bool Equals(Result x, Result y)
            {
                return x.Title.Equals(y.Title, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.SubTitle, y.SubTitle, StringComparison.OrdinalIgnoreCase);
            }

            public int GetHashCode(Result obj)
            {
                return HashCode.Combine(obj.Title.ToLowerInvariant(), obj.SubTitle?.ToLowerInvariant() ?? "");
            }
        }

        /// <summary>
        /// Results for the different types of searches as follows: 
        /// 1. Search, only include results from:
        ///   - Files
        ///   - Folders
        ///   - Quick Access Links
        ///   - Path navigation
        /// 2. File Content Search, only include results from:
        ///   - File contents from index search engines i.e. Windows Index, Everything (may not be available due its beta version)
        /// 3. Path Search, only include results from:
        ///   - Path navigation
        /// 4. Quick Access Links, only include results from:
        ///   - Full list of Quick Access Links if query is empty
        ///   - Matched Quick Access Links if query is not empty
        ///   - Quick Access Links that are matched on path, e.g. query "window" for results that contain 'window' in the path (even if not in the title),
        ///     i.e. result with path c:\windows\system32
        /// 5. Folder Search, only include results from:
        ///   - Folders
        ///   - Quick Access Links
        /// 6. File Search, only include results from:
        ///   - Files
        ///   - Quick Access Links
        /// </summary>
        internal async Task<List<Result>> SearchAsync(Query query, CancellationToken token)
        {
            var results = new HashSet<Result>(PathEqualityComparator.Instance);

            var keyword = query.ActionKeyword.Length == 0 ? Query.GlobalPluginWildcardSign : query.ActionKeyword;

            // No action keyword matched - plugin should not handle this query, return empty results.
            var activeActionKeywords = Settings.GetActiveActionKeywords(keyword);
            if (activeActionKeywords.Count == 0)
            {
                return [.. results];
            }

            var precisionQuery = SearchPrecisionQuery.Parse(query.Search);
            var searchText = precisionQuery.ProviderSearch;
            var queryIsEmpty = string.IsNullOrEmpty(searchText);
            if (queryIsEmpty && activeActionKeywords.ContainsKey(ActionKeyword.QuickAccessActionKeyword))
            {
                return QuickAccess.AccessLinkListAll(query, Settings.QuickAccessLinks);
            }

            if (queryIsEmpty)
            {
                return [.. results];
            }

            var isPathSearch = searchText.IsLocationPathString()
                || EnvironmentVariables.IsEnvironmentVariableSearch(searchText)
                || EnvironmentVariables.HasEnvironmentVar(searchText);

            IAsyncEnumerable<SearchResult> searchResults;

            string engineName;

            switch (isPathSearch)
            {
                case true
                    when CanUsePathSearchByActionKeywords(activeActionKeywords):
                    results.UnionWith(await PathSearchAsync(query, searchText, precisionQuery, token).ConfigureAwait(false));
                    return [.. results];

                case false
                    // Intentionally require enabling of Everything's content search due to its slowness
                    when activeActionKeywords.ContainsKey(ActionKeyword.FileContentSearchActionKeyword):
                    if (Settings.ContentIndexProvider is EverythingSearchManager && !Settings.EnableEverythingContentSearch)
                        return EverythingContentSearchResult(query);

                    if (Settings.ContentIndexProvider is WindowsIndex.WindowsIndexSearchManager windowsIndexContentManager)
                    {
                        searchResults = windowsIndexContentManager.ContentSearchAsync(precisionQuery, token);
                    }
                    else if (Settings.ContentIndexProvider is EverythingSearchManager)
                    {
                        searchResults = Settings.ContentIndexProvider.ContentSearchAsync("", searchText, token);
                    }
                    else
                    {
                        var contentSearch = precisionQuery.HasStructuredFilters
                            ? precisionQuery.WindowsIndexSearch
                            : searchText;
                        searchResults = Settings.ContentIndexProvider.ContentSearchAsync("", contentSearch, token);
                    }
                    engineName = Enum.GetName(Settings.ContentSearchEngine);
                    break;

                case true or false
                    when activeActionKeywords.ContainsKey(ActionKeyword.QuickAccessActionKeyword):
                    return QuickAccess.AccessLinkListMatched(query, Settings.QuickAccessLinks, precisionQuery);


                case false
                    when CanUseIndexSearchByActionKeywords(activeActionKeywords):
                    if (Settings.IndexProvider is EverythingSearchManager everythingManager)
                    {
                        var everythingSearch = precisionQuery.BuildEverythingSearch(out var pushedDownMatchMode, Settings.EverythingSearchFullPath);
                        var needsOversample = (precisionQuery.RequiresPostFilter && !pushedDownMatchMode)
                            || Settings.GetNormalizedExcludedFileTypes().Count > 0
                            || Settings.IndexSearchExcludedSubdirectoryPaths.Count > 0;
                        var maxCount = needsOversample
                            ? (int)Math.Clamp((long)Settings.MaxResult * 8, Settings.MaxResult, Math.Max(Settings.MaxResult, 1000))
                            : Settings.MaxResult;
                        searchResults = everythingManager.SearchAsync(
                            everythingSearch,
                            precisionQuery.CaseSensitive,
                            precisionQuery.Mode == NameMatchMode.WholeWord,
                            maxCount,
                            token);
                    }
                    else if (Settings.IndexProvider is WindowsIndex.WindowsIndexSearchManager windowsIndexManager)
                    {
                        searchResults = windowsIndexManager.SearchAsync(precisionQuery, token);
                    }
                    else
                    {
                        var providerSearch = precisionQuery.HasStructuredFilters
                            ? precisionQuery.WindowsIndexSearch
                            : searchText;
                        searchResults = Settings.IndexProvider.SearchAsync(providerSearch, token);
                    }
                    engineName = Enum.GetName(Settings.IndexSearchEngine);
                    break;
                default:
                    return [.. results];

            }


            var actions = activeActionKeywords.Keys.ToList();
            var actionsWithWhitelist = GetActionsWithWhitelist(actions);
            var enforceNonEverythingFilters = activeActionKeywords.ContainsKey(ActionKeyword.FileContentSearchActionKeyword)
                ? Settings.ContentIndexProvider is not EverythingSearchManager
                : Settings.IndexProvider is not EverythingSearchManager;
            //Merge Quick Access Link results for non-path searches.
            results.UnionWith(GetQuickAccessResultsFilteredByActionKeyword(query, actionsWithWhitelist, precisionQuery));
            try
            {
                await foreach (var search in searchResults.WithCancellation(token).ConfigureAwait(false))
                {
                    if (!SearchPrecisionMatcher.IsMatch(search, precisionQuery, enforceNonEverythingFilters))
                        continue;

                    if (search.Type == ResultType.File && IsExcludedFile(search))
                        continue;

                    if (IsResultTypeFilteredByActionKeyword(search.Type, actionsWithWhitelist))
                        continue;

                    if (Settings.IndexSearchExcludedSubdirectoryPaths.Any(
                        excludedPath => FilesFolders.PathContains(excludedPath.Path, search.FullPath, allowEqual: true)))
                        continue;

                    results.Add(ResultManager.CreateResult(query, search, precisionQuery.MatchText));

                    if (results.Count >= Settings.MaxResult)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                return [.. results];
            }
            catch (EngineNotAvailableException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new SearchException(engineName, e.Message, e);
            }

            return [.. results];
        }

        private List<Result> EverythingContentSearchResult(Query query)
        {
            return
            [
                new()
                {
                    Title = Localize.flowlauncher_plugin_everything_enable_content_search(),
                    SubTitle = Localize.flowlauncher_plugin_everything_enable_content_search_tips(),
                    IcoPath = "Images/index_error.png",
                    Action = c =>
                    {
                        Settings.EnableEverythingContentSearch = true;
                        Context.API.ChangeQuery(query.TrimmedQuery, true);
                        return false;
                    }
                }
            ];
        }

        private async Task<List<Result>> PathSearchAsync(
            Query query,
            string searchText,
            SearchPrecisionQuery precisionQuery,
            CancellationToken token = default)
        {
            var querySearch = searchText;

            var results = new HashSet<Result>(PathEqualityComparator.Instance);

            if (EnvironmentVariables.IsEnvironmentVariableSearch(querySearch))
                return EnvironmentVariables.GetEnvironmentStringPathSuggestions(querySearch, query, Context);

            // Query is a location path with a full environment variable, eg. %appdata%\somefolder\, c:\users\%USERNAME%\downloads
            var needToExpand = EnvironmentVariables.HasEnvironmentVar(querySearch);
            var path = needToExpand ? Environment.ExpandEnvironmentVariables(querySearch) : querySearch;

            // if user uses the unix directory separator, we need to convert it to windows directory separator
            path = path.Replace(Constants.UnixDirectorySeparator, Constants.DirectorySeparator);

            // Check that actual location exists, otherwise directory search will throw directory not found exception
            if (!FilesFolders.ReturnPreviousDirectoryIfIncompleteString(path).LocationExists())
                return [.. results];

            var useIndexSearch = Settings.IndexSearchEngine is Settings.IndexSearchEngineOption.WindowsIndex
                                 && UseWindowsIndexForDirectorySearch(path);

            var retrievedDirectoryPath = FilesFolders.ReturnPreviousDirectoryIfIncompleteString(path);

            results.Add(retrievedDirectoryPath.EndsWith(":\\")
                ? ResultManager.CreateDriveSpaceDisplayResult(retrievedDirectoryPath, query.ActionKeyword, useIndexSearch)
                : ResultManager.CreateOpenCurrentFolderResult(retrievedDirectoryPath, query.ActionKeyword, useIndexSearch));

            if (token.IsCancellationRequested)
                return [.. results];

            IAsyncEnumerable<SearchResult> directoryResult;

            var recursiveIndicatorIndex = path.IndexOfRecursiveScopeSeparator();

            if (recursiveIndicatorIndex > 0 && Settings.PathEnumerationEngine != Settings.PathEnumerationEngineOption.DirectEnumeration)
            {
                var scopePath = path[..recursiveIndicatorIndex].Trim();
                directoryResult = Settings.PathEnumerator is WindowsIndex.WindowsIndexSearchManager windowsIndexPathManager
                    ? windowsIndexPathManager.EnumerateAsync(scopePath, precisionQuery, true, token)
                    : Settings.PathEnumerator.EnumerateAsync(
                        scopePath,
                        path[(recursiveIndicatorIndex + 1)..],
                        true,
                        token);
            }
            else
            {
                directoryResult = ToAsyncEnumerable(DirectoryInfoSearch.TopLevelDirectorySearch(query, path, token), token);
            }

            if (token.IsCancellationRequested)
                return [.. results];

            try
            {
                await foreach (var directory in directoryResult.WithCancellation(token).ConfigureAwait(false))
                {
                    if (!SearchPrecisionMatcher.IsMatch(directory, precisionQuery, enforceTypeAndExtensions: true))
                        continue;

                    results.Add(ResultManager.CreateResult(query, directory, precisionQuery.MatchText));

                    if (results.Count >= Settings.MaxResult + 1)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                return [.. results];
            }
            catch (EngineNotAvailableException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new SearchException(Enum.GetName(Settings.PathEnumerationEngine), e.Message, e);
            }


            return [.. results];
        }

        public bool IsFileContentSearch(string actionKeyword) => actionKeyword == Settings.FileContentSearchActionKeyword;

        public static bool UseIndexSearch(string path)
        {
            if (Main.Settings.IndexSearchEngine is not IndexSearchEngineOption.WindowsIndex)
                return false;

            // Check if the path is using windows index search
            var pathToDirectory = FilesFolders.ReturnPreviousDirectoryIfIncompleteString(path);

            return !Main.Settings.IndexSearchExcludedSubdirectoryPaths.Any(
                       x => FilesFolders.ReturnPreviousDirectoryIfIncompleteString(pathToDirectory).StartsWith(x.Path, StringComparison.OrdinalIgnoreCase))
                   && WindowsIndex.WindowsIndex.PathIsIndexed(pathToDirectory);
        }

        private bool UseWindowsIndexForDirectorySearch(string locationPath)
        {
            var pathToDirectory = FilesFolders.ReturnPreviousDirectoryIfIncompleteString(locationPath);

            return !Settings.IndexSearchExcludedSubdirectoryPaths.Any(
                       x => FilesFolders.ReturnPreviousDirectoryIfIncompleteString(pathToDirectory).StartsWith(x.Path, StringComparison.OrdinalIgnoreCase))
                   && WindowsIndex.WindowsIndex.PathIsIndexed(pathToDirectory);
        }

        internal bool IsExcludedFile(SearchResult result)
        {
            if (string.IsNullOrEmpty(result.FullPath))
                return false;

            var excludedSet = Settings.GetNormalizedExcludedFileTypes();
            if (excludedSet.Count == 0)
                return false;

            var extSpan = Path.GetExtension(result.FullPath.AsSpan());
            if (!extSpan.IsEmpty && extSpan[0] == '.')
                extSpan = extSpan[1..];

            if (extSpan.IsEmpty)
                return false;

            return excludedSet.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan);
        }

        private List<Result> GetQuickAccessResultsFilteredByActionKeyword(Query query, List<ActionKeyword> actionsWithWhitelist, SearchPrecisionQuery precisionQuery)
        {
            var results = QuickAccess.AccessLinkListMatched(query, Settings.QuickAccessLinks, precisionQuery);
            if (results.Count == 0)
                return [];

            return results
                .Where(r => r.ContextData is SearchResult result
                       && !IsResultTypeFilteredByActionKeyword(result.Type, actionsWithWhitelist))
                .ToList();
        }

        private List<ActionKeyword> GetActionsWithWhitelist(List<ActionKeyword> actions)
        {
            if (actions == null || actions.Count == 0)
                return [];

            List<ActionKeyword> result = null;
            foreach (var action in actions)
            {
                if (_allowedTypesByActionKeyword.ContainsKey(action))
                {
                    result ??= new List<ActionKeyword>(actions.Count);
                    result.Add(action);
                }
            }
            return result ?? [];
        }

        private bool IsResultTypeFilteredByActionKeyword(ResultType type, List<ActionKeyword> actionsWithWhitelist)
        {
            if (actionsWithWhitelist.Count == 0) return false;

            // Check if ANY active keyword allows this type (union behavior)
            foreach (var action in actionsWithWhitelist)
            {
                if (_allowedTypesByActionKeyword.TryGetValue(action, out var allowedTypes))
                {
                    foreach (var allowed in allowedTypes)
                    {
                        if (allowed == type)
                            return false;
                    }
                }
            }

            return true;
        }

        private bool CanUseIndexSearchByActionKeywords(Dictionary<ActionKeyword, string> actions)
        {
            var keysToUseIndexSearch = new[]
            {
                ActionKeyword.FileSearchActionKeyword, ActionKeyword.FolderSearchActionKeyword,
                ActionKeyword.IndexSearchActionKeyword, ActionKeyword.SearchActionKeyword
            };

            return keysToUseIndexSearch.Any(actions.ContainsKey);
        }

        // Action keywords that supports patch search in results.
        private bool CanUsePathSearchByActionKeywords(Dictionary<ActionKeyword, string> actions)
        {
            var keysThatSupportPathSearch = new[]
            {
                ActionKeyword.PathSearchActionKeyword,
                ActionKeyword.SearchActionKeyword,
            };

            return keysThatSupportPathSearch.Any(actions.ContainsKey);

        }

#pragma warning disable CS1998 // Synchronous IEnumerable wrapper replacing System.Linq.Async
        private static async IAsyncEnumerable<SearchResult> ToAsyncEnumerable(
            IEnumerable<SearchResult> source,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            foreach (var item in source)
            {
                token.ThrowIfCancellationRequested();
                yield return item;
            }
        }
#pragma warning restore CS1998

    }
}

namespace Flow.Launcher.Plugin.Explorer.Search.WindowsIndex
{
    internal static class AsyncEnumerable
    {
        internal static IAsyncEnumerable<T> Empty<T>() => EmptyAsyncEnumerable<T>.Instance;

        private sealed class EmptyAsyncEnumerable<T> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
        {
            public static readonly EmptyAsyncEnumerable<T> Instance = new();
            public T Current => default!;
            public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
            public ValueTask<bool> MoveNextAsync() => new(false);
            public ValueTask DisposeAsync() => default;
        }
    }
}
