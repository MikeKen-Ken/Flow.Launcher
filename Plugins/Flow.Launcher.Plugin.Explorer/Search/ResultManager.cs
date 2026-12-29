using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Input;
using Flow.Launcher.Plugin.Explorer.Search.Everything;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using Flow.Launcher.Plugin.Explorer.Views;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.Plugin.SharedModels;
using Peter;
using Path = System.IO.Path;

namespace Flow.Launcher.Plugin.Explorer.Search
{
    public static class ResultManager
    {
        private static readonly string ClassName = nameof(ResultManager);

        private static readonly string[] SizeUnits = { "B", "KB", "MB", "GB", "TB" };
        private static PluginInitContext Context;
        private static Settings Settings { get; set; }

        private const int HomeFolderScoreBoost = 50;

        private static readonly Lazy<HashSet<string>> HomeFolderPaths = new(() =>
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var specialFolders = new[]
            {
                Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.MyPictures,
                Environment.SpecialFolder.MyMusic,
                Environment.SpecialFolder.MyVideos,
                Environment.SpecialFolder.Desktop,
                Environment.SpecialFolder.UserProfile,
            };

            foreach (var folder in specialFolders)
            {
                var path = Environment.GetFolderPath(folder);
                if (!string.IsNullOrEmpty(path))
                    paths.Add(path);
            }

            // Downloads has no dedicated SpecialFolder enum value
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
                paths.Add(Path.Combine(userProfile, "Downloads"));

            return paths;
        });

        public static bool IsHomeFolderPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            var normalizedPath = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return HomeFolderPaths.Value.Any(homeFolderPath =>
                FilesFolders.PathContains(homeFolderPath, normalizedPath, allowEqual: true));
        }

        public static void Init(PluginInitContext context, Settings settings)
        {
            Context = context;
            Settings = settings;
        }

        public static string GetPathWithActionKeyword(string path, ResultType type, string actionKeyword)
        {
            // actionKeyword will be empty string if using global, query.ActionKeyword is ""

            var usePathSearchActionKeyword = Settings.PathSearchKeywordEnabled && !Settings.SearchActionKeywordEnabled;

            var pathSearchActionKeyword = Settings.PathSearchActionKeyword == Query.GlobalPluginWildcardSign
                ? string.Empty
                : $"{Settings.PathSearchActionKeyword} ";

            var searchActionKeyword = Settings.SearchActionKeyword == Query.GlobalPluginWildcardSign
                ? string.Empty
                : $"{Settings.SearchActionKeyword} ";

            var keyword = usePathSearchActionKeyword ? pathSearchActionKeyword : searchActionKeyword;

            var formattedPath = path;

            if (type == ResultType.Folder)
                // the separator is needed so when navigating the folder structure contents of the folder are listed
                formattedPath = path.EndsWith(Constants.DirectorySeparator) ? path : path + Constants.DirectorySeparator;

            return $"{keyword}{formattedPath}";
        }

        public static string GetAutoCompleteText(string title, Query query, string path, ResultType resultType)
        {
            return !Settings.PathSearchKeywordEnabled && !Settings.SearchActionKeywordEnabled
                ? $"{query.ActionKeyword} {title}" // Only Quick Access action keyword is used in this scenario
                : GetPathWithActionKeyword(path, resultType, query.ActionKeyword);
        }

        public static Result CreateResult(Query query, SearchResult result) =>
            CreateResult(query, result, matchText: null);

        internal static Result CreateResult(Query query, SearchResult result, string matchText)
        {
            return result.Type switch
            {
                ResultType.Folder or ResultType.Volume =>
                    CreateFolderResult(Path.GetFileName(result.FullPath), result.FullPath, result.FullPath, query, result.Score, result.WindowsIndexed, result.HighlightData, matchText),
                ResultType.File =>
                    CreateFileResult(result.FullPath, query, result.Score, result.WindowsIndexed, name: null, highlightData: result.HighlightData, matchText: matchText),
                _ => throw new ArgumentOutOfRangeException(null)
            };
        }

        internal static void ShowNativeContextMenu(string path, ResultType type)
        {
            var screenWithMouseCursor = MonitorInfo.GetCursorDisplayMonitor();
            var xOfScreenCenter = screenWithMouseCursor.WorkingArea.Left + screenWithMouseCursor.WorkingArea.Width / 2;
            var yOfScreenCenter = screenWithMouseCursor.WorkingArea.Top + screenWithMouseCursor.WorkingArea.Height / 2;
            var showPosition = new System.Drawing.Point((int)xOfScreenCenter, (int)yOfScreenCenter);

            switch (type)
            {
                case ResultType.File:
                    var fileInfo = new FileInfo[] { new(path) };
                    new ShellContextMenu().ShowContextMenu(fileInfo, showPosition);
                    break;

                case ResultType.Folder:
                    var folderInfo = new System.IO.DirectoryInfo[] { new(path) };
                    new ShellContextMenu().ShowContextMenu(folderInfo, showPosition);
                    break;
            }
        }

        internal static Result CreateFolderResult(string title, string subtitle, string path, Query query, int score = 0, bool windowsIndexed = false, List<int> highlightData = null, string matchText = null)
        {
            if (Settings.BoostHomeFolderScore && IsHomeFolderPath(path))
                score += HomeFolderScoreBoost;

            var resolvedHighlightData = highlightData;
            if (resolvedHighlightData == null || resolvedHighlightData.Count == 0)
            {
                var highlightQuery = matchText ?? SearchPrecisionQuery.Parse(query?.Search ?? string.Empty).MatchText;
                resolvedHighlightData = Context.API.FuzzySearch(highlightQuery, title).MatchData;
            }

            return new Result
            {
                Title = title,
                IcoPath = path,
                SubTitle = subtitle,
                AutoCompleteText = GetAutoCompleteText(title, query, path, ResultType.Folder),
                TitleHighlightData = resolvedHighlightData,
                CopyText = path,
                Preview = new Result.PreviewInfo
                {
                    FilePath = path,
                },
                HostedPreview = new ExplorerPreviewDescriptor(Settings, path, ResultType.Folder),
                Action = c =>
                {
                    if (c.SpecialKeyState.ToModifierKeys() == ModifierKeys.Alt)
                    {
                        ShowNativeContextMenu(path, ResultType.Folder);
                        return false;
                    }
                    // open folder
                    if (c.SpecialKeyState.ToModifierKeys() == (ModifierKeys.Control | ModifierKeys.Shift))
                    {
                        try
                        {
                            OpenFolder(path);
                            return true;
                        }
                        catch (Exception ex)
                        {
                            Context.API.ShowMsgBox(ex.Message, Localize.plugin_explorer_opendir_error());
                            return false;
                        }
                    }
                    // Open containing folder
                    if (c.SpecialKeyState.ToModifierKeys() == ModifierKeys.Control)
                    {
                        try
                        {
                            Context.API.OpenDirectory(Path.GetDirectoryName(path), path);
                            return true;
                        }
                        catch (Exception ex)
                        {
                            Context.API.ShowMsgBox(ex.Message, Localize.plugin_explorer_opendir_error());
                            return false;
                        }
                    }

                    // If path search is disabled just open it in file manager
                    if (Settings.DefaultOpenFolderInFileManager || (!Settings.PathSearchKeywordEnabled && !Settings.SearchActionKeywordEnabled))
                    {
                        try
                        {
                            OpenFolder(path);
                            return true;
                        }
                        catch (Exception ex)
                        {
                            Context.API.ShowMsgBox(ex.Message, Localize.plugin_explorer_opendir_error());
                            return false;
                        }
                    }
                    else
                    {
                        // or make this folder the current query
                        Context.API.ChangeQuery(GetPathWithActionKeyword(path, ResultType.Folder, query.ActionKeyword));
                    }

                    return false;
                },
                Score = score,
                TitleToolTip = Localize.plugin_explorer_plugin_ToolTipOpenDirectory(),
                SubTitleToolTip = path,
                SubTitleToolTipProvider = Settings.DisplayMoreInformationInToolTip
                    ? () => GetFolderMoreInfoTooltip(path)
                    : null,
                ContextData = new SearchResult { Type = ResultType.Folder, FullPath = path, WindowsIndexed = windowsIndexed }
            };
        }

        internal static Result CreateDriveSpaceDisplayResult(string path, string actionKeyword, int score)
        {
            return CreateDriveSpaceDisplayResult(path, actionKeyword, score, SearchManager.UseIndexSearch(path));
        }

        internal static Result CreateDriveSpaceDisplayResult(string path, string actionKeyword, bool windowsIndexed = false)
        {
            return CreateDriveSpaceDisplayResult(path, actionKeyword, 500, windowsIndexed);
        }

        private static Result CreateDriveSpaceDisplayResult(string path, string actionKeyword, int score, bool windowsIndexed = false)
        {
            var progressBarColor = "#26a0da";
            var title = string.Empty; // hide title when use progress bar,
            var driveLetter = path[..1].ToUpper();
            var subtitle = path;
            int? progressValue = null;
            var tooltip = path;

            try
            {
                var drv = new DriveInfo(driveLetter);
                if (drv.IsReady)
                {
                    var availableFreeSpace = drv.AvailableFreeSpace;
                    var totalSize = drv.TotalSize;
                    var freespace = ToReadableSize(availableFreeSpace, 2);
                    var totalspace = ToReadableSize(totalSize, 2);
                    subtitle = Localize.plugin_explorer_diskfreespace(freespace, totalspace);

                    if (totalSize > 0)
                    {
                        double usingSize = (Convert.ToDouble(totalSize) - Convert.ToDouble(availableFreeSpace)) / Convert.ToDouble(totalSize) * 100;
                        progressValue = Math.Clamp(Convert.ToInt32(usingSize), 0, 100);

                        if (progressValue >= 90)
                            progressBarColor = "#da2626";
                    }

                    if (Settings.DisplayMoreInformationInToolTip)
                        tooltip = GetVolumeMoreInfoTooltip(path, freespace, totalspace);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DriveNotFoundException)
            {
                Context?.API?.LogDebug(ClassName, $"Drive {driveLetter} is unavailable: {e.Message}");
            }

            return new Result
            {
                Title = title,
                SubTitle = subtitle,
                AutoCompleteText = GetPathWithActionKeyword(path, ResultType.Folder, actionKeyword),
                IcoPath = path,
                Score = score,
                ProgressBar = progressValue,
                ProgressBarColor = progressBarColor,
                Preview = new Result.PreviewInfo
                {
                    FilePath = path,
                },
                Action = _ =>
                {
                    OpenFolder(path);
                    return true;
                },
                TitleToolTip = tooltip,
                SubTitleToolTip = tooltip,
                ContextData = new SearchResult { Type = ResultType.Volume, FullPath = path, WindowsIndexed = windowsIndexed }
            };
        }

        internal static string ToReadableSize(long sizeOnDrive, int pi)
        {
            var unitIndex = 0;
            double readableSize = sizeOnDrive;

            while (readableSize > 1024.0 && unitIndex < SizeUnits.Length - 1)
            {
                readableSize /= 1024.0;
                unitIndex++;
            }

            var unit = SizeUnits[unitIndex] ?? "";

            var returnStr = $"{Convert.ToInt32(readableSize)} {unit}";
            if (unitIndex != 0)
            {
                returnStr = pi switch
                {
                    1 => $"{readableSize:F1} {unit}",
                    2 => $"{readableSize:F2} {unit}",
                    3 => $"{readableSize:F3} {unit}",
                    _ => $"{Convert.ToInt32(readableSize)} {unit}"
                };
            }

            return returnStr;
        }

        internal static Result CreateOpenCurrentFolderResult(string path, string actionKeyword, bool windowsIndexed = false)
        {
            // Path passed from PathSearchAsync ends with Constants.DirectorySeparator ('\'), need to remove the separator
            // so it's consistent with folder results returned by index search which does not end with one
            var folderPath = path.TrimEnd(Constants.DirectorySeparator);

            return new Result
            {
                Title = Localize.plugin_explorer_openresultfolder(),
                SubTitle = Localize.plugin_explorer_openresultfolder_subtitle(),
                AutoCompleteText = GetPathWithActionKeyword(folderPath, ResultType.Folder, actionKeyword),
                IcoPath = folderPath,
                Score = 500,
                CopyText = folderPath,
                Action = c =>
                {
                    if (c.SpecialKeyState.ToModifierKeys() == ModifierKeys.Alt)
                    {
                        ShowNativeContextMenu(folderPath, ResultType.Folder);
                        return false;
                    }
                    OpenFolder(folderPath);
                    return true;
                },
                ContextData = new SearchResult { Type = ResultType.Folder, FullPath = folderPath, WindowsIndexed = windowsIndexed }
            };
        }

        internal static Result CreateFileResult(string filePath, Query query, int score = 0, bool windowsIndexed = false, string name = null, List<int> highlightData = null, string matchText = null)
        {
            var isMedia = IsMedia(Path.GetExtension(filePath.AsSpan()));
            var title = name ?? Path.GetFileName(filePath) ?? string.Empty;
            var directory = Path.GetDirectoryName(filePath) ?? string.Empty;

            var resolvedHighlightData = highlightData;
            if (resolvedHighlightData == null || resolvedHighlightData.Count == 0)
            {
                var highlightQuery = matchText ?? SearchPrecisionQuery.Parse(query?.Search ?? string.Empty).MatchText;
                resolvedHighlightData = Context.API.FuzzySearch(highlightQuery, title).MatchData;
            }

            /* Preview Detail */

            var result = new Result
            {
                Title = title,
                SubTitle = directory,
                IcoPath = filePath,
                Preview = new Result.PreviewInfo
                {
                    IsMedia = isMedia,
                    PreviewImagePath = isMedia ? filePath : null,
                    FilePath = filePath,
                },
                AutoCompleteText = GetAutoCompleteText(title, query, filePath, ResultType.File),
                TitleHighlightData = resolvedHighlightData,
                Score = score,
                CopyText = filePath,
                HostedPreview = new ExplorerPreviewDescriptor(Settings, filePath, ResultType.File),
                Action = c =>
                {
                    if (c.SpecialKeyState.ToModifierKeys() == ModifierKeys.Alt)
                    {
                        ShowNativeContextMenu(filePath, ResultType.File);
                        return false;
                    }
                    try
                    {
                        if (c.SpecialKeyState.ToModifierKeys() == (ModifierKeys.Control | ModifierKeys.Shift))
                        {
                            OpenFile(filePath, Settings.UseLocationAsWorkingDir ? directory : string.Empty, true);
                        }
                        else if (c.SpecialKeyState.ToModifierKeys() == ModifierKeys.Control)
                        {
                            OpenFolder(directory, filePath);
                        }
                        else
                        {
                            OpenFile(filePath, Settings.UseLocationAsWorkingDir ? directory : string.Empty);
                        }
                    }
                    catch (Exception ex)
                    {
                        Context.API.ShowMsgBox(ex.Message, Localize.plugin_explorer_openfile_error());
                    }

                    return true;
                },
                TitleToolTip = Localize.plugin_explorer_plugin_ToolTipOpenContainingFolder(),
                SubTitleToolTip = filePath,
                SubTitleToolTipProvider = Settings.DisplayMoreInformationInToolTip
                    ? () => GetFileMoreInfoTooltip(filePath)
                    : null,
                ContextData = new SearchResult { Type = ResultType.File, FullPath = filePath, WindowsIndexed = windowsIndexed }
            };
            return result;
        }

        private static bool IsMedia(ReadOnlySpan<char> extension)
        {
            if (extension.IsEmpty)
                return false;

            return MediaExtensionSet.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extension);
        }

        internal static Action<string, string, bool> OpenFileInvoker { get; set; } = OpenFileCore;

        internal static void OpenFile(string filePath, string workingDir = "", bool asAdmin = false)
        {
            IncrementEverythingRunCounterIfNeeded(filePath);
            var invoker = OpenFileInvoker;
            _ = Task.Run(() =>
            {
                try
                {
                    invoker(filePath, workingDir, asAdmin);
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    // ERROR_CANCELLED: the user dismissed the UAC prompt.
                }
                catch (Exception ex)
                {
                    var title = SafeLocalize(Localize.plugin_explorer_openfile_error, "Failed to open file");
                    ShowMsgErrorSafe(title, ex.Message);
                    LogErrorSafe($"Failed to open file {filePath}", ex);
                }
            });
        }

        private static void OpenFileCore(string filePath, string workingDir, bool asAdmin)
        {
            if (!FilesFolders.FileExists(filePath))
            {
                var notFoundMessage = SafeLocalize(
                    () => Localize.plugin_explorer_file_not_found(filePath),
                    $"File not found: {filePath}");
                var errorTitle = SafeLocalize(Localize.plugin_explorer_openfile_error, "Failed to open file");
                ShowMsgErrorSafe(errorTitle, notFoundMessage);
                LogErrorSafe($"Failed to open missing file {filePath}");
                return;
            }

            FilesFolders.OpenFile(
                filePath,
                workingDir,
                asAdmin,
                str =>
                {
                    var errorTitle = SafeLocalize(Localize.plugin_explorer_openfile_error, "Failed to open file");
                    ShowMsgErrorSafe(errorTitle, str);
                    return System.Windows.MessageBoxResult.OK;
                });
        }

        private static void OpenFolder(string folderPath, string fileNameOrFilePath = null)
        {
            IncrementEverythingRunCounterIfNeeded(folderPath);
            Context.API.OpenDirectory(folderPath, fileNameOrFilePath);
        }

        private static void IncrementEverythingRunCounterIfNeeded(string fileOrFolder)
        {
            if (Settings is { EverythingEnabled: true, EverythingEnableRunCount: true })
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Settings.EverythingManagerInstance.IncrementRunCounterAsync(fileOrFolder).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        LogErrorSafe($"Failed to increment Everything run count for {fileOrFolder}", ex);
                    }
                });
            }
        }

        private static string SafeLocalize(Func<string> localize, string fallback)
        {
            try
            {
                return (Main.Context?.API != null ? localize() : null) ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }

        private static void ShowMsgErrorSafe(string title, string subTitle = "")
        {
            try
            {
                Context?.API?.ShowMsgError(title, subTitle);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"Failed to display error notification '{title}': {subTitle}", ex);
            }
        }

        private static void LogErrorSafe(string message, Exception ex = null)
        {
            try
            {
                var detail = ex is null ? message : $"{message}: {ex}";
                Context?.API?.LogError(ClassName, detail);
            }
            catch
            {
                // Ignore logging failures in fire-and-forget background tasks.
            }
        }

        private const int MaxTooltipCacheEntries = 512;
        private const long TooltipCacheTtlMs = 10_000;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Tick, string Tooltip)> _tooltipCache =
            new(StringComparer.OrdinalIgnoreCase);

        internal static void ClearTooltipCache() => _tooltipCache.Clear();

        private static string BuildTooltipCacheKey(string kind, string path) =>
            $"{kind}|{Settings.PreviewPanelDateFormat}|{Settings.PreviewPanelTimeFormat}|{Settings.ShowFileAgeInPreviewPanel}|{path}";

        private static bool TryGetCachedTooltip(string key, out string tooltip)
        {
            if (_tooltipCache.TryGetValue(key, out var entry)
                && Environment.TickCount64 - entry.Tick < TooltipCacheTtlMs)
            {
                tooltip = entry.Tooltip;
                return true;
            }

            tooltip = null;
            return false;
        }

        private static void StoreCachedTooltip(string key, string tooltip)
        {
            if (_tooltipCache.Count >= MaxTooltipCacheEntries)
            {
                _tooltipCache.Clear();
            }

            _tooltipCache[key] = (Environment.TickCount64, tooltip);
        }

        private static string GetFileMoreInfoTooltip(string filePath)
        {
            var cacheKey = BuildTooltipCacheKey("F", filePath);
            if (TryGetCachedTooltip(cacheKey, out var cached))
            {
                return cached;
            }

            try
            {
                var info = new FileInfo(filePath);
                string tooltip;
                if (!info.Exists)
                {
                    var unknown = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                    tooltip = Localize.plugin_explorer_plugin_tooltip_more_info(filePath, unknown, unknown, unknown, Environment.NewLine);
                }
                else
                {
                    var fileSize = ToReadableSize(info.Length, 2);
                    var fileCreatedAt = PreviewPanel.FormatTimestamp(info.CreationTime, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel);
                    var fileModifiedAt = PreviewPanel.FormatTimestamp(info.LastWriteTime, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel);
                    tooltip = Localize.plugin_explorer_plugin_tooltip_more_info(filePath, fileSize, fileCreatedAt, fileModifiedAt, Environment.NewLine);
                }

                StoreCachedTooltip(cacheKey, tooltip);
                return tooltip;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Context?.API?.LogDebug(ClassName, $"Unable to read file tooltip metadata for {filePath}: {e.Message}");
                return filePath;
            }
            catch (Exception e)
            {
                Context?.API?.LogException(ClassName, $"Failed to load tooltip for {filePath}", e);
                return filePath;
            }
        }

        private static string GetFolderMoreInfoTooltip(string folderPath)
        {
            var cacheKey = BuildTooltipCacheKey("D", folderPath);
            if (TryGetCachedTooltip(cacheKey, out var cached))
            {
                return cached;
            }

            try
            {
                var info = new System.IO.DirectoryInfo(folderPath);
                string tooltip;
                if (!info.Exists)
                {
                    var unknown = Localize.plugin_explorer_plugin_tooltip_more_info_unknown();
                    tooltip = Localize.plugin_explorer_plugin_tooltip_more_info(folderPath, unknown, unknown, unknown, Environment.NewLine);
                }
                else
                {
                    var folderSize = PreviewPanel.GetFastFolderSize(Settings, folderPath);
                    var folderCreatedAt = PreviewPanel.FormatTimestamp(info.CreationTime, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel);
                    var folderModifiedAt = PreviewPanel.FormatTimestamp(info.LastWriteTime, Settings.PreviewPanelDateFormat, Settings.PreviewPanelTimeFormat, Settings.ShowFileAgeInPreviewPanel);
                    tooltip = Localize.plugin_explorer_plugin_tooltip_more_info(folderPath, folderSize, folderCreatedAt, folderModifiedAt, Environment.NewLine);
                }

                StoreCachedTooltip(cacheKey, tooltip);
                return tooltip;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Context?.API?.LogDebug(ClassName, $"Unable to read folder tooltip metadata for {folderPath}: {e.Message}");
                return folderPath;
            }
            catch (Exception e)
            {
                Context?.API?.LogException(ClassName, $"Failed to load tooltip for {folderPath}", e);
                return folderPath;
            }
        }

        private static string GetVolumeMoreInfoTooltip(string volumePath, string freespace, string totalspace)
        {
            return Localize.plugin_explorer_plugin_tooltip_more_info_volume(volumePath, freespace, totalspace, Environment.NewLine);
        }

        private static readonly HashSet<string> MediaExtensionSet = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".png", ".avi", ".mkv", ".bmp", ".gif", ".wmv", ".mp3", ".flac", ".mp4",
            ".m4a", ".m4v", ".heic", ".mov", ".flv", ".webm"
        };
    }

    public enum ResultType
    {
        Volume,
        Folder,
        File
    }
}
