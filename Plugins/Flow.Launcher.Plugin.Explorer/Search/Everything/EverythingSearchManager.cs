using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Plugin.Explorer.Exceptions;
using Flow.Launcher.Plugin.Explorer.Search.IProvider;

namespace Flow.Launcher.Plugin.Explorer.Search.Everything
{
    public class EverythingSearchManager : IIndexProvider, IContentIndexProvider, IPathIndexProvider, IDisposable
    {
        private Settings Settings { get; }
        private readonly Lock _syncRoot = new();
        private bool isApiInitialized;
        private string _sdkDirectory;
        private IEverythingApi api;

        public EverythingSearchManager(Settings settings)
        {
            Settings = settings;
        }

        public IAsyncEnumerable<SearchResult> SearchAsync(string search, CancellationToken token) =>
            SearchAsync(search, matchCase: false, matchWholeWord: false, maxCount: Settings.MaxResult, token);

        public async IAsyncEnumerable<SearchResult> SearchAsync(
            string search,
            bool matchCase,
            bool matchWholeWord,
            int maxCount,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (token.IsCancellationRequested)
                yield break;

            var option = new EverythingSearchOption(search,
                Settings.SortOption,
                MaxCount: maxCount,
                IsFullPathSearch: Settings.EverythingSearchFullPath,
                IsRunCounterEnabled: Settings.EverythingEnableRunCount,
                MatchCase: matchCase,
                MatchWholeWord: matchWholeWord);

            await foreach (var result in ExecuteSearchAsync(option, token))
                yield return result;
        }

        public async IAsyncEnumerable<SearchResult> ContentSearchAsync(string plainSearch, string contentSearch,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (!Settings.EnableEverythingContentSearch)
            {
                await EnsureAvailableAsync(token);

                throw new EngineNotAvailableException(Enum.GetName(Settings.IndexSearchEngineOption.Everything)!,
                    Localize.flowlauncher_plugin_everything_enable_content_search(),
                    Localize.flowlauncher_plugin_everything_enable_content_search_tips(),
                    Constants.EverythingErrorImagePath,
                    _ =>
                    {
                        Settings.EnableEverythingContentSearch = true;
                        return ValueTask.FromResult(true);
                    });
            }

            if (token.IsCancellationRequested)
                yield break;

            var option = new EverythingSearchOption(plainSearch,
                Settings.SortOption,
                IsContentSearch: true,
                ContentSearchKeyword: contentSearch,
                MaxCount: Settings.MaxResult,
                IsFullPathSearch: Settings.EverythingSearchFullPath,
                IsRunCounterEnabled: Settings.EverythingEnableRunCount);

            await foreach (var result in ExecuteSearchAsync(option, token))
                yield return result;
        }

        public async IAsyncEnumerable<SearchResult> EnumerateAsync(string path, string search, bool recursive, [EnumeratorCancellation] CancellationToken token)
        {
            if (token.IsCancellationRequested)
                yield break;

            var option = new EverythingSearchOption(search,
                Settings.SortOption,
                ParentPath: path,
                IsRecursive: recursive,
                MaxCount: Settings.MaxResult,
                IsFullPathSearch: Settings.EverythingSearchFullPath,
                IsRunCounterEnabled: Settings.EverythingEnableRunCount);

            await foreach (var result in ExecuteSearchAsync(option, token))
                yield return result;
        }

        private async IAsyncEnumerable<SearchResult> ExecuteSearchAsync(EverythingSearchOption option, [EnumeratorCancellation] CancellationToken token)
        {
            var currentApi = GetApiSnapshot() ?? throw new InvalidOperationException("Everything API is not initialized.");
            var enumerator = currentApi.SearchAsync(option, token).GetAsyncEnumerator(token);
            try
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync();
                    }
                    catch (OperationCanceledException)
                    {
                        yield break;
                    }
                    catch (Exception ex) when (IsAvailabilityException(ex))
                    {
                        throw WrapEngineNotAvailableException(ex, currentApi);
                    }

                    if (!hasNext)
                        yield break;

                    yield return enumerator.Current;
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }
        }

        public void InitializeApi(string sdkDirectory)
        {
            lock (_syncRoot)
            {
                _sdkDirectory = sdkDirectory;
                if (isApiInitialized)
                    return;

                InitializeApiCoreLocked(sdkDirectory);
                isApiInitialized = true;
            }
        }

        public void ReloadApi()
        {
            IEverythingApi oldApi;
            lock (_syncRoot)
            {
                if (string.IsNullOrEmpty(_sdkDirectory))
                    return;

                oldApi = api;
                api = null;
                InitializeApiCoreLocked(_sdkDirectory);
                isApiInitialized = true;
            }

            if (oldApi is IDisposable disposable)
                disposable.Dispose();
        }

        private IEverythingApi GetApiSnapshot()
        {
            lock (_syncRoot)
            {
                return api;
            }
        }

        private void InitializeApiCoreLocked(string sdkDirectory)
        {
            if (Settings.EnableEverything15Support)
            {
                if (!Everything3ApiDllImport.IsLoaded)
                    Everything3ApiDllImport.Load(sdkDirectory);
            }
            else
            {
                if (!EverythingApiDllImport.IsLoaded)
                    EverythingApiDllImport.Load(sdkDirectory);
            }

            api = Settings.EnableEverything15Support
                ? new EverythingApiV3(Settings.Everything15InstanceName)
                : new LegacyEverythingApi();
        }

        public bool TryGetFolderSize(string folderPath, out ulong size)
        {
            size = 0;
            return GetApiSnapshot()?.TryGetFolderSize(folderPath, out size) ?? false;
        }

        private async Task EnsureAvailableAsync(CancellationToken token)
        {
            var currentApi = GetApiSnapshot() ?? throw new InvalidOperationException("Everything API is not initialized.");
            try
            {
                await currentApi.CheckAvailableAsync(token);
            }
            catch (OperationCanceledException)
            {
                // ignore, the search was cancelled
            }
            catch (Exception ex) when (IsAvailabilityException(ex))
            {
                throw WrapEngineNotAvailableException(ex, currentApi);
            }
        }

        internal static bool IsAvailabilityException(Exception exception) =>
            exception is Exceptions.IPCErrorException ||
            exception is DllNotFoundException ||
            exception is EntryPointNotFoundException;

        internal EngineNotAvailableException WrapEngineNotAvailableException(Exception exception, IEverythingApi currentApi = null)
        {
            var engineName = Enum.GetName(Settings.IndexSearchEngineOption.Everything)!;
            currentApi ??= GetApiSnapshot();

            if (exception is Exceptions.IPCErrorException && currentApi is LegacyEverythingApi)
            {
                return new EngineNotAvailableException(engineName,
                    Localize.flowlauncher_plugin_everything_click_to_launch_or_install(),
                    Localize.flowlauncher_plugin_everything_is_not_running(),
                    Constants.EverythingErrorImagePath,
                    ClickToInstallEverythingAsync);
            }

            if (exception is Exceptions.IPCErrorException)
            {
                return new EngineNotAvailableException(engineName,
                    Localize.flowlauncher_plugin_everything_15_resolution(),
                    Localize.flowlauncher_plugin_everything_15_unavailable(),
                    Constants.EverythingErrorImagePath);
            }

            return new EngineNotAvailableException(engineName,
                Localize.flowlauncher_plugin_everything_architecture_check(),
                Localize.flowlauncher_plugin_everything_sdk_issue(),
                Constants.GeneralSearchErrorImagePath);
        }

        private async ValueTask<bool> ClickToInstallEverythingAsync(ActionContext _)
        {
            try
            {
                var installedPath = await EverythingDownloadHelper.PromptDownloadIfNotInstallAsync(Settings.EverythingInstalledPath, Main.Context.API);

                if (string.IsNullOrEmpty(installedPath))
                {
                    return false;
                }

                Settings.EverythingInstalledPath = installedPath;
                Process.Start(installedPath, "-startup");
                return true;
            }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                return false;
            }
            catch (Exception e)
            {
                Main.Context?.API?.ShowMsgError(Localize.flowlauncher_plugin_everything_install_issue());
                Main.Context?.API?.LogError(nameof(EverythingSearchManager), $"Failed to install Everything: {e}");
                return false;
            }
        }

        public bool IsFastSortOption(EverythingSortOption sortOption) =>
            GetApiSnapshot()?.IsFastSortOption(sortOption) ?? false;

        public Task IncrementRunCounterAsync(string fileOrFolder) =>
            GetApiSnapshot()?.IncrementRunCounterAsync(fileOrFolder) ?? Task.CompletedTask;

        /// <summary>
        /// Disposes the underlying Everything API instance if it implements <see cref="IDisposable"/>.
        /// </summary>
        public void Dispose()
        {
            IEverythingApi currentApi;
            lock (_syncRoot)
            {
                currentApi = api;
                api = null;
                isApiInitialized = false;
            }

            if (currentApi is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
