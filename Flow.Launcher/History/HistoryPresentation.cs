using System.Globalization;
using Flow.Launcher.Plugin;
using Flow.Launcher.Storage;

namespace Flow.Launcher.History;

/// <summary>
/// Provides the complete presentation model for a recent-action history result.
/// </summary>
public sealed record HistoryPresentation(
    string PluginName,
    string ActionLabel,
    HistoryActionKind ActionKind,
    string Command,
    string ExecutedTime,
    string ExecutedTimeToolTip)
{
    public static HistoryPresentation From(LastOpenedHistoryResult result)
    {
        if (!result.UseProvenancePresentation)
        {
            return null;
        }

        var provenance = result.Provenance;
        var pluginName = provenance?.PluginName;
        if (string.IsNullOrWhiteSpace(pluginName))
        {
            pluginName = result.PluginID;
        }

        var actionLabel = provenance?.RunAsAdministrator == true
            ? Localize.RunAsAdminHotkey()
            : provenance?.ActionLabel ?? string.Empty;
        var actionKind = provenance?.ActionKind ?? HistoryActionKind.Unknown;
        if (provenance?.RunAsAdministrator == true && actionKind == HistoryActionKind.Unknown)
        {
            actionKind = HistoryActionKind.Execute;
        }

        return new HistoryPresentation(
            pluginName ?? string.Empty,
            actionLabel,
            actionKind,
            result.Query,
            result.ExecutedDateTime.ToString("g", CultureInfo.CurrentCulture),
            Localize.lastExecuteTime(result.ExecutedDateTime));
    }
}
