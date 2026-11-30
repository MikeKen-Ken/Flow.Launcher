using System.Linq;

namespace Flow.Launcher.SearchFilters;

/// <summary>
/// Value rules for the Everything <c>content:</c> filter. Reading file contents is slow, so the
/// filter is only offered when a folder or extension already narrows the candidate files.
/// </summary>
internal static class QueryFilterContentValue
{
    private const int DisplayLimit = 12;

    internal static bool TryNormalize(string input, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        // Everything has no escape for a quote inside a quoted term, so drop quotes entirely.
        var withoutQuotes = new string(input.Where(ch => ch != '"').ToArray());
        value = string.Join(' ', withoutQuotes.Split(' ', System.StringSplitOptions.RemoveEmptyEntries));
        return value.Length > 0;
    }

    internal static string FormatCommand(string value)
    {
        if (!TryNormalize(value, out var normalized))
        {
            return string.Empty;
        }

        return normalized.Contains(' ') ? $"content:\"{normalized}\"" : $"content:{normalized}";
    }

    internal static bool HasScope(QueryFilterSnapshot snapshot) =>
        snapshot.IsActive(QueryFilterId.Path) || snapshot.IsActive(QueryFilterId.Extension);

    internal static string ToDisplay(string value) =>
        value.Length <= DisplayLimit ? value : value[..DisplayLimit] + "…";
}
