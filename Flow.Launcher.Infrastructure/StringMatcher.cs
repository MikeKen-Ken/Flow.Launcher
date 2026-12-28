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
            usesDynamicAlphabet: false,
            isMixedChineseQuery: false,
            mixedTokenQueries: null);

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
            bool usesDynamicAlphabet,
            bool isMixedChineseQuery,
            PreparedFuzzyQuery[] mixedTokenQueries)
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
            IsMixedChineseQuery = isMixedChineseQuery;
            MixedTokenQueries = mixedTokenQueries;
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
        internal bool IsMixedChineseQuery { get; }
        internal PreparedFuzzyQuery[] MixedTokenQueries { get; }
        public bool IsEmpty => QuerySubstrings.Length == 0;
    }

    public class StringMatcher
    {
        private readonly record struct ChineseAcronymEntry(int TranslatedIndex, int OriginalIndex, char Initial);
        private readonly record struct PreparedQueryCacheEntry(StringMatcher Owner, PreparedFuzzyQuery Prepared);

        private static readonly MatchResult EmptyRegular = new(false, SearchPrecisionScore.Regular);
        private static readonly MatchResult EmptyLow = new(false, SearchPrecisionScore.Low);
        private static readonly MatchResult EmptyNone = new(false, SearchPrecisionScore.None);

        private static StringMatcher _cachedInstance;

        [ThreadStatic]
        private static PreparedQueryCacheEntry _lastPreparedQuery;

        private readonly MatchOption _defaultMatchOption = new();
        private readonly Settings _settings;
        public SearchPrecisionScore UserSettingSearchPrecision { get; set; }

        private readonly IAlphabet _alphabet;

        public StringMatcher(IAlphabet alphabet, Settings settings)
        {
            _alphabet = alphabet;
            _settings = settings;
            UserSettingSearchPrecision = _settings.QuerySearchPrecision;
        }

        public static MatchResult FuzzySearch(string query, string stringToCompare)
        {
            var matcher = _cachedInstance ??= Ioc.Default.GetRequiredService<StringMatcher>();
            return matcher.FuzzyMatch(query, stringToCompare);
        }

        private MatchResult EmptyMiss() => UserSettingSearchPrecision switch
        {
            SearchPrecisionScore.Regular => EmptyRegular,
            SearchPrecisionScore.Low => EmptyLow,
            SearchPrecisionScore.None => EmptyNone,
            _ => new MatchResult(false, UserSettingSearchPrecision)
        };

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

            if (_lastPreparedQuery is { Prepared: { } cached, Owner: var owner }
                && ReferenceEquals(owner, this)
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

            var nonWhitespaceCount = CountNonWhitespaceChars(trimmed);

            bool shouldTranslateTarget;
            bool usesDynamicAlphabet;
            var isMixedChineseQuery = false;
            PreparedFuzzyQuery[] mixedTokenQueries = null;
            if (_alphabet is PinyinAlphabet)
            {
                usesDynamicAlphabet = false;
                if (substrings.Length == 1)
                {
                    shouldTranslateTarget = shouldUsePinyin && !PinyinAlphabet.ContainsChinese(substrings[0]);
                }
                else
                {
                    var hasChineseToken = false;
                    var hasNonChineseToken = false;
                    for (var i = 0; i < substrings.Length; i++)
                    {
                        if (PinyinAlphabet.ContainsChinese(substrings[i]))
                            hasChineseToken = true;
                        else
                            hasNonChineseToken = true;
                    }

                    if (hasChineseToken && hasNonChineseToken)
                    {
                        isMixedChineseQuery = true;
                        shouldTranslateTarget = false;
                        mixedTokenQueries = new PreparedFuzzyQuery[substrings.Length];
                        for (var i = 0; i < substrings.Length; i++)
                        {
                            var token = substrings[i];
                            var tokenHasChinese = PinyinAlphabet.ContainsChinese(token);
                            mixedTokenQueries[i] = new PreparedFuzzyQuery(
                                rawQuery: token,
                                trimmedQuery: token,
                                normalizedQuery: token,
                                querySubstrings: [token],
                                nonWhitespaceCharCount: CountNonWhitespaceChars(token),
                                ignoreAccents: ignoreAccents,
                                ignoreCase: ignoreCase,
                                cultureSnapshot: culture,
                                shouldUsePinyinSnapshot: shouldUsePinyin,
                                shouldTranslateTarget: shouldUsePinyin && !tokenHasChinese,
                                usesDynamicAlphabet: false,
                                isMixedChineseQuery: false,
                                mixedTokenQueries: null);
                        }
                    }
                    else
                    {
                        shouldTranslateTarget = shouldUsePinyin && !hasChineseToken;
                    }
                }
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
                usesDynamicAlphabet: usesDynamicAlphabet,
                isMixedChineseQuery: isMixedChineseQuery,
                mixedTokenQueries: mixedTokenQueries);

            _lastPreparedQuery = new PreparedQueryCacheEntry(this, prepared);
            return prepared;
        }

        private static int CountNonWhitespaceChars(string value)
        {
            var count = 0;
            for (var i = 0; i < value.Length; i++)
            {
                if (!char.IsWhiteSpace(value[i]))
                    count++;
            }

            return count;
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
                return EmptyMiss();

            var prepared = PrepareQuery(query, opt);
            return FuzzyMatch(prepared, stringToCompare);
        }

        private MatchResult FuzzyMatchMixedTokens(PreparedFuzzyQuery[] mixedTokens, string stringToCompare)
        {
            var minScore = int.MaxValue;
            var weightedSum = 0;
            var totalWeight = 0;
            List<int> mergedMatchData = null;

            for (var i = 0; i < mixedTokens.Length; i++)
            {
                var tokenQuery = mixedTokens[i];
                var tokenResult = FuzzyMatch(tokenQuery, stringToCompare);
                if (!tokenResult.Success)
                    return EmptyMiss();

                var weight = Math.Max(1, tokenQuery.NonWhitespaceCharCount);
                if (tokenResult.RawScore < minScore)
                    minScore = tokenResult.RawScore;
                weightedSum += tokenResult.RawScore * weight;
                totalWeight += weight;

                if (tokenResult.MatchData is { Count: > 0 } tokenMatchData)
                {
                    mergedMatchData ??= new List<int>(tokenMatchData.Count * mixedTokens.Length);
                    mergedMatchData.AddRange(tokenMatchData);
                }
            }

            if (mergedMatchData is { Count: > 1 })
            {
                mergedMatchData.Sort();
                var writeIndex = 1;
                for (var i = 1; i < mergedMatchData.Count; i++)
                {
                    if (mergedMatchData[i] != mergedMatchData[writeIndex - 1])
                        mergedMatchData[writeIndex++] = mergedMatchData[i];
                }

                if (writeIndex < mergedMatchData.Count)
                    mergedMatchData.RemoveRange(writeIndex, mergedMatchData.Count - writeIndex);
            }

            var weightedAvg = weightedSum / totalWeight;
            var combinedScore = (minScore + weightedAvg) / 2;
            return new MatchResult(true, UserSettingSearchPrecision, mergedMatchData ?? [], combinedScore);
        }

        public MatchResult FuzzyMatch(PreparedFuzzyQuery prepared, string stringToCompare)
        {
            if (string.IsNullOrEmpty(stringToCompare) || prepared is null || prepared.IsEmpty)
                return EmptyMiss();

            if (prepared.IsMixedChineseQuery && prepared.MixedTokenQueries is { Length: > 0 } mixedTokens)
                return FuzzyMatchMixedTokens(mixedTokens, stringToCompare);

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
            var trackChineseWindow = translationMapping != null
                && querySubstrings.Length == 1
                && !prepared.IsMixedChineseQuery
                && queryToCompare.Length is >= 2 and <= 3;

            int[] rentedAcronym = null;
            int[] rentedIndex = null;
            int[] rentedSpace = null;
            int[] rentedBacktrack = null;
            ChineseAcronymEntry[] rentedZhAcronym = null;

            Span<int> acronymBuf = queryToCompare.Length <= 64
                ? stackalloc int[64]
                : (rentedAcronym = ArrayPool<int>.Shared.Rent(queryToCompare.Length));

            var maxIndexCount = Math.Max(prepared.NonWhitespaceCharCount, queryToCompare.Length);
            Span<int> indexBuf = maxIndexCount <= 128
                ? stackalloc int[128]
                : (rentedIndex = ArrayPool<int>.Shared.Rent(maxIndexCount));

            Span<int> spaceBuf = stackalloc int[64];
            Span<int> backtrackBuf = translationMapping != null ? stackalloc int[64] : default;
            Span<ChineseAcronymEntry> zhAcronymBuf = trackChineseWindow
                ? stackalloc ChineseAcronymEntry[64]
                : default;

            try
            {
                var currentAcronymQueryIndex = 0;
                var acronymCount = 0;
                // Count of distinct acronym groups in the compare string.
                // Digit runs count as one group (e.g. "2019" is 1 group, not 4).
                var acronymsTotalCount = 0;
                var acronymsMatched = 0;
                var zhAcronymCount = 0;
                var lastZhOrigIndex = -1;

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
                var spaceBufCount = 0;
                var spaceCount = 0;
                var currentWordBridgedSpaces = 0;
                var totalBridgedSpaces = 0;

                for (var compareStringIndex = 0; compareStringIndex < stringToCompare.Length; compareStringIndex++)
                {
                    if (trackChineseWindow && IsAcronym(stringToCompare, compareStringIndex))
                    {
                        var origIdx = translationMapping.MapToOriginalIndex(compareStringIndex);
                        if (origIdx != lastZhOrigIndex && translationMapping.IsChineseAtOriginalIndex(origIdx))
                        {
                            lastZhOrigIndex = origIdx;
                            var zhInitial = NormalizeChar(stringToCompare[compareStringIndex], ignoreAccents, ignoreCase);
                            if (zhAcronymCount == zhAcronymBuf.Length)
                            {
                                var grown = ArrayPool<ChineseAcronymEntry>.Shared.Rent(zhAcronymBuf.Length * 2);
                                zhAcronymBuf[..zhAcronymCount].CopyTo(grown);
                                if (rentedZhAcronym != null)
                                    ArrayPool<ChineseAcronymEntry>.Shared.Return(rentedZhAcronym);
                                rentedZhAcronym = grown;
                                zhAcronymBuf = grown;
                            }

                            zhAcronymBuf[zhAcronymCount++] = new ChineseAcronymEntry(compareStringIndex, origIdx, zhInitial);
                        }
                    }

                    // If acronyms matching successfully finished, this gets the remaining not matched acronyms for score calculation
                    if (currentAcronymQueryIndex >= queryToCompare.Length && acronymsMatched == queryToCompare.Length)
                    {
                        if (IsAcronymCount(stringToCompare, compareStringIndex))
                            acronymsTotalCount++;
                        continue;
                    }

                    if (currentAcronymQueryIndex >= queryToCompare.Length)
                        break;

                    var compareChar = NormalizeChar(stringToCompare[compareStringIndex], ignoreAccents, ignoreCase);

                    // To maintain a list of indices which correspond to spaces in the string to compare
                    // To populate the list only for the first query substring
                    if (compareChar == ' ' && currentQuerySubstringIndex == 0)
                    {
                        if (spaceBufCount == spaceBuf.Length)
                        {
                            var grown = ArrayPool<int>.Shared.Rent(spaceBuf.Length * 2);
                            spaceBuf[..spaceBufCount].CopyTo(grown);
                            if (rentedSpace != null)
                            {
                                ArrayPool<int>.Shared.Return(rentedSpace);
                            }

                            rentedSpace = grown;
                            spaceBuf = grown;
                        }

                        spaceBuf[spaceBufCount++] = compareStringIndex;
                        if (translationMapping is null || !translationMapping.IsPinyinInsertedSpace(compareStringIndex))
                        {
                            spaceCount++;
                        }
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
                        if (!allQuerySubstringsMatched
                            && translationMapping != null
                            && compareChar == ' '
                            && currentQuerySubstringCharacterIndex > 0
                            && translationMapping.IsPinyinInsertedSpace(compareStringIndex))
                        {
                            if (matchFoundInPreviousLoop)
                                currentWordBridgedSpaces++;
                            continue;
                        }

                        matchFoundInPreviousLoop = false;
                        currentWordBridgedSpaces = 0;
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
                        currentWordBridgedSpaces = 0;
                    }
                    else if (!matchFoundInPreviousLoop)
                    {
                        // we want to verify that there is not a better match if this is not a full word
                        // in order to do so we need to verify all previous chars are part of the pattern
                        if (translationMapping is null)
                        {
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
                        else
                        {
                            if (currentQuerySubstringCharacterIndex > backtrackBuf.Length)
                            {
                                if (rentedBacktrack != null)
                                    ArrayPool<int>.Shared.Return(rentedBacktrack);
                                rentedBacktrack = ArrayPool<int>.Shared.Rent(currentQuerySubstringCharacterIndex);
                                backtrackBuf = rentedBacktrack;
                            }

                            if (TryMatchPreviousCharsWithPinyinBridge(
                                    compareStringIndex,
                                    currentQuerySubstringCharacterIndex,
                                    stringToCompare,
                                    currentQuerySubstring,
                                    ignoreAccents,
                                    ignoreCase,
                                    translationMapping,
                                    backtrackBuf,
                                    out var startIndexToVerify,
                                    out var bridgedFromBacktrack))
                            {
                                matchFoundInPreviousLoop = true;
                                currentWordBridgedSpaces = bridgedFromBacktrack;
                                firstMatchIndex = currentQuerySubstringIndex == 0 ? startIndexToVerify : firstMatchIndex;

                                while (indexCount > 0 && indexBuf[indexCount - 1] >= firstMatchIndexInWord)
                                {
                                    indexCount--;
                                }

                                for (var indexToCheck = 0; indexToCheck < currentQuerySubstringCharacterIndex; indexToCheck++)
                                {
                                    indexBuf[indexCount++] = backtrackBuf[indexToCheck];
                                }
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

                        if (matchFoundInPreviousLoop)
                            totalBridgedSpaces += currentWordBridgedSpaces;
                        currentWordBridgedSpaces = 0;

                        currentQuerySubstringIndex++;

                        allQuerySubstringsMatched = currentQuerySubstringIndex >= querySubstrings.Length;

                        if (allQuerySubstringsMatched)
                            continue;

                        // otherwise move to the next query substring
                        currentQuerySubstring = querySubstrings[currentQuerySubstringIndex];
                        currentQuerySubstringCharacterIndex = 0;
                    }
                }

                var windowStart = -1;
                var windowFloor = 0;
                var hasChineseWindow = trackChineseWindow
                    && TryFindConsecutiveChineseWindow(zhAcronymBuf[..zhAcronymCount], queryToCompare, out windowStart, out windowFloor);

                // return acronym match if all query char matched
                if (acronymsMatched > 0 && acronymsMatched == queryToCompare.Length)
                {
                    var matchedAcronyms = acronymBuf[..acronymCount];
                    // we need to consider groups to avoid counting digit runs multiple times
                    var matchedGroups = CountDistinctAcronymGroups(matchedAcronyms, stringToCompare);
                    var acronymScore = matchedGroups * 100 / acronymsTotalCount;

                    if (acronymScore >= (int)UserSettingSearchPrecision)
                    {
                        if (hasChineseWindow && (acronymScore < 55 || !IsConsecutiveChineseAcronyms(matchedAcronyms, translationMapping)))
                        {
                            return new MatchResult(
                                true,
                                UserSettingSearchPrecision,
                                BuildWindowMatchData(zhAcronymBuf.Slice(windowStart, queryToCompare.Length)),
                                Math.Max(acronymScore, windowFloor));
                        }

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
                    var spaces = spaceBuf[..spaceBufCount];
                    var nearestSpaceIndex = CalculateClosestSpaceIndex(spaces, firstMatchIndex);
                    var matchLen = Math.Max(1, (lastMatchIndex - firstMatchIndex) - totalBridgedSpaces);

                    // firstMatchIndex - nearestSpaceIndex - 1 is to set the firstIndex as the index of the first matched char
                    // preceded by a space e.g. 'world' matching 'hello world' firstIndex would be 0 not 6
                    // giving more weight than 'we or donald' by allowing the distance calculation to treat the starting position at after the space.
                    var score = CalculateSearchScore(
                        prepared.TrimmedQuery.Length,
                        prepared.NonWhitespaceCharCount,
                        stringToCompare.Length,
                        firstMatchIndex - nearestSpaceIndex - 1,
                        spaceCount,
                        matchLen,
                        allSubstringsContainedInCompareString);

                    if (hasChineseWindow && score < 55)
                    {
                        return new MatchResult(
                            true,
                            UserSettingSearchPrecision,
                            BuildWindowMatchData(zhAcronymBuf.Slice(windowStart, queryToCompare.Length)),
                            Math.Max(score, windowFloor));
                    }

                    return new MatchResult(
                        true,
                        UserSettingSearchPrecision,
                        BuildMappedMatchData(indexBuf[..indexCount], translationMapping),
                        score);
                }

                if (hasChineseWindow)
                {
                    return new MatchResult(
                        true,
                        UserSettingSearchPrecision,
                        BuildWindowMatchData(zhAcronymBuf.Slice(windowStart, queryToCompare.Length)),
                        windowFloor);
                }

                return EmptyMiss();
            }
            finally
            {
                if (rentedAcronym != null)
                    ArrayPool<int>.Shared.Return(rentedAcronym);
                if (rentedIndex != null)
                    ArrayPool<int>.Shared.Return(rentedIndex);
                if (rentedSpace != null)
                    ArrayPool<int>.Shared.Return(rentedSpace);
                if (rentedBacktrack != null)
                    ArrayPool<int>.Shared.Return(rentedBacktrack);
                if (rentedZhAcronym != null)
                    ArrayPool<ChineseAcronymEntry>.Shared.Return(rentedZhAcronym);
            }
        }

        private static char NormalizeChar(char c, bool ignoreAccents, bool ignoreCase)
        {
            if (ignoreAccents)
                return DiacriticsNormalizer.NormalizeChar(c);
            return ignoreCase ? char.ToLower(c) : c;
        }

        private static bool TryFindConsecutiveChineseWindow(
            ReadOnlySpan<ChineseAcronymEntry> zhAcronyms,
            string query,
            out int windowStart,
            out int windowFloor)
        {
            windowStart = -1;
            windowFloor = 0;
            var len = query.Length;
            for (var i = 0; i <= zhAcronyms.Length - len; i++)
            {
                if (zhAcronyms[i].Initial != query[0])
                    continue;

                var baseOrig = zhAcronyms[i].OriginalIndex;
                var matched = true;
                for (var k = 1; k < len; k++)
                {
                    if (zhAcronyms[i + k].OriginalIndex != baseOrig + k || zhAcronyms[i + k].Initial != query[k])
                    {
                        matched = false;
                        break;
                    }
                }

                if (matched)
                {
                    windowStart = i;
                    windowFloor = baseOrig == 0 ? 60 : 55;
                    return true;
                }
            }

            return false;
        }

        private static bool IsConsecutiveChineseAcronyms(ReadOnlySpan<int> rawIndices, TranslationMapping translationMapping)
        {
            if (rawIndices.Length <= 1)
                return true;

            var prevOrig = translationMapping.MapToOriginalIndex(rawIndices[0]);
            if (!translationMapping.IsChineseAtOriginalIndex(prevOrig))
                return false;

            for (var i = 1; i < rawIndices.Length; i++)
            {
                var orig = translationMapping.MapToOriginalIndex(rawIndices[i]);
                if (!translationMapping.IsChineseAtOriginalIndex(orig) || orig != prevOrig + 1)
                    return false;
                prevOrig = orig;
            }

            return true;
        }

        private static List<int> BuildWindowMatchData(ReadOnlySpan<ChineseAcronymEntry> window)
        {
            var result = new List<int>(window.Length);
            for (var i = 0; i < window.Length; i++)
            {
                result.Add(window[i].OriginalIndex);
            }

            return result;
        }

        private static bool TryMatchPreviousCharsWithPinyinBridge(
            int compareStringIndex,
            int currentQuerySubstringCharacterIndex,
            string stringToCompare,
            string currentQuerySubstring,
            bool ignoreAccents,
            bool ignoreCase,
            TranslationMapping translationMapping,
            Span<int> matchedIndices,
            out int startIndex,
            out int bridgedSpaceCount)
        {
            startIndex = 0;
            bridgedSpaceCount = 0;
            var qIdx = currentQuerySubstringCharacterIndex - 1;
            var j = compareStringIndex - 1;

            while (qIdx >= 0)
            {
                if (j < 0)
                    return false;

                var c = stringToCompare[j];
                if (c == ' ' && translationMapping.IsPinyinInsertedSpace(j))
                {
                    bridgedSpaceCount++;
                    j--;
                    continue;
                }

                c = NormalizeChar(c, ignoreAccents, ignoreCase);
                if (c != currentQuerySubstring[qIdx])
                    return false;

                matchedIndices[qIdx] = j;
                startIndex = j;
                qIdx--;
                j--;
            }

            return true;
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
