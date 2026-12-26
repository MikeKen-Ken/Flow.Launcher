using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin.SharedModels;

namespace Flow.Launcher.Infrastructure
{
    public sealed class PreparedFuzzyQuery
    {
        internal static readonly PreparedFuzzyQuery Empty = new(
            rawQuery: string.Empty,
            trimmedQuery: string.Empty,
            normalizedQuery: string.Empty,
            querySubstrings: [],
            nonWhitespaceCharCount: 0,
            ignoreAccents: false,
            ignoreCase: true,
            cultureSnapshot: CultureInfo.InvariantCulture,
            shouldUsePinyinSnapshot: false,
            shouldTranslateTarget: false,
            usesDynamicAlphabet: false);

        internal PreparedFuzzyQuery(
            string rawQuery,
            string trimmedQuery,
            string normalizedQuery,
            string[] querySubstrings,
            int nonWhitespaceCharCount,
            bool ignoreAccents,
            bool ignoreCase,
            CultureInfo cultureSnapshot,
            bool shouldUsePinyinSnapshot,
            bool shouldTranslateTarget,
            bool usesDynamicAlphabet)
        {
            RawQuery = rawQuery;
            TrimmedQuery = trimmedQuery;
            NormalizedQuery = normalizedQuery;
            QuerySubstrings = querySubstrings;
            NonWhitespaceCharCount = nonWhitespaceCharCount;
            IgnoreAccents = ignoreAccents;
            IgnoreCase = ignoreCase;
            CultureSnapshot = cultureSnapshot;
            ShouldUsePinyinSnapshot = shouldUsePinyinSnapshot;
            ShouldTranslateTarget = shouldTranslateTarget;
            UsesDynamicAlphabet = usesDynamicAlphabet;
        }

        public string RawQuery { get; }
        public string TrimmedQuery { get; }
        public string NormalizedQuery { get; }
        internal string[] QuerySubstrings { get; }
        internal int NonWhitespaceCharCount { get; }
        public bool IgnoreAccents { get; }
        public bool IgnoreCase { get; }
        internal CultureInfo CultureSnapshot { get; }
        internal bool ShouldUsePinyinSnapshot { get; }
        internal bool ShouldTranslateTarget { get; }
        internal bool UsesDynamicAlphabet { get; }
        public bool IsEmpty => QuerySubstrings.Length == 0;
    }

    public class StringMatcher
    {
        private readonly MatchOption _defaultMatchOption = new();
        private readonly Settings _settings;
        public SearchPrecisionScore UserSettingSearchPrecision { get; set; }

        private readonly IAlphabet _alphabet;
        private volatile PreparedFuzzyQuery _lastPreparedQuery;

        public StringMatcher(IAlphabet alphabet, Settings settings)
        {
            _alphabet = alphabet;
            _settings = settings;
            UserSettingSearchPrecision = _settings.QuerySearchPrecision;
        }

        public static MatchResult FuzzySearch(string query, string stringToCompare)
        {
            return Ioc.Default.GetRequiredService<StringMatcher>().FuzzyMatch(query, stringToCompare);
        }

        public MatchResult FuzzyMatch(string query, string stringToCompare)
        {
            return FuzzyMatch(query, stringToCompare, _defaultMatchOption);
        }

        public PreparedFuzzyQuery PrepareQuery(string query, MatchOption opt = null)
        {
            if (string.IsNullOrEmpty(query))
                return PreparedFuzzyQuery.Empty;

            opt ??= _defaultMatchOption;
            var ignoreAccents = _settings.IgnoreAccents;
            var ignoreCase = opt.IgnoreCase;
            var shouldUsePinyin = _settings.ShouldUsePinyin;
            var culture = CultureInfo.CurrentCulture;

            if (_lastPreparedQuery is { } cached
                && string.Equals(cached.RawQuery, query, StringComparison.Ordinal)
                && cached.IgnoreAccents == ignoreAccents
                && cached.IgnoreCase == ignoreCase
                && cached.ShouldUsePinyinSnapshot == shouldUsePinyin
                && Equals(cached.CultureSnapshot, culture))
            {
                return cached;
            }

            var trimmed = query.Trim();
            if (string.IsNullOrEmpty(trimmed))
                return PreparedFuzzyQuery.Empty;

            var normalized = ignoreAccents
                ? DiacriticsNormalizer.Normalize(trimmed)
                : ignoreCase
                    ? trimmed.ToLower()
                    : trimmed;

            var substrings = normalized.Split([' '], StringSplitOptions.RemoveEmptyEntries);
            if (substrings.Length == 0)
                return PreparedFuzzyQuery.Empty;

            var nonWhitespaceCount = 0;
            for (var i = 0; i < trimmed.Length; i++)
            {
                if (!char.IsWhiteSpace(trimmed[i]))
                    nonWhitespaceCount++;
            }

            bool shouldTranslateTarget;
            bool usesDynamicAlphabet;
            if (_alphabet is PinyinAlphabet)
            {
                shouldTranslateTarget = shouldUsePinyin && !PinyinAlphabet.ContainsChinese(trimmed);
                usesDynamicAlphabet = false;
            }
            else
            {
                shouldTranslateTarget = false;
                usesDynamicAlphabet = _alphabet is not null;
            }

            var prepared = new PreparedFuzzyQuery(
                rawQuery: query,
                trimmedQuery: trimmed,
                normalizedQuery: normalized,
                querySubstrings: substrings,
                nonWhitespaceCharCount: nonWhitespaceCount,
                ignoreAccents: ignoreAccents,
                ignoreCase: ignoreCase,
                cultureSnapshot: culture,
                shouldUsePinyinSnapshot: shouldUsePinyin,
                shouldTranslateTarget: shouldTranslateTarget,
                usesDynamicAlphabet: usesDynamicAlphabet);

            _lastPreparedQuery = prepared;
            return prepared;
        }

        /// <summary>
        /// Current method has two parts, Acronym Match and Fuzzy Search:
        ///
        /// Acronym Match:
        /// Charater listed below will be considered as acronym
        /// 1. Character on index 0
        /// 2. Character appears after a space
        /// 3. Character that is UpperCase
        /// 4. Character that is number
        ///
        /// Acronym Match will succeed when all query characters match with acronyms in stringToCompare.
        /// Contiguous digit characters are considered as one acronym group -> e.g. vs19 for Visual Studio 2019 is
        /// considered 3 matched groups [v][s][19].
        /// If any of the characters in the query isn't matched with stringToCompare, Acronym Match will fail.
        /// Score will be calculated based the percentage of all query characters matched with total acronyms in stringToCompare.
        ///
        /// Fuzzy Search:
        /// Character matching + substring matching;
        /// 1. Query search string is split into substrings, separator is whitespace.
        /// 2. Check each query substring's characters against full compare string,
        /// 3. if a character in the substring is matched, loop back to verify the previous character.
        /// 4. If previous character also matches, and is the start of the substring, update list.
        /// 5. Once the previous character is verified, move on to the next character in the query substring.
        /// 6. Move onto the next substring's characters until all substrings are checked.
        /// 7. Consider success and move onto scoring if every char or substring without whitespaces matched
        /// </summary>
        public MatchResult FuzzyMatch(string query, string stringToCompare, MatchOption opt)
        {
            if (string.IsNullOrEmpty(stringToCompare) || string.IsNullOrEmpty(query))
                return new MatchResult(false, UserSettingSearchPrecision);

            var prepared = PrepareQuery(query, opt);
            return FuzzyMatch(prepared, stringToCompare);
        }

        public MatchResult FuzzyMatch(PreparedFuzzyQuery prepared, string stringToCompare)
        {
            if (string.IsNullOrEmpty(stringToCompare) || prepared is null || prepared.IsEmpty)
                return new MatchResult(false, UserSettingSearchPrecision);

            TranslationMapping translationMapping = null;
            var shouldTranslate = prepared.UsesDynamicAlphabet
                ? _alphabet.ShouldTranslate(prepared.TrimmedQuery)
                : prepared.ShouldTranslateTarget;
            if (shouldTranslate)
            {
                // We assume that if a query can be translated (containing characters of a language, like Chinese)
                // it actually means user doesn't want it to be translated to English letters.
                (stringToCompare, translationMapping) = _alphabet.Translate(stringToCompare);
            }

            var queryToCompare = prepared.NormalizedQuery;
            var querySubstrings = prepared.QuerySubstrings;
            var ignoreAccents = prepared.IgnoreAccents;
            var ignoreCase = prepared.IgnoreCase;

            int[] rentedAcronym = null;
            int[] rentedIndex = null;
            int[] rentedSpace = null;

            Span<int> acronymBuf = queryToCompare.Length <= 64
                ? stackalloc int[64]
                : (rentedAcronym = ArrayPool<int>.Shared.Rent(queryToCompare.Length));

            var maxIndexCount = Math.Max(prepared.NonWhitespaceCharCount, queryToCompare.Length);
            Span<int> indexBuf = maxIndexCount <= 128
                ? stackalloc int[128]
                : (rentedIndex = ArrayPool<int>.Shared.Rent(maxIndexCount));

            Span<int> spaceBuf = stackalloc int[64];

            try
            {
                var currentAcronymQueryIndex = 0;
                var acronymCount = 0;
                // Count of distinct acronym groups in the compare string.
                // Digit runs count as one group (e.g. "2019" is 1 group, not 4).
                var acronymsTotalCount = 0;
                var acronymsMatched = 0;

                var currentQuerySubstringIndex = 0;
                var currentQuerySubstring = querySubstrings[currentQuerySubstringIndex];
                var currentQuerySubstringCharacterIndex = 0;

                var firstMatchIndex = -1;
                var firstMatchIndexInWord = -1;
                var lastMatchIndex = 0;
                var allQuerySubstringsMatched = false;
                var matchFoundInPreviousLoop = false;
                var allSubstringsContainedInCompareString = true;

                var indexCount = 0;
                var spaceCount = 0;

                for (var compareStringIndex = 0; compareStringIndex < stringToCompare.Length; compareStringIndex++)
                {
                    // If acronyms matching successfully finished, this gets the remaining not matched acronyms for score calculation
                    if (currentAcronymQueryIndex >= queryToCompare.Length && acronymsMatched == queryToCompare.Length)
                    {
                        if (IsAcronymCount(stringToCompare, compareStringIndex))
                            acronymsTotalCount++;
                        continue;
                    }

                    if (currentAcronymQueryIndex >= queryToCompare.Length)
                        break;

                    var compareChar = stringToCompare[compareStringIndex];
                    if (ignoreAccents)
                    {
                        compareChar = DiacriticsNormalizer.NormalizeChar(compareChar);
                    }
                    else if (ignoreCase)
                    {
                        compareChar = char.ToLower(compareChar);
                    }

                    // To maintain a list of indices which correspond to spaces in the string to compare
                    // To populate the list only for the first query substring
                    if (compareChar == ' ' && currentQuerySubstringIndex == 0)
                    {
                        if (spaceCount == spaceBuf.Length)
                        {
                            var grown = ArrayPool<int>.Shared.Rent(spaceBuf.Length * 2);
                            spaceBuf[..spaceCount].CopyTo(grown);
                            if (rentedSpace != null)
                            {
                                ArrayPool<int>.Shared.Return(rentedSpace);
                            }

                            rentedSpace = grown;
                            spaceBuf = grown;
                        }

                        spaceBuf[spaceCount++] = compareStringIndex;
                    }

                    // Acronym Match
                    if (IsAcronym(stringToCompare, compareStringIndex)
                        && compareChar == queryToCompare[currentAcronymQueryIndex])
                    {
                        acronymBuf[acronymCount++] = compareStringIndex;
                        acronymsMatched++;
                        currentAcronymQueryIndex++;
                    }

                    if (IsAcronymCount(stringToCompare, compareStringIndex))
                        acronymsTotalCount++;

                    if (allQuerySubstringsMatched || compareChar != currentQuerySubstring[currentQuerySubstringCharacterIndex])
                    {
                        matchFoundInPreviousLoop = false;
                        continue;
                    }

                    if (firstMatchIndex < 0)
                    {
                        // first matched char will become the start of the compared string
                        firstMatchIndex = compareStringIndex;
                    }

                    if (currentQuerySubstringCharacterIndex == 0)
                    {
                        // first letter of current word
                        matchFoundInPreviousLoop = true;
                        firstMatchIndexInWord = compareStringIndex;
                    }
                    else if (!matchFoundInPreviousLoop)
                    {
                        // we want to verify that there is not a better match if this is not a full word
                        // in order to do so we need to verify all previous chars are part of the pattern
                        var startIndexToVerify = compareStringIndex - currentQuerySubstringCharacterIndex;

                        if (AllPreviousCharsMatched(startIndexToVerify, currentQuerySubstringCharacterIndex,
                                stringToCompare, currentQuerySubstring, ignoreAccents, ignoreCase))
                        {
                            matchFoundInPreviousLoop = true;

                            // if it's the beginning character of the first query substring that is matched then we need to update start index
                            firstMatchIndex = currentQuerySubstringIndex == 0 ? startIndexToVerify : firstMatchIndex;

                            while (indexCount > 0 && indexBuf[indexCount - 1] >= firstMatchIndexInWord)
                            {
                                indexCount--;
                            }

                            for (var indexToCheck = 0; indexToCheck < currentQuerySubstringCharacterIndex; indexToCheck++)
                            {
                                indexBuf[indexCount++] = startIndexToVerify + indexToCheck;
                            }
                        }
                    }

                    lastMatchIndex = compareStringIndex + 1;
                    indexBuf[indexCount++] = compareStringIndex;

                    currentQuerySubstringCharacterIndex++;

                    // if finished looping through every character in the current substring
                    if (currentQuerySubstringCharacterIndex == currentQuerySubstring.Length)
                    {
                        // if any of the substrings was not matched then consider as all are not matched
                        allSubstringsContainedInCompareString =
                            matchFoundInPreviousLoop && allSubstringsContainedInCompareString;

                        currentQuerySubstringIndex++;

                        allQuerySubstringsMatched = currentQuerySubstringIndex >= querySubstrings.Length;

                        if (allQuerySubstringsMatched)
                            continue;

                        // otherwise move to the next query substring
                        currentQuerySubstring = querySubstrings[currentQuerySubstringIndex];
                        currentQuerySubstringCharacterIndex = 0;
                    }
                }

                // return acronym match if all query char matched
                if (acronymsMatched > 0 && acronymsMatched == queryToCompare.Length)
                {
                    var matchedAcronyms = acronymBuf[..acronymCount];
                    // we need to consider groups to avoid counting digit runs multiple times
                    var matchedGroups = CountDistinctAcronymGroups(matchedAcronyms, stringToCompare);
                    var acronymScore = matchedGroups * 100 / acronymsTotalCount;

                    if (acronymScore >= (int)UserSettingSearchPrecision)
                    {
                        return new MatchResult(
                            true,
                            UserSettingSearchPrecision,
                            BuildMappedMatchData(matchedAcronyms, translationMapping),
                            acronymScore);
                    }
                }

                // proceed to calculate score if every char or substring without whitespaces matched
                if (allQuerySubstringsMatched)
                {
                    var spaces = spaceBuf[..spaceCount];
                    var nearestSpaceIndex = CalculateClosestSpaceIndex(spaces, firstMatchIndex);

                    // firstMatchIndex - nearestSpaceIndex - 1 is to set the firstIndex as the index of the first matched char
                    // preceded by a space e.g. 'world' matching 'hello world' firstIndex would be 0 not 6
                    // giving more weight than 'we or donald' by allowing the distance calculation to treat the starting position at after the space.
                    var score = CalculateSearchScore(
                        prepared.TrimmedQuery.Length,
                        prepared.NonWhitespaceCharCount,
                        stringToCompare.Length,
                        firstMatchIndex - nearestSpaceIndex - 1,
                        spaceCount,
                        lastMatchIndex - firstMatchIndex,
                        allSubstringsContainedInCompareString);

                    return new MatchResult(
                        true,
                        UserSettingSearchPrecision,
                        BuildMappedMatchData(indexBuf[..indexCount], translationMapping),
                        score);
                }

                return new MatchResult(false, UserSettingSearchPrecision);
            }
            finally
            {
                if (rentedAcronym != null)
                    ArrayPool<int>.Shared.Return(rentedAcronym);
                if (rentedIndex != null)
                    ArrayPool<int>.Shared.Return(rentedIndex);
                if (rentedSpace != null)
                    ArrayPool<int>.Shared.Return(rentedSpace);
            }
        }

        private static List<int> BuildMappedMatchData(ReadOnlySpan<int> rawIndices, TranslationMapping translationMapping)
        {
            var result = new List<int>(rawIndices.Length);
            if (translationMapping is null)
            {
                for (var i = 0; i < rawIndices.Length; i++)
                {
                    result.Add(rawIndices[i]);
                }

                return result;
            }

            var lastMapped = -1;
            for (var i = 0; i < rawIndices.Length; i++)
            {
                var mapped = translationMapping.MapToOriginalIndex(rawIndices[i]);
                if (mapped != lastMapped)
                {
                    result.Add(mapped);
                    lastMapped = mapped;
                }
            }

            return result;
        }

        private static bool IsAcronym(string stringToCompare, int compareStringIndex) =>
            IsAcronymChar(stringToCompare, compareStringIndex) || IsAcronymNumber(stringToCompare, compareStringIndex);

        // When counting acronyms, treat a set of numbers as one acronym ie. Visual 2019 as 2 acronyms instead of 5
        private static bool IsAcronymCount(string stringToCompare, int compareStringIndex)
        {
            if (IsAcronymChar(stringToCompare, compareStringIndex))
                return true;

            // Count only the first digit of a contiguous digit run as a single acronym group,
            // matching the same grouping logic used by CountDistinctAcronymGroups.
            if (IsAcronymNumber(stringToCompare, compareStringIndex))
                return compareStringIndex == 0 || !IsAcronymNumber(stringToCompare, compareStringIndex - 1);

            return false;
        }

        private static bool IsAcronymChar(string stringToCompare, int compareStringIndex)
            => char.IsUpper(stringToCompare[compareStringIndex]) ||
               compareStringIndex == 0 || // 0 index means char is the start of the compare string, which is an acronym
               char.IsWhiteSpace(stringToCompare[compareStringIndex - 1]);

        private static bool IsAcronymNumber(string stringToCompare, int compareStringIndex)
            => char.IsAsciiDigit(stringToCompare[compareStringIndex]);

        /// <summary>
        /// Counts distinct acronym groups from strictly ascending matched character indices in <paramref name="stringToCompare"/>.
        /// Each matched non-digit character index forms its own group.
        /// Contiguous digit characters in the string form a single group regardless of how many indices match within the run.
        /// </summary>
        private static int CountDistinctAcronymGroups(ReadOnlySpan<int> matchedIndices, string stringToCompare)
        {
            var groups = 0;
            var currentDigitRunEnd = -1;

            foreach (var matchedIndex in matchedIndices)
            {
                if (matchedIndex <= currentDigitRunEnd)
                    continue;

                groups++;

                if (!IsAcronymNumber(stringToCompare, matchedIndex))
                    continue;

                var digitRunEnd = matchedIndex;
                while (digitRunEnd < stringToCompare.Length - 1 && IsAcronymNumber(stringToCompare, digitRunEnd + 1))
                {
                    digitRunEnd++;
                }

                currentDigitRunEnd = digitRunEnd;
            }

            return groups;
        }

        // To get the index of the closest space which preceeds the first matching index
        private static int CalculateClosestSpaceIndex(ReadOnlySpan<int> spaceIndices, int firstMatchIndex)
        {
            var closestSpaceIndex = -1;

            // spaceIndices should be ordered asc
            foreach (var index in spaceIndices)
            {
                if (index < firstMatchIndex)
                    closestSpaceIndex = index;
                else
                    break;
            }

            return closestSpaceIndex;
        }

        private static bool AllPreviousCharsMatched(int startIndexToVerify, int currentQuerySubstringCharacterIndex,
            string stringToCompare, string currentQuerySubstring, bool ignoreAccents, bool ignoreCase)
        {
            for (var indexToCheck = 0; indexToCheck < currentQuerySubstringCharacterIndex; indexToCheck++)
            {
                var c = stringToCompare[startIndexToVerify + indexToCheck];
                if (ignoreAccents)
                {
                    c = DiacriticsNormalizer.NormalizeChar(c);
                }
                else if (ignoreCase)
                {
                    c = char.ToLower(c);
                }

                if (c != currentQuerySubstring[indexToCheck])
                    return false;
            }

            return true;
        }

        private static int CalculateSearchScore(
            int queryLength,
            int nonWhitespaceQueryCount,
            int compareStringLength,
            int firstIndex,
            int spaceCount,
            int matchLen,
            bool allSubstringsContainedInCompareString)
        {
            // A match found near the beginning of a string is scored more than a match found near the end
            // A match is scored more if the characters in the patterns are closer to each other,
            // while the score is lower if they are more spread out
            var score = 100 * (queryLength + 1) / ((1 + firstIndex) + (matchLen + 1));

            // Give more weight to a match that is closer to the start of the string.
            if (firstIndex == 0 && allSubstringsContainedInCompareString)
                score -= spaceCount;

            // A match with less characters assigning more weights
            if (compareStringLength - queryLength < 5)
            {
                score += 20;
            }
            else if (compareStringLength - queryLength < 10)
            {
                score += 10;
            }

            if (allSubstringsContainedInCompareString)
            {
                // 10 per char is too much for long query strings, this threshhold is to avoid where long strings will override the other results too much
                const int threshold = 4;
                if (nonWhitespaceQueryCount <= threshold)
                {
                    score += nonWhitespaceQueryCount * 10;
                }
                else
                {
                    score += threshold * 10 + (nonWhitespaceQueryCount - threshold) * 5;
                }
            }

            return score;
        }
    }

    public class MatchOption
    {
        public bool IgnoreCase { get; set; } = true;
    }
}
