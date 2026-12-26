using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.History;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Plugin;
using Flow.Launcher.Storage;

namespace Flow.Launcher.Helper;

#nullable enable

public static class ResultHelper
{
    public static Task<Result?> PopulateResultsAsync(LastOpenedHistoryResult item)
    {
        return PopulateResultsAsync(item, matchAction: true);
    }

    internal static Task<Result?> PopulateResultsAsync(
        LastOpenedHistoryResult item,
        Func<string, PluginMetadata?> getPluginMetadata,
        Func<Query, CancellationToken, Task<List<Result>?>> queryPluginAsync,
        Func<string, bool>? pathExists = null)
    {
        return PopulateResultsAsync(item, matchAction: true, getPluginMetadata, queryPluginAsync, pathExists);
    }

    /// <summary>
    /// Re-runs a context-menu command saved in history.
    /// Returns null when the source result or the menu command can no longer be found.
    /// </summary>
    public static Task<bool?> TryExecuteContextMenuAsync(LastOpenedHistoryResult item, ActionContext context)
    {
        return TryExecuteContextMenuAsync(
            item,
            context,
            pluginId => PluginManager.GetPluginForId(pluginId)?.Metadata,
            (query, token) =>
            {
                var plugin = PluginManager.GetPluginForId(item.PluginID);
                return plugin == null
                    ? Task.FromResult<List<Result>?>(null)
                    : PluginManager.QueryForPluginAsync(plugin, query, token)!;
            },
            source => Win32Helper.StartSTATaskAsync(() => PluginManager.GetContextMenusForPlugin(source)));
    }

    internal static async Task<bool?> TryExecuteContextMenuAsync(
        LastOpenedHistoryResult item,
        ActionContext context,
        Func<string, PluginMetadata?> getPluginMetadata,
        Func<Query, CancellationToken, Task<List<Result>?>> queryPluginAsync,
        Func<Result, Task<List<Result>>> loadContextMenusAsync,
        Func<string, bool>? pathExists = null)
    {
        if (item.Provenance?.ActionKind == HistoryActionKind.Destructive)
            return null;

        if (item.Provenance != null && item.Provenance.ReplayMode != HistoryReplayMode.Execute)
            return null;

        var source = await PopulateResultsAsync(
            item,
            matchAction: false,
            getPluginMetadata,
            queryPluginAsync,
            pathExists).ConfigureAwait(false);
        if (source == null)
            return null;

        List<Result> menus;
        try
        {
            menus = await loadContextMenusAsync(source).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            App.API?.LogException(nameof(ResultHelper), "Failed to reload a context menu from history", e);
            return null;
        }

        var menu = ContextMenuHistory.FindMenuItem(menus, item.Provenance);
        if (menu == null)
            return null;

        if (item.Provenance?.ActionKind == HistoryActionKind.Destructive)
            return null;

        if (menu.HistoryAction?.Kind == HistoryActionKind.Destructive)
            return null;

        if (menu.HistoryAction != null && menu.HistoryAction.ReplayMode != HistoryReplayMode.Execute)
            return null;

        return await menu.ExecuteAsync(context).ConfigureAwait(false);
    }

    private static Task<Result?> PopulateResultsAsync(LastOpenedHistoryResult item, bool matchAction)
    {
        return PopulateResultsAsync(
            item,
            matchAction,
            pluginId => PluginManager.GetPluginForId(pluginId)?.Metadata,
            (query, token) =>
            {
                var plugin = PluginManager.GetPluginForId(item.PluginID);
                return plugin == null
                    ? Task.FromResult<List<Result>?>(null)
                    : PluginManager.QueryForPluginAsync(plugin, query, token)!;
            });
    }

    private static async Task<Result?> PopulateResultsAsync(
        LastOpenedHistoryResult item,
        bool matchAction,
        Func<string, PluginMetadata?> getPluginMetadata,
        Func<Query, CancellationToken, Task<List<Result>?>> queryPluginAsync,
        Func<string, bool>? pathExists = null)
    {
        var pluginMetadata = getPluginMetadata(item.PluginID);
        if (pluginMetadata == null) return null;

        var query = HistoryReplay.BuildQuery(item, pluginMetadata)
            ?? QueryBuilder.Build(item.Query, item.Query, PluginManager.GetNonGlobalPlugins());
        if (query == null) return null;

        try
        {
            var matched = await QueryAndMatchAsync(item, query, matchAction, queryPluginAsync).ConfigureAwait(false);
            if (matched != null)
                return matched;

            if (TryGetDirectPath(item, pathExists, out var fullPath))
            {
                var directQuery = BuildDirectPathQuery(pluginMetadata, fullPath);
                matched = await QueryAndMatchAsync(item, directQuery, matchAction, queryPluginAsync).ConfigureAwait(false);
                if (matched != null)
                    return matched;
            }

            return null;
        }
        catch (Exception e)
        {
            App.API?.LogException(nameof(ResultHelper), $"Failed to query results for {pluginMetadata.Name}", e);
            return null;
        }
    }

    private static async Task<Result?> QueryAndMatchAsync(
        LastOpenedHistoryResult item,
        Query query,
        bool matchAction,
        Func<Query, CancellationToken, Task<List<Result>?>> queryPluginAsync)
    {
        var freshResults = await queryPluginAsync(query, CancellationToken.None).ConfigureAwait(false);
        var candidates = freshResults?.AsEnumerable() ?? Enumerable.Empty<Result>();
        if (matchAction)
            candidates = candidates.Where(r => HistoryReplay.IsSemanticMatch(item, r));

        return FindMatchingCandidate(candidates, item);
    }

    internal static Result? FindMatchingCandidate(IEnumerable<Result> candidates, LastOpenedHistoryResult item)
    {
        var list = candidates as IList<Result> ?? candidates.ToList();
        if (list.Count == 0)
            return null;

        if (!string.IsNullOrEmpty(item.RecordKey))
        {
            var byRecordKey = list.FirstOrDefault(r => string.Equals(r.RecordKey, item.RecordKey, StringComparison.Ordinal))
                ?? list.FirstOrDefault(r => string.Equals(r.RecordKey, item.RecordKey, StringComparison.OrdinalIgnoreCase));
            if (byRecordKey != null)
                return byRecordKey;
        }

        return list.FirstOrDefault(r =>
                string.Equals(r.Title, item.Title, StringComparison.Ordinal)
                && string.Equals(r.SubTitle, item.SubTitle, StringComparison.Ordinal))
            ?? list.FirstOrDefault(r =>
                string.Equals(r.Title, item.Title, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.SubTitle, item.SubTitle, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetDirectPath(
        LastOpenedHistoryResult item,
        Func<string, bool>? pathExists,
        out string fullPath)
    {
        var exists = pathExists ?? (static p => File.Exists(p) || Directory.Exists(p));

        if (!string.IsNullOrEmpty(item.RecordKey)
            && Path.IsPathRooted(item.RecordKey)
            && exists(item.RecordKey))
        {
            fullPath = item.RecordKey;
            return true;
        }

        if (!string.IsNullOrEmpty(item.SubTitle)
            && Path.IsPathRooted(item.SubTitle)
            && !string.IsNullOrEmpty(item.Title)
            && !item.Title.Contains(Path.DirectorySeparatorChar)
            && !item.Title.Contains(Path.AltDirectorySeparatorChar))
        {
            var combined = Path.Combine(item.SubTitle, item.Title);
            if (exists(combined))
            {
                fullPath = combined;
                return true;
            }
        }

        fullPath = string.Empty;
        return false;
    }

    private static Query BuildDirectPathQuery(PluginMetadata metadata, string fullPath)
    {
        var actionKeyword = string.Empty;
        var supportsGlobal = string.IsNullOrEmpty(metadata.ActionKeyword)
            || metadata.ActionKeyword == Query.GlobalPluginWildcardSign
            || metadata.ActionKeywords?.Any(k => k == Query.GlobalPluginWildcardSign) == true;

        if (!supportsGlobal)
        {
            actionKeyword = metadata.ActionKeywords?
                .FirstOrDefault(k => !string.IsNullOrEmpty(k) && k != Query.GlobalPluginWildcardSign)
                ?? metadata.ActionKeyword
                ?? string.Empty;
        }

        var queryText = string.IsNullOrEmpty(actionKeyword)
            ? fullPath
            : $"{actionKeyword}{Query.TermSeparator}{fullPath}";

        return new Query
        {
            OriginalQuery = queryText,
            TrimmedQuery = queryText,
            ActionKeyword = actionKeyword,
            Search = fullPath,
            SearchTerms = [fullPath],
            IsHomeQuery = false
        };
    }

    public static void NavigateToHistoryQuery(LastOpenedHistoryResult item)
    {
        var plugin = PluginManager.GetPluginForId(item.PluginID);
        var queryText = plugin == null
            ? item.Query
            : HistoryReplay.BuildQueryText(item, plugin.Metadata);
        App.API.BackToQueryResults();
        App.API.ChangeQuery(queryText);
    }

    /// <summary>
    /// Right-click on a home-page or history-page entry restores its saved query text.
    /// Applies to both query history and last-opened history. Plugin results are left unchanged
    /// so their context menu still opens.
    /// </summary>
    /// <returns><c>true</c> when the result was a history entry and its text was applied.</returns>
    public static bool TryRestoreHistorySearch(Result? result)
    {
        if (result is not LastOpenedHistoryResult history || !string.IsNullOrEmpty(history.PluginID))
            return false;

        var queryText = !string.IsNullOrEmpty(history.Query)
            ? history.Query
            : history.SourceHistoryItem?.Query ?? string.Empty;

        var sourcePluginId = history.SourceHistoryItem?.PluginID;
        if (history.Provenance != null && !string.IsNullOrEmpty(sourcePluginId))
        {
            var plugin = PluginManager.GetPluginForId(sourcePluginId);
            if (plugin != null)
            {
                queryText = HistoryReplay.BuildQueryText(history, plugin.Metadata);
            }
        }

        App.API.BackToQueryResults();
        App.API.ChangeQuery(queryText);
        return true;
    }

    public static async Task<Result?> PopulateResultsAsync(string pluginId, string trimmedQuery, string title, string subTitle, string recordKey)
    {
        var plugin = PluginManager.GetPluginForId(pluginId);
        if (plugin == null) return null;
        var query = QueryBuilder.Build(trimmedQuery, trimmedQuery, PluginManager.GetNonGlobalPlugins());
        if (query == null) return null;
        try
        {
            var freshResults = await PluginManager.QueryForPluginAsync(plugin, query, CancellationToken.None);
            // Try to match by record key first if it is valid, otherwise fall back to title + subtitle match
            if (string.IsNullOrEmpty(recordKey))
            {
                return freshResults?.FirstOrDefault(r => r.Title == title && r.SubTitle == subTitle);
            }
            else
            {
                return freshResults?.FirstOrDefault(r => r.RecordKey == recordKey) ??
                    freshResults?.FirstOrDefault(r => r.Title == title && r.SubTitle == subTitle);
            }
        }
        catch (System.Exception e)
        {
            App.API.LogException(nameof(ResultHelper), $"Failed to query results for {plugin.Metadata.Name}", e);
            return null;
        }
    }
}
