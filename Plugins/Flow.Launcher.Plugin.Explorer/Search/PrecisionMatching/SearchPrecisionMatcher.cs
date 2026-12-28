using System;
using System.Collections.Generic;
using System.IO;

namespace Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;

internal static class SearchPrecisionMatcher
{
    internal static bool IsMatch(SearchResult result, SearchPrecisionQuery query, bool enforceTypeAndExtensions = false)
    {
        var fullPath = result.FullPath;
        if (string.IsNullOrEmpty(fullPath))
        {
            return !query.RequiresPostFilter && !enforceTypeAndExtensions;
        }

        var comparison = query.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        if (enforceTypeAndExtensions)
        {
            if (query.RequestedFilesOnly && result.Type != ResultType.File)
                return false;

            if (query.RequestedFoldersOnly && result.Type != ResultType.Folder)
                return false;

            if (query.Extensions.Count > 0)
            {
                var extSpan = GetExtensionWithoutDot(fullPath.AsSpan());
                if (!ContainsExtension(query.Extensions, extSpan, comparison))
                    return false;
            }
        }

        if (!query.RequiresPostFilter)
        {
            return true;
        }

        var trimmedPath = fullPath.AsSpan().TrimEnd([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        var candidate = Path.GetFileName(trimmedPath);
        var matchText = query.MatchText.AsSpan();

        if (query.CaseSensitive && query.Extensions.Count > 0)
        {
            var candidateExtension = GetExtensionWithoutDot(candidate);
            if (!ContainsExtension(query.Extensions, candidateExtension, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (query.Extensions.Count > 0 && !HasRequestedExtension(matchText, query.Extensions, comparison))
        {
            candidate = Path.GetFileNameWithoutExtension(candidate);
        }

        return query.Mode switch
        {
            NameMatchMode.Exact => candidate.Equals(matchText, comparison),
            NameMatchMode.Prefix => candidate.StartsWith(matchText, comparison),
            NameMatchMode.Suffix => candidate.EndsWith(matchText, comparison),
            NameMatchMode.WholeWord => ContainsWholeWord(candidate, matchText, comparison),
            _ => ContainsAllTerms(candidate, query.MatchTerms, comparison)
        };
    }

    private static ReadOnlySpan<char> GetExtensionWithoutDot(ReadOnlySpan<char> path)
    {
        var ext = Path.GetExtension(path);
        return !ext.IsEmpty && ext[0] == '.' ? ext[1..] : ext;
    }

    private static bool ContainsExtension(IReadOnlyList<string> extensions, ReadOnlySpan<char> candidateExt, StringComparison comparison)
    {
        for (var i = 0; i < extensions.Count; i++)
        {
            if (candidateExt.Equals(extensions[i].AsSpan(), comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRequestedExtension(ReadOnlySpan<char> value, IReadOnlyList<string> extensions, StringComparison comparison)
    {
        for (var i = 0; i < extensions.Count; i++)
        {
            var ext = extensions[i].AsSpan();
            if (value.Length > ext.Length
                && value[value.Length - ext.Length - 1] == '.'
                && value[(value.Length - ext.Length)..].Equals(ext, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAllTerms(ReadOnlySpan<char> candidate, IReadOnlyList<string> terms, StringComparison comparison)
    {
        for (var i = 0; i < terms.Count; i++)
        {
            if (candidate.IndexOf(terms[i].AsSpan(), comparison) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCjkChar(char c) =>
        (uint)(c - 0x4E00) <= (0x9FFF - 0x4E00) ||     // CJK Unified Ideographs
        (uint)(c - 0x3400) <= (0x4DBF - 0x3400) ||     // CJK Extension A
        (uint)(c - 0xF900) <= (0xFAFF - 0xF900) ||     // CJK Compatibility Ideographs
        (uint)(c - 0x3040) <= (0x30FF - 0x3040) ||     // Hiragana & Katakana
        (uint)(c - 0xAC00) <= (0xD7AF - 0xAC00);       // Hangul Syllables

    private static bool IsNonCjkWordChar(char c) => char.IsLetterOrDigit(c) && !IsCjkChar(c);

    private static bool ContainsWholeWord(ReadOnlySpan<char> candidate, ReadOnlySpan<char> matchText, StringComparison comparison)
    {
        if (matchText.IsEmpty)
        {
            return true;
        }

        var start = 0;
        while (start <= candidate.Length - matchText.Length)
        {
            var relativeMatch = candidate[start..].IndexOf(matchText, comparison);
            if (relativeMatch < 0)
            {
                return false;
            }

            var match = start + relativeMatch;
            var beforeIsWord = match > 0 && !IsCjkChar(matchText[0]) && IsNonCjkWordChar(candidate[match - 1]);
            var after = match + matchText.Length;
            var afterIsWord = after < candidate.Length && !IsCjkChar(matchText[^1]) && IsNonCjkWordChar(candidate[after]);
            if (!beforeIsWord && !afterIsWord)
            {
                return true;
            }

            start = match + 1;
        }

        return false;
    }
}
