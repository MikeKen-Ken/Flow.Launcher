using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using Flow.Launcher.Plugin.Program.Programs;
using Flow.Launcher.Plugin.Program.Views;
using Flow.Launcher.Plugin.Program.Views.Models;
using Flow.Launcher.Plugin.SharedCommands;
using Microsoft.Extensions.Caching.Memory;
using Path = System.IO.Path;

namespace Flow.Launcher.Plugin.Program
{
    public class Main : ISettingProvider, IAsyncPlugin, IPluginI18n, IContextMenu, IAsyncReloadable, IDisposable
    {
        private static readonly string ClassName = nameof(Main);

        private const string Win32CacheName = "Win32";
        private const string UwpCacheName = "UWP";

        internal static List<Win32> _win32s { get; private set; }
        internal static List<UWPApp> _uwps { get; private set; }
        internal static Settings _settings { get; private set; }

        internal static SemaphoreSlim _win32sLock = new(1, 1);
        internal static SemaphoreSlim _uwpsLock = new(1, 1);

        internal static PluginInitContext Context { get; private set; }

        private static readonly Lock _lastIndexTimeLock = new();

        private static readonly List<Result> emptyResults = [];

        private static readonly MemoryCacheOptions cacheOptions = new() { SizeLimit = 1560 };
        private static MemoryCache cache = new(cacheOptions);

        private static readonly string[] commonUninstallerNames =
        {
            "uninst.exe",
            "unins000.exe",
            "uninst000.exe",
            "uninstall.exe"
        };
        private static readonly string[] commonUninstallerPrefixs =
        {
            "uninstall",//en
            "卸载",//zh-cn
            "卸載",//zh-tw
            "видалити",//uk-UA
            "удалить",//ru
            "désinstaller",//fr
            "アンインストール",//ja
            "deïnstalleren",//nl
            "odinstaluj",//pl
            "afinstallere",//da
            "deinstallieren",//de
            "삭제",//ko
            "деинсталирај",//sr
            "desinstalar",//pt-pt
            "desinstalar",//pt-br
            "desinstalar",//es
            "desinstalar",//es-419
            "disinstallare",//it
            "avinstallere",//nb-NO
            "odinštalovať",//sk
            "kaldır",//tr
            "odinstalovat",//cs
            "إلغاء التثبيت",//ar
            "gỡ bỏ",//vi-vn
            "הסרה"//he
        };
        private const string ExeUninstallerSuffix = ".exe";
        private const string InkUninstallerSuffix = ".lnk";

        private static readonly string WindowsAppPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");

        public async Task<List<Result>> QueryAsync(Query query, CancellationToken token)
        {
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        var currentCache = cache;
                        return await currentCache.GetOrCreateAsync(query.Search, async entry =>
                        {
                            var resultList = await Task.Run(async () =>
                            {
                                // Preparing win32 programs
                                List<Win32> win32s;
                                bool win32LockAcquired = false;
                                try
                                {
                                    await _win32sLock.WaitAsync(token);
                                    win32LockAcquired = true;
                                    win32s = [.. _win32s];
                                }
                                finally
                                {
                                    // Only release the lock if it was acquired
                                    if (win32LockAcquired) _win32sLock.Release();
                                }

                                // Preparing UWP programs
                                List<UWPApp> uwps;
                                bool uwpsLockAcquired = false;
                                try
                                {
                                    await _uwpsLock.WaitAsync(token);
                                    uwpsLockAcquired = true;
                                    uwps = [.. _uwps];
                                }
                                finally
                                {
                                    // Only release the lock if it was acquired
                                    if (uwpsLockAcquired) _uwpsLock.Release();
                                }

                                // Start querying programs
                                // Collect all UWP Windows app directories
                                var uwpsDirectories = _settings.HideDuplicatedWindowsApp ? uwps
                                    .Where(uwp => !string.IsNullOrEmpty(uwp.Location)) // Exclude invalid paths
                                    .Where(uwp => uwp.Location.StartsWith(WindowsAppPath, StringComparison.OrdinalIgnoreCase)) // Keep system apps
                                    .Select(uwp => uwp.Location.TrimEnd('\\')) // Remove trailing slash
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .ToArray() : null;

                                var isEmptySearch = string.IsNullOrEmpty(query.Search);
                                var totalCount = win32s.Count + uwps.Count;
                                if (totalCount < 2000)
                                {
                                    var matches = new List<Result>(Math.Min(totalCount, 32));
                                    for (var i = 0; i < win32s.Count; i++)
                                    {
                                        token.ThrowIfCancellationRequested();
                                        var p = win32s[i];
                                        if (!p.Enabled || !HideUninstallersFilter(p) || !HideDuplicatedWindowsAppFilter(p, uwpsDirectories))
                                            continue;

                                        var r = p.Result(query.Search, Context.API);
                                        if (r != null && (isEmptySearch || r.Score > 0))
                                            matches.Add(r);
                                    }

                                    for (var i = 0; i < uwps.Count; i++)
                                    {
                                        token.ThrowIfCancellationRequested();
                                        var p = uwps[i];
                                        if (!p.Enabled)
                                            continue;

                                        var r = p.Result(query.Search, Context.API);
                                        if (r != null && (isEmptySearch || r.Score > 0))
                                            matches.Add(r);
                                    }

                                    return matches;
                                }

                                return win32s.Cast<IProgram>()
                                    .Concat(uwps)
                                    .AsParallel()
                                    .WithCancellation(token)
                                    .Where(HideUninstallersFilter)
                                    .Where(p => HideDuplicatedWindowsAppFilter(p, uwpsDirectories))
                                    .Where(p => p.Enabled)
                                    .Select(p => p.Result(query.Search, Context.API))
                                    .Where(r => isEmptySearch || r?.Score > 0)
                                    .ToList();
                            }, token);

                            resultList = resultList.Count != 0 ? resultList : emptyResults;

                            entry.SetSize(Math.Max(1, resultList.Count));
                            entry.SetSlidingExpiration(TimeSpan.FromHours(8));

                            return resultList;
                        });
                    }
                    catch (ObjectDisposedException) when (attempt == 0 && !token.IsCancellationRequested)
                    {
                        // Cache was swapped and disposed during an in-flight query; retry against the new cache.
                    }
                }

                return emptyResults;
            }
            catch (OperationCanceledException)
            {
                return emptyResults;
            }
            catch (ObjectDisposedException)
            {
                return emptyResults;
            }
        }

        private bool HideUninstallersFilter(IProgram program)
        {
            if (!_settings.HideUninstallers) return true;
            return program is not Win32 win32 || !win32.IsUninstaller;
        }

        internal static bool ComputeIsUninstaller(Win32 win32)
        {
            if (win32 == null) return false;

            // First check the executable path
            var fileName = Path.GetFileName(win32.ExecutablePath.AsSpan());
            if (!fileName.IsEmpty)
            {
                // For cases when the uninstaller is named like "uninst.exe"
                foreach (var name in commonUninstallerNames)
                {
                    if (fileName.Equals(name, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // For cases when the uninstaller is named like "Uninstall Program Name.exe"
                if (fileName.EndsWith(ExeUninstallerSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var prefix in commonUninstallerPrefixs)
                    {
                        if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }

            // Second check the lnk path
            if (!string.IsNullOrEmpty(win32.LnkResolvedPath))
            {
                var inkFileName = Path.GetFileName(win32.FullPath.AsSpan());
                if (inkFileName.EndsWith(InkUninstallerSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    // For cases when the uninstaller is named like "Uninstall Program Name.lnk"
                    foreach (var prefix in commonUninstallerPrefixs)
                    {
                        if (inkFileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }

            return false;
        }

        private static bool HideDuplicatedWindowsAppFilter(IProgram program, string[] uwpsDirectories)
        {
            if (uwpsDirectories == null || uwpsDirectories.Length == 0) return true;
            if (program is UWPApp) return true;

            var location = program.Location.AsSpan().TrimEnd('\\'); // Ensure trailing slash
            if (location.IsEmpty)
                return true; // Keep if location is invalid

            if (!location.StartsWith(WindowsAppPath, StringComparison.OrdinalIgnoreCase))
                return true; // Keep if not a Windows app

            // Check if the any Win32 executable directory contains UWP Windows app location matches 
            foreach (var uwpDirectory in uwpsDirectories)
            {
                if (location.StartsWith(uwpDirectory, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        public async Task InitAsync(PluginInitContext context)
        {
            Context = context;

            _settings = context.API.LoadSettingJsonStorage<Settings>();

            var _win32sCount = 0;
            var _uwpsCount = 0;
            await Context.API.StopwatchLogInfoAsync(ClassName, "Preload programs cost", async () =>
            {
                var pluginCacheDirectory = Context.CurrentPluginMetadata.PluginCacheDirectoryPath;
                FilesFolders.ValidateDirectory(pluginCacheDirectory);

                static void MoveFile(string sourcePath, string destinationPath)
                {
                    if (!File.Exists(sourcePath))
                    {
                        return;
                    }

                    if (File.Exists(destinationPath))
                    {
                        try
                        {
                            File.Delete(sourcePath);
                        }
                        catch (Exception)
                        {
                            // Ignore, we will handle next time we start the plugin
                        }
                        return;
                    }

                    var destinationDirectory = Path.GetDirectoryName(destinationPath);
                    if (!Directory.Exists(destinationDirectory) && (!string.IsNullOrEmpty(destinationDirectory)))
                    {
                        try
                        {
                            Directory.CreateDirectory(destinationDirectory);
                        }
                        catch (Exception)
                        {
                            // Ignore, we will handle next time we start the plugin
                        }
                    }
                    try
                    {
                        File.Move(sourcePath, destinationPath);
                    }
                    catch (Exception)
                    {
                        // Ignore, we will handle next time we start the plugin
                    }
                }

                // If plugin cache directory is this: D:\\Data\\Cache\\Plugins\\Flow.Launcher.Plugin.Program
                // then the parent directory is: D:\\Data\\Cache
                // So we can use the parent of the parent directory to get the cache directory path
                var directoryInfo = new DirectoryInfo(pluginCacheDirectory);
                var cacheDirectory = directoryInfo.Parent?.Parent?.FullName;
                // Move old cache files to the new cache directory if cache directory exists
                if (!string.IsNullOrEmpty(cacheDirectory))
                {
                    var oldWin32CacheFile = Path.Combine(cacheDirectory, $"{Win32CacheName}.cache");
                    var newWin32CacheFile = Path.Combine(pluginCacheDirectory, $"{Win32CacheName}.cache");
                    MoveFile(oldWin32CacheFile, newWin32CacheFile);
                    var oldUWPCacheFile = Path.Combine(cacheDirectory, $"{UwpCacheName}.cache");
                    var newUWPCacheFile = Path.Combine(pluginCacheDirectory, $"{UwpCacheName}.cache");
                    MoveFile(oldUWPCacheFile, newUWPCacheFile);
                }

                await _win32sLock.WaitAsync();
                try
                {
                    _win32s = await context.API.LoadCacheBinaryStorageAsync(Win32CacheName, pluginCacheDirectory, new List<Win32>());
                    for (var i = 0; i < _win32s.Count; i++)
                    {
                        _win32s[i].IsUninstaller = ComputeIsUninstaller(_win32s[i]);
                    }
                    _win32sCount = _win32s.Count;
                }
                finally
                {
                    _win32sLock.Release();
                }

                await _uwpsLock.WaitAsync();
                try
                {
                    _uwps = await context.API.LoadCacheBinaryStorageAsync(UwpCacheName, pluginCacheDirectory, new List<UWPApp>());
                    _uwpsCount = _uwps.Count;
                }
                finally
                {
                    _uwpsLock.Release();
                }
            });
            Context.API.LogInfo(ClassName, $"Number of preload win32 programs <{_win32sCount}>");
            Context.API.LogInfo(ClassName, $"Number of preload uwps <{_uwpsCount}>");

            var cacheEmpty = _win32sCount == 0 || _uwpsCount == 0;

            bool needReindex;
            lock (_lastIndexTimeLock)
            {
                needReindex = _settings.LastIndexTime.AddHours(30) < DateTime.Now;
            }
            if (cacheEmpty || needReindex)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await IndexProgramsAsync().ConfigureAwait(false);
                        WatchProgramUpdate();
                    }
                    catch (Exception e)
                    {
                        Context?.API?.LogError(ClassName, $"Failed to index programs during initialization: {e}");
                    }
                });
            }
            else
            {
                WatchProgramUpdate();
            }

            Context.API.StringMatcherBehaviorChanged += API_StringMatcherBehaviorChanged;

            static void WatchProgramUpdate()
            {
                Win32.WatchProgramUpdate(_settings);
                _ = UWPPackage.WatchPackageChangeAsync();
            }
        }

        private void API_StringMatcherBehaviorChanged(object sender, EventArgs e)
        {
            // The cache holds results that were produced with the previous StringMatcher
            // configuration (for example: case sensitivity, diacritic handling, or scoring
            // rules). When those matcher behaviors change the cached results can become
            // stale or have incorrect scores/ordering. Reset the cache so subsequent
            // queries recompute matches using the updated matcher settings and avoid
            // returning invalid or misleading results.
            ResetCache();
        }

        public static async Task IndexWin32ProgramsAsync(bool resetCache)
        {
            await _win32sLock.WaitAsync();
            try
            {
                var win32S = Win32.All(_settings);
                _win32s.Clear();
                foreach (var win32 in win32S)
                {
                    win32.IsUninstaller = ComputeIsUninstaller(win32);
                    _win32s.Add(win32);
                }
                if (resetCache)
                {
                    ResetCache();
                }
                await Context.API.SaveCacheBinaryStorageAsync<List<Win32>>(Win32CacheName, Context.CurrentPluginMetadata.PluginCacheDirectoryPath);
                lock (_lastIndexTimeLock)
                {
                    _settings.LastIndexTime = DateTime.Now;
                }
            }
            catch (Exception e)
            {
                Context?.API?.LogError(ClassName, $"Failed to index Win32 programs: {e}");
            }
            finally
            {
                _win32sLock.Release();
            }
        }

        public static async Task IndexUwpProgramsAsync(bool resetCache)
        {
            await _uwpsLock.WaitAsync();
            try
            {
                var uwps = UWPPackage.All(_settings);
                _uwps.Clear();
                foreach (var uwp in uwps)
                {
                    _uwps.Add(uwp);
                }
                if (resetCache)
                {
                    ResetCache();
                }
                await Context.API.SaveCacheBinaryStorageAsync<List<UWPApp>>(UwpCacheName, Context.CurrentPluginMetadata.PluginCacheDirectoryPath);
                lock (_lastIndexTimeLock)
                {
                    _settings.LastIndexTime = DateTime.Now;
                }
            }
            catch (Exception e)
            {
                Context?.API?.LogError(ClassName, $"Failed to index Uwp programs: {e}");
            }
            finally
            {
                _uwpsLock.Release();
            }
        }

        public static async Task IndexProgramsAsync()
        {
            var win32Task = Task.Run(async () =>
            {
                await Context.API.StopwatchLogInfoAsync(ClassName, "Win32Program index cost", () => IndexWin32ProgramsAsync(resetCache: true));
            });

            var uwpTask = Task.Run(async () =>
            {
                await Context.API.StopwatchLogInfoAsync(ClassName, "UWPProgram index cost", () => IndexUwpProgramsAsync(resetCache: true));
            });

            await Task.WhenAll(win32Task, uwpTask).ConfigureAwait(false);
        }

        internal static void ResetCache()
        {
            var newCache = new MemoryCache(cacheOptions);

            // Atomically swap and get the previous cache instance, avoids double-dispose/lost-assignment race
            // where each caller receives a distinct prior instance to dispose.
            var oldCache = Interlocked.Exchange(ref cache, newCache);

            if (oldCache != null)
            {
                // Clear entries immediately without synchronous disposal so in-flight queries finish cleanly.
                oldCache.Compact(1.0);
                _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
                {
                    try
                    {
                        oldCache.Dispose();
                    }
                    catch (Exception e)
                    {
                        Context?.API?.LogError(ClassName, $"Failed to dispose old program cache: {e}");
                    }
                });
            }
        }

        public Control CreateSettingPanel()
        {
            return new ProgramSetting(Context, _settings);
        }

        public string GetTranslatedPluginTitle()
        {
            return Context.API.GetTranslation("flowlauncher_plugin_program_plugin_name");
        }

        public string GetTranslatedPluginDescription()
        {
            return Context.API.GetTranslation("flowlauncher_plugin_program_plugin_description");
        }

        public List<Result> LoadContextMenus(Result selectedResult)
        {
            if (selectedResult.ContextData is not IProgram program)
            {
                return [];
            }

            var menuOptions = program.ContextMenus(Context.API);

            menuOptions.Add(
                new Result
                {
                    Title = Context.API.GetTranslation("flowlauncher_plugin_program_disable_program"),
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "program.disable",
                        Label = Context.API.GetTranslation("flowlauncher_plugin_program_disable_program"),
                        Kind = HistoryActionKind.Destructive,
                        ReplayMode = HistoryReplayMode.ShowQuery
                    },
                    Action = c =>
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var disabled = await DisableProgramAsync(program);
                                if (disabled)
                                {
                                    ResetCache();
                                    Context.API.ShowMsg(
                                        Context.API.GetTranslation("flowlauncher_plugin_program_disable_dlgtitle_success"),
                                        Context.API.GetTranslation(
                                            "flowlauncher_plugin_program_disable_dlgtitle_success_message"));
                                }
                                Context.API.ReQuery();
                            }
                            catch (Exception e)
                            {
                                Context?.API?.LogError(ClassName, $"Failed to disable program: {e}");
                            }
                        });
                        return false;
                    },
                    IcoPath = "Images/disable.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xece4"),
                }
            );

            return menuOptions;
        }

        private static async Task<bool> DisableProgramAsync(IProgram programToDelete)
        {
            if (_settings.DisabledProgramSources.Any(x => x.UniqueIdentifier == programToDelete.UniqueIdentifier))
            {
                return false;
            }

            await _uwpsLock.WaitAsync();
            try
            {
                var program = _uwps.FirstOrDefault(x => x.UniqueIdentifier == programToDelete.UniqueIdentifier);
                if (program != null)
                {
                    program.Enabled = false;
                    _settings.DisabledProgramSources.Add(new ProgramSource(program));
                    // Reindex UWP programs
                    _ = Task.Run(() => IndexUwpProgramsAsync(resetCache: false));
                    return true;
                }
            }
            finally
            {
                _uwpsLock.Release();
            }

            await _win32sLock.WaitAsync();
            try
            {
                var program = _win32s.FirstOrDefault(x => x.UniqueIdentifier == programToDelete.UniqueIdentifier);
                if (program != null)
                {
                    program.Enabled = false;
                    _settings.DisabledProgramSources.Add(new ProgramSource(program));
                    // Reindex Win32 programs
                    _ = Task.Run(() => IndexWin32ProgramsAsync(resetCache: false));
                    return true;
                }
            }
            finally
            {
                _win32sLock.Release();
            }

            return false;
        }

        /// <summary>
        /// Checks that an indexed program still exists (it may have been uninstalled or deleted after indexing).
        /// If it is gone, an error message is shown immediately and false is returned, so the caller can
        /// avoid hiding and resetting the main window for a launch that can never succeed.
        /// </summary>
        internal static Func<string, bool, bool> ProgramExistsChecker { get; set; } =
            static (path, isDirectory) => isDirectory ? Directory.Exists(path) : File.Exists(path);

        public static bool EnsureProgramExists(string path, bool isDirectory = false)
        {
            if (!string.IsNullOrEmpty(path) && ProgramExistsChecker(path, isDirectory))
            {
                return true;
            }

            var title = Context.API.GetTranslation("flowlauncher_plugin_program_disable_dlgtitle_error");
            var message = string.Format(Context.API.GetTranslation("flowlauncher_plugin_program_run_failed"), path);
            Context.API.ShowMsgError(title, message);
            return false;
        }

        public static void StartProcess(Func<ProcessStartInfo, Process> runProcess, ProcessStartInfo info)
        {
            try
            {
                using var _ = runProcess(info);
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                // ERROR_CANCELLED: the user dismissed the UAC prompt.
            }
            catch (Exception e)
            {
                var api = Context?.API;
                if (api != null)
                {
                    var title = api.GetTranslation("flowlauncher_plugin_program_disable_dlgtitle_error");
                    var message = string.Format(api.GetTranslation("flowlauncher_plugin_program_run_failed"),
                        info?.FileName);
                    api.ShowMsgError(title, message);
                    api.LogError(ClassName, $"Failed to start program '{info?.FileName}': {e}");
                }
            }
        }

        public async Task ReloadDataAsync()
        {
            await IndexProgramsAsync();
        }

        public void Dispose()
        {
            Context.API.StringMatcherBehaviorChanged -= API_StringMatcherBehaviorChanged;
            Win32.Dispose();
        }
    }
}
