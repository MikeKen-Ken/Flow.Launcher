using System;
using System.Collections.Generic;
using System.Linq;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;

namespace Flow.Launcher.Plugin.Explorer.Search.QuickAccessLinks
{
    internal static class QuickAccess
    {
        private const int QuickAccessResultScore = 100;

        internal static List<Result> AccessLinkListMatched(Query query, IEnumerable<AccessLink> accessLinks) =>
            AccessLinkListMatched(query, accessLinks, precisionQuery: null);

        internal static List<Result> AccessLinkListMatched(Query query, IEnumerable<AccessLink> accessLinks, SearchPrecisionQuery precisionQuery)
        {
            if (string.IsNullOrEmpty(query?.Search))
                return new List<Result>();

            precisionQuery ??= SearchPrecisionQuery.Parse(query.Search);
            var matchText = precisionQuery.MatchText;
            var hasMatchText = !string.IsNullOrEmpty(matchText);
            if (!hasMatchText && !precisionQuery.HasStructuredFilters)
                return new List<Result>();

            return accessLinks
                .Where(x =>
                {
                    if (!SearchPrecisionMatcher.IsMatch(
                        new SearchResult { FullPath = x.Path, Type = x.Type },
                        precisionQuery,
                        enforceTypeAndExtensions: true))
                    {
                        return false;
                    }

                    if (!hasMatchText)
                        return true;

                    return Main.Context.API.FuzzySearch(matchText, x.Name).IsSearchPrecisionScoreMet()
                        || Main.Context.API.FuzzySearch(matchText, x.Path).IsSearchPrecisionScoreMet();
                })
                .OrderBy(x => x.Type)
                .ThenBy(x => x.Name)
                .Select(l => l.Type switch
                    {
                        ResultType.Volume => ResultManager.CreateDriveSpaceDisplayResult(l.Path, query.ActionKeyword, QuickAccessResultScore),
                        ResultType.Folder => ResultManager.CreateFolderResult(l.Name, l.Path, l.Path, query, QuickAccessResultScore, matchText: matchText),
                        ResultType.File => ResultManager.CreateFileResult(l.Path, query, QuickAccessResultScore, name: l.Name, matchText: matchText),
                        _ => throw new ArgumentOutOfRangeException()
                    })
                .ToList();
        }

        internal static List<Result> AccessLinkListAll(Query query, IEnumerable<AccessLink> accessLinks)
            => accessLinks
                .OrderBy(x => x.Type)
                .ThenBy(x => x.Name)
                .Select(l => l.Type switch
                {
                    ResultType.Volume => ResultManager.CreateDriveSpaceDisplayResult(l.Path, query.ActionKeyword, QuickAccessResultScore),
                    ResultType.Folder => ResultManager.CreateFolderResult(l.Name, l.Path, l.Path, query, QuickAccessResultScore),
                    ResultType.File => ResultManager.CreateFileResult(l.Path, query, QuickAccessResultScore, name: l.Name),
                    _ => throw new ArgumentOutOfRangeException()
                }).ToList();
    }
}
