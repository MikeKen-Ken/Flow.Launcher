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
            var currentApi = api ?? throw new InvalidOperationException("Everything API is not initialized.");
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
                        throw WrapEngineNotAvailableException(ex);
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
            lock (_syncRoot)
            {
                if (string.IsNullOrEmpty(_sdkDirectory))
                    return;

                if (api is IDisposable disposable)
                    disposable.Dispose();

                api = null;
                InitializeApiCoreLocked(_sdkDirectory);
                isApiInitialized = true;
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
            return api?.TryGetFolderSize(folderPath, out size) ?? false;
        }

        private async Task EnsureAvailableAsync(CancellationToken token)
        {
            try
            {
                await api.CheckAvailableAsync(token);
            }
            catch (OperationCanceledException)
            {
                // ignore, the search was cancelled
            }
            catch (Exception ex) when (IsAvailabilityException(ex))
            {
                throw WrapEngineNotAvailableException(ex);
            }
        }

        internal static bool IsAvailabilityException(Exception exception) =>
            exception is Exceptions.IPCErrorException ||
            exception is DllNotFoundException ||
            exception is EntryPointNotFoundException;

        internal EngineNotAvailableException WrapEngineNotAvailableException(Exception exception)
        {
            var engineName = Enum.GetName(Settings.IndexSearchEngineOption.Everything)!;

            if (exception is Exceptions.IPCErrorException && api is LegacyEverythingApi)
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
                Constants.GeneralSearchErrorImagePath,
                Localize.flowlauncher_plugin_everything_sdk_issue());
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
            catch (Exception e)
            {
                Main.Context.API.ShowMsgError(Localize.flowlauncher_plugin_everything_install_issue());
                Main.Context.API.LogException(nameof(EverythingSearchManager), "Failed to install Everything", e);
                return false;
            }
        }

        public bool IsFastSortOption(EverythingSortOption sortOption) => api.IsFastSortOption(sortOption);

        public Task IncrementRunCounterAsync(string fileOrFolder) => api.IncrementRunCounterAsync(fileOrFolder);

        /// <summary>
        /// Disposes the underlying Everything API instance if it implements <see cref="IDisposable"/>.
        /// </summary>
        public void Dispose()
        {
            lock (_syncRoot)
            {
                if (api is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
    }
}
