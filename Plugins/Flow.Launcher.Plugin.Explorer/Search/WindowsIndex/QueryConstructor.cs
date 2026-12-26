using System;
using System.Text;
using System.Text.RegularExpressions;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using Microsoft.Search.Interop;

namespace Flow.Launcher.Plugin.Explorer.Search.WindowsIndex
{
    public class QueryConstructor
    {
        private static readonly Regex _specialCharacterMatcher = new(@"[\@\＠\#\＃\&\＆＊_;,\%\|\!\(\)\{\}\[\]\^\~\?\\""\/\:\=\-]+", RegexOptions.Compiled);
        private static readonly Regex _multiWhiteSpacesMatcher = new(@"\s+", RegexOptions.Compiled);

        private Settings Settings { get; }

        private const string SystemIndex = "SystemIndex";

        public QueryConstructor(Settings settings)
        {
            Settings = settings;
        }

        public CSearchQueryHelper CreateBaseQuery()
        {
            var baseQuery = CreateQueryHelper();

            // Set the number of results we want. Don't set this property if all results are needed.
            baseQuery.QueryMaxResults = Settings.MaxResult;

            // Set list of columns we want to display, getting the path presently
            baseQuery.QuerySelectColumns = "System.FileName, System.ItemUrl, System.ItemType";

            // Filter based on file name
            baseQuery.QueryContentProperties = "System.FileName";

            // Set sorting order 
            //baseQuery.QuerySorting = "System.ItemType DESC";

            return baseQuery;
        }

        internal static CSearchQueryHelper CreateQueryHelper()
        {
            // This uses the Microsoft.Search.Interop assembly
            // Throws COMException if Windows Search service is not running/disabled, this needs to be caught
            var manager = new CSearchManager();

            // SystemIndex catalog is the default catalog in Windows
            var catalogManager = manager.GetCatalog(SystemIndex);

            // Get the ISearchQueryHelper which will help us to translate AQS --> SQL necessary to query the indexer
            var queryHelper = catalogManager.GetQueryHelper();

            return queryHelper;
        }

        private static string EscapeSqlLiteral(ReadOnlySpan<char> value)
        {
            var text = value.ToString();
            return text.Contains('\'') ? text.Replace("'", "''", StringComparison.Ordinal) : text;
        }

        public static string TopLevelDirectoryConstraint(ReadOnlySpan<char> path) => $"directory='file:{EscapeSqlLiteral(path)}'";
        public static string RecursiveDirectoryConstraint(ReadOnlySpan<char> path) => $"scope='file:{EscapeSqlLiteral(path)}'";
        
        ///<summary>
        /// Search will be performed on all folders and files on the first level of a specified directory.
        ///</summary>
        public string Directory(ReadOnlySpan<char> path, ReadOnlySpan<char> searchString = default, bool recursive = false)
        {
            var escapedSearch = searchString.IsWhiteSpace() ? string.Empty : EscapeSqlLiteral(searchString);
            var queryConstraint = string.IsNullOrEmpty(escapedSearch) ? "" : $"AND (System.FileName LIKE '{escapedSearch}%' OR CONTAINS(System.FileName,'\"{escapedSearch}*\"'))";

            var scopeConstraint = recursive
                ? RecursiveDirectoryConstraint(path)
                : TopLevelDirectoryConstraint(path);

            var query = $"SELECT TOP {Settings.MaxResult} {CreateBaseQuery().QuerySelectColumns} FROM {SystemIndex} WHERE {scopeConstraint} {queryConstraint} ORDER BY {OrderIdentifier}";

            return query;
        }

        private int GetMaxResults(SearchPrecisionQuery precisionQuery, bool includeExclusions = true)
        {
            var needsOversample = precisionQuery.RequiresPostFilter
                || (includeExclusions && (Settings.GetNormalizedExcludedFileTypes().Count > 0
                    || Settings.IndexSearchExcludedSubdirectoryPaths.Count > 0));
            if (!needsOversample)
                return Settings.MaxResult;

            var maxBound = Math.Max(Settings.MaxResult, 1000);
            var scaled = (long)Settings.MaxResult * 8;
            return (int)Math.Clamp(scaled, Settings.MaxResult, maxBound);
        }

        /// <summary>
        /// Filter-aware directory search that keeps structured filter tokens out of System.FileName
        /// and pushes type/extension constraints into System.ItemType.
        /// </summary>
        internal string Directory(ReadOnlySpan<char> path, SearchPrecisionQuery precisionQuery, bool recursive = false)
        {
            var maxResults = GetMaxResults(precisionQuery, includeExclusions: false);
            var scopeConstraint = recursive
                ? RecursiveDirectoryConstraint(path)
                : TopLevelDirectoryConstraint(path);

            var sql = new StringBuilder();
            sql.Append($"SELECT TOP {maxResults} {CreateBaseQuery().QuerySelectColumns} FROM {SystemIndex} WHERE {scopeConstraint}");

            if (precisionQuery.MatchTerms.Count > 0)
            {
                foreach (var rawTerm in precisionQuery.MatchTerms)
                {
                    var term = rawTerm.Trim();
                    if (term.Length == 0)
                        continue;

                    var escapedLike = EscapeSqlLiteral(term);
                    var containsTerm = term.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();
                    if (containsTerm.Length > 0)
                    {
                        var escapedContains = EscapeSqlLiteral(containsTerm);
                        sql.Append($" AND (System.FileName LIKE '{escapedLike}%' OR CONTAINS(System.FileName,'\"{escapedContains}*\"'))");
                    }
                    else
                    {
                        sql.Append($" AND System.FileName LIKE '{escapedLike}%'");
                    }
                }
            }

            AppendTypeAndExtensionConstraints(sql, precisionQuery);
            sql.Append($" ORDER BY {OrderIdentifier}");
            return sql.ToString();
        }

        /// <summary>
        /// Filter-aware global files and folders search that keeps structured filter tokens out of AQS
        /// and pushes type/extension constraints into System.ItemType.
        /// </summary>
        internal string FilesAndFolders(SearchPrecisionQuery precisionQuery)
        {
            var userSearchString = precisionQuery.WindowsIndexSearch.AsSpan();
            if (userSearchString.IsWhiteSpace())
                userSearchString = "*";

            var replacedSearchString = ReplaceSpecialCharacterWithTwoSideWhiteSpace(userSearchString);
            var baseQuery = CreateBaseQuery();
            baseQuery.QueryMaxResults = GetMaxResults(precisionQuery);

            var sql = new StringBuilder();
            sql.Append(baseQuery.GenerateSQLFromUserQuery(replacedSearchString));
            sql.Append($" AND {RestrictionsForAllFilesAndFoldersSearch}");
            AppendTypeAndExtensionConstraints(sql, precisionQuery);
            sql.Append($" ORDER BY {OrderIdentifier}");
            return sql.ToString();
        }

        private static void AppendTypeAndExtensionConstraints(StringBuilder sql, SearchPrecisionQuery precisionQuery)
        {
            if (precisionQuery.RequestedFoldersOnly)
            {
                sql.Append(" AND System.ItemType = 'Directory'");
                return;
            }

            if (precisionQuery.Extensions.Count > 0)
            {
                sql.Append(" AND (");
                for (var i = 0; i < precisionQuery.Extensions.Count; i++)
                {
                    if (i > 0)
                        sql.Append(" OR ");

                    var escapedExt = EscapeSqlLiteral(precisionQuery.Extensions[i]);
                    sql.Append($"System.ItemType = '.{escapedExt}'");
                }

                sql.Append(')');
                return;
            }

            if (precisionQuery.RequestedFilesOnly)
            {
                sql.Append(" AND System.ItemType <> 'Directory'");
            }
        }

        ///<summary>
        /// Search will be performed on all folders and files based on user's search keywords.
        ///</summary>
        public string FilesAndFolders(ReadOnlySpan<char> userSearchString)
        {
            if (userSearchString.IsWhiteSpace())
                userSearchString = "*";

            // Remove any special characters that might cause issues with the query
            var replacedSearchString = ReplaceSpecialCharacterWithTwoSideWhiteSpace(userSearchString);

            // Generate SQL from constructed parameters, converting the userSearchString from AQS->WHERE clause
            return $"{CreateBaseQuery().GenerateSQLFromUserQuery(replacedSearchString)} AND {RestrictionsForAllFilesAndFoldersSearch} ORDER BY {OrderIdentifier}";
        }

        /// <summary>
        /// If one special character have white space on one side, replace it with one white space.
        /// So command will not have "[special character]+*" which will cause OLEDB exception.
        /// </summary>
        private static string ReplaceSpecialCharacterWithTwoSideWhiteSpace(ReadOnlySpan<char> input)
        {
            const string whiteSpace = " ";

            var inputString = input.ToString();

            // Use regex to match special characters with whitespace on one side
            // and replace them with a single space
            var result = _specialCharacterMatcher.Replace(inputString, match =>
            {
                // Check if the match has whitespace on one side
                bool hasLeadingWhitespace = match.Index > 0 && char.IsWhiteSpace(inputString[match.Index - 1]);
                bool hasTrailingWhitespace = match.Index + match.Length < inputString.Length && char.IsWhiteSpace(inputString[match.Index + match.Length]);
                if (hasLeadingWhitespace || hasTrailingWhitespace)
                {
                    return whiteSpace;
                }
                return match.Value;
            });

            // Remove any extra spaces that might have been introduced
            return _multiWhiteSpacesMatcher.Replace(result, whiteSpace).Trim();
        }

        ///<summary>
        /// Set the required WHERE clause restriction to search for all files and folders.
        ///</summary>
        public const string RestrictionsForAllFilesAndFoldersSearch = "scope='file:'";

        /// <summary>
        /// Order identifier: System.Search.Rank DESC
        /// </summary>
        /// <remarks>
        /// <see href="https://docs.microsoft.com/en-us/windows/win32/properties/props-system-search-rank"/>
        /// </remarks>
        public const string OrderIdentifier = "System.Search.Rank DESC";

        ///<summary>
        /// Search will be performed on all indexed file contents for the specified search keywords.
        ///</summary>
        public string FileContent(ReadOnlySpan<char> userSearchString)
        {
            string query =
                $"SELECT TOP {Settings.MaxResult} {CreateBaseQuery().QuerySelectColumns} FROM {SystemIndex} WHERE {RestrictionsForFileContentSearch(userSearchString)} AND {RestrictionsForAllFilesAndFoldersSearch} ORDER BY {OrderIdentifier}";

            return query;
        }

        /// <summary>
        /// Filter-aware content search that strips structured filter tokens out of FREETEXT
        /// and pushes type/extension constraints into System.ItemType.
        /// </summary>
        internal string FileContent(SearchPrecisionQuery precisionQuery)
        {
            var sql = new StringBuilder();
            sql.Append($"SELECT TOP {GetMaxResults(precisionQuery)} {CreateBaseQuery().QuerySelectColumns} FROM {SystemIndex}");
            sql.Append($" WHERE {RestrictionsForFileContentSearch(precisionQuery.WindowsIndexSearch.AsSpan())}");
            sql.Append($" AND {RestrictionsForAllFilesAndFoldersSearch}");
            AppendTypeAndExtensionConstraints(sql, precisionQuery);
            sql.Append($" ORDER BY {OrderIdentifier}");
            return sql.ToString();
        }

        ///<summary>
        /// Set the required WHERE clause restriction to search within file content.
        ///</summary>
        public static string RestrictionsForFileContentSearch(ReadOnlySpan<char> searchQuery) => $"FREETEXT('{EscapeSqlLiteral(searchQuery)}')";
    }
}
