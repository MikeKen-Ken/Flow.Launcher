using System;
using System.IO;
using System.Linq;
using Flow.Launcher.Plugin;
using Flow.Launcher.Storage;

namespace Flow.Launcher.History;

/// <summary>
/// Reconstructs plugin queries and validates semantic matches for history replay.
/// </summary>
public static class HistoryReplay
{
    public static Query BuildQuery(LastOpenedHistoryResult item, PluginMetadata metadata)
    {
        var provenance = item.Provenance;
        if (provenance == null)
        {
            return null;
        }

        var searchText = provenance.SearchText ?? string.Empty;
        var actionKeyword = ResolveCurrentActionKeyword(provenance, metadata);
        var queryText = BuildQueryText(actionKeyword, searchText);
        var searchTerms = searchText
            .Split(Query.TermSeparator, StringSplitOptions.RemoveEmptyEntries);

        return new Query
        {
            OriginalQuery = queryText,
            TrimmedQuery = queryText,
            ActionKeyword = actionKeyword,
            Search = searchText,
            SearchTerms = searchTerms,
            IsHomeQuery = string.IsNullOrEmpty(queryText)
        };
    }

    public static string BuildQueryText(LastOpenedHistoryResult item, PluginMetadata metadata)
    {
        if (item.Provenance == null)
        {
            return item.Query;
        }

        return BuildQueryText(
            ResolveCurrentActionKeyword(item.Provenance, metadata),
            item.Provenance.SearchText);
    }

    private const string ShellPluginId = "D409510CD0D2481F853690A07E6DC426";
    private const string ProgramPluginId = "791FC278BA414111B8D1886DFE447410";
    private const string ExplorerPluginId = "572be03c74c642baae319fc283e561a8";

    public static bool IsSemanticMatch(LastOpenedHistoryResult item, Result result)
    {
        var actionId = item.Provenance?.ActionId;
        return string.IsNullOrEmpty(actionId)
            || string.Equals(actionId, result.HistoryAction?.Id, StringComparison.Ordinal);
    }

    public static ActionContext CreateActionContext(LastOpenedHistoryResult item, ActionContext original)
    {
        if (item?.Provenance?.RunAsAdministrator == true)
        {
            return new ActionContext
            {
                SpecialKeyState = new SpecialKeyState
                {
                    CtrlPressed = true,
                    ShiftPressed = true
                }
            };
        }

        return original ?? new ActionContext();
    }

    internal static bool IsElevatedShortcut(
        Result result,
        SpecialKeyState specialKeyState,
        Func<string, bool> fileExists = null)
    {
        if (result == null || result is LastOpenedHistoryResult)
            return false;

        if (specialKeyState is not { CtrlPressed: true, ShiftPressed: true, AltPressed: false, WinPressed: false })
            return false;

        if (string.Equals(result.PluginID, ShellPluginId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(result.PluginID, ProgramPluginId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.Equals(result.PluginID, ExplorerPluginId, StringComparison.OrdinalIgnoreCase))
            return false;

        // Explorer uses Ctrl+Shift+Enter on folders to open the folder itself, not to elevate.
        var exists = fileExists ?? File.Exists;
        if (!string.IsNullOrEmpty(result.CopyText) && Path.IsPathRooted(result.CopyText) && exists(result.CopyText))
            return true;

        if (!string.IsNullOrEmpty(result.SubTitle)
            && Path.IsPathRooted(result.SubTitle)
            && !string.IsNullOrEmpty(result.Title)
            && !result.Title.Contains(Path.DirectorySeparatorChar)
            && !result.Title.Contains(Path.AltDirectorySeparatorChar))
        {
            return exists(Path.Combine(result.SubTitle, result.Title));
        }

        return false;
    }

    private static string ResolveCurrentActionKeyword(HistoryProvenance provenance, PluginMetadata metadata)
    {
        if (string.IsNullOrEmpty(provenance.ActionKeyword))
        {
            return string.Empty;
        }

        var savedKeyword = metadata?.ActionKeywords?
            .FirstOrDefault(keyword => string.Equals(
                keyword,
                provenance.ActionKeyword,
                StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(savedKeyword)
            && savedKeyword != Query.GlobalPluginWildcardSign)
        {
            return savedKeyword;
        }

        if (!string.IsNullOrEmpty(metadata?.ActionKeyword)
            && metadata.ActionKeyword != Query.GlobalPluginWildcardSign)
        {
            return metadata.ActionKeyword;
        }

        return metadata?.ActionKeywords?
            .FirstOrDefault(keyword => !string.IsNullOrEmpty(keyword)
                && keyword != Query.GlobalPluginWildcardSign)
            ?? string.Empty;
    }

    private static string BuildQueryText(string actionKeyword, string searchText)
    {
        if (string.IsNullOrEmpty(actionKeyword))
        {
            return searchText ?? string.Empty;
        }

        if (string.IsNullOrEmpty(searchText))
        {
            return actionKeyword;
        }

        return $"{actionKeyword}{Query.TermSeparator}{searchText}";
    }
}
