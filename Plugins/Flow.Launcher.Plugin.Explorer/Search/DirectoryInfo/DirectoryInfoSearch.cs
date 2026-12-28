using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Flow.Launcher.Plugin.SharedCommands;

namespace Flow.Launcher.Plugin.Explorer.Search.DirectoryInfo
{
    public static class DirectoryInfoSearch
    {
        private static readonly string ClassName = nameof(DirectoryInfoSearch);
        private static readonly HashSet<char> InvalidSearchPatternChars =
            Path.GetInvalidFileNameChars().Where(c => c is not '*' and not '?').ToHashSet();

        internal static IEnumerable<SearchResult> TopLevelDirectorySearch(Query query, string search, CancellationToken token)
        {
            var criteria = ConstructSearchCriteria(search);

            if (search.LastIndexOf(Constants.AllFilesFolderSearchWildcard) >
                search.LastIndexOf(Constants.DirectorySeparator))
                return DirectorySearch(new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true
                }, search, criteria, token);

            return DirectorySearch(new EnumerationOptions
            {
                IgnoreInaccessible = true
            }, search, criteria, token);
        }

        public static string ConstructSearchCriteria(string search)
        {
            string incompleteName = "";

            if (!search.EndsWith(Constants.DirectorySeparator))
            {
                var indexOfSeparator = search.LastIndexOf(Constants.DirectorySeparator);

                incompleteName = search[(indexOfSeparator + 1)..].ToLower();

                if (incompleteName.StartsWith(Constants.AllFilesFolderSearchWildcard))
                    incompleteName = string.Concat("*", incompleteName.AsSpan(1));

                // Strip precision/property filter tokens containing ':' or full-width '：' filter prefixes and invalid Win32 wildcard pattern chars.
                if (incompleteName.Contains(':') || incompleteName.Contains('：'))
                {
                    var tokens = incompleteName
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Where(t => !IsFilterCriterionToken(t));
                    incompleteName = string.Join(' ', tokens);
                }

                if (incompleteName.Any(InvalidSearchPatternChars.Contains))
                {
                    incompleteName = new string(incompleteName.Where(c => !InvalidSearchPatternChars.Contains(c)).ToArray()).Trim();
                }
            }

            incompleteName += "*";

            return incompleteName;
        }

        private static bool IsFilterCriterionToken(string token)
        {
            if (token.Contains(':'))
                return true;

            var colon = token.IndexOf('：');
            if (colon < 1)
                return false;

            var prefix = token.AsSpan(0, colon);
            return prefix.Equals("ext", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("file", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("files", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("folder", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("folders", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("size", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("dm", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("datemodified", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("dc", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("datecreated", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("da", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("dateaccessed", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("attrib", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("attributes", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("path", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("content", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("match", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("exact", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("prefix", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("suffix", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("wholeword", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("wholewords", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("ww", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("case", StringComparison.OrdinalIgnoreCase);
        }

        private const int MaxScannedEntries = 10_000;

        private static IEnumerable<SearchResult> DirectorySearch(EnumerationOptions enumerationOption, string search,
            string searchCriteria, CancellationToken token)
        {
            var path = FilesFolders.ReturnPreviousDirectoryIfIncompleteString(search);
            IEnumerator<FileSystemInfo> enumerator;
            try
            {
                var directoryInfo = new System.IO.DirectoryInfo(path);
                enumerator = directoryInfo.EnumerateFileSystemInfos(searchCriteria, enumerationOption).GetEnumerator();
            }
            catch (Exception e)
            {
                Main.Context?.API?.LogException(ClassName, "Error occurred while searching path", e);
                throw;
            }

            try
            {
                var scanned = 0;
                while (true)
                {
                    if (token.IsCancellationRequested || scanned >= MaxScannedEntries)
                        yield break;

                    FileSystemInfo fileSystemInfo;
                    try
                    {
                        if (!enumerator.MoveNext())
                            yield break;

                        fileSystemInfo = enumerator.Current;
                    }
                    catch (OperationCanceledException)
                    {
                        yield break;
                    }
                    catch (Exception e)
                    {
                        Main.Context?.API?.LogException(ClassName, "Error occurred while searching path", e);
                        throw;
                    }

                    scanned++;
                    yield return new SearchResult
                    {
                        FullPath = fileSystemInfo.FullName,
                        Type = fileSystemInfo switch
                        {
                            System.IO.DirectoryInfo { Parent: null } => ResultType.Volume,
                            System.IO.DirectoryInfo => ResultType.Folder,
                            FileInfo => ResultType.File,
                            _ => throw new ArgumentOutOfRangeException(nameof(fileSystemInfo))
                        },
                        WindowsIndexed = false
                    };
                }
            }
            finally
            {
                enumerator.Dispose();
            }
        }
    }
}
