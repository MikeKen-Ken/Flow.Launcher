using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Plugin.Explorer.Exceptions;
using Flow.Launcher.Plugin.Explorer.Search.Everything.Exceptions;

namespace Flow.Launcher.Plugin.Explorer.Search.Everything
{
    public class EverythingApiV3 : IEverythingApi, IDisposable
    {
        private const int BufferSize = 4096;
        private static readonly TimeSpan SearchSemaphoreTimeout = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan RunCountSemaphoreTimeout = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan FolderSizeSemaphoreTimeout = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan FastSortSemaphoreTimeout = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromMilliseconds(250);

        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private readonly StringBuilder _buffer = new(BufferSize);

        private readonly string _instanceName;
        private IntPtr _client;
        private int _disposeStarted;
        private int _disposed;

        internal Action<IntPtr> DestroyClientAction { get; set; } =
            static client => _ = Everything3ApiDllImport.Everything3_DestroyClient(client);

        public EverythingApiV3(string instanceName)
        {
            _instanceName = instanceName;
        }

        const uint EVERYTHING3_PROPERTY_ID_NAME = 0;
        const uint EVERYTHING3_PROPERTY_ID_PATH = 1;
        const uint EVERYTHING3_PROPERTY_ID_SIZE = 2;
        const uint EVERYTHING3_PROPERTY_ID_EXTENSION = 3;
        const uint EVERYTHING3_PROPERTY_ID_TYPE = 4;
        const uint EVERYTHING3_PROPERTY_ID_DATE_MODIFIED = 5;
        const uint EVERYTHING3_PROPERTY_ID_DATE_CREATED = 6;
        const uint EVERYTHING3_PROPERTY_ID_DATE_ACCESSED = 7;
        const uint EVERYTHING3_PROPERTY_ID_ATTRIBUTES = 8;
        const uint EVERYTHING3_PROPERTY_ID_DATE_RECENTLY_CHANGED = 9;
        const uint EVERYTHING3_PROPERTY_ID_RUN_COUNT = 10;
        const uint EVERYTHING3_PROPERTY_ID_DATE_RUN = 11;
        const uint EVERYTHING3_PROPERTY_ID_FILE_LIST_NAME = 12;
        const uint EVERYTHING3_PROPERTY_ID_PATH_AND_NAME = 240;

        const uint EVERYTHING3_ERROR_OUT_OF_MEMORY = 0xE0000001;
        const uint EVERYTHING3_ERROR_IPC_PIPE_NOT_FOUND = 0xE0000002;
        const uint EVERYTHING3_ERROR_DISCONNECTED = 0xE0000003;
        const uint EVERYTHING3_ERROR_INVALID_PARAMETER = 0xE0000004;
        const uint EVERYTHING3_ERROR_PROPERTY_NOT_FOUND = 0xE0000007;
        const uint EVERYTHING3_OK = 0;

        private void CheckEverything3Call(string callName, bool succeeded)
        {
            if (!succeeded)
            {
                Main.Context?.API?.LogDebug(nameof(EverythingApiV3), $"{callName} failed");
                CheckAndThrowExceptionOnErrorFromEverything3();
            }
        }

        public async IAsyncEnumerable<SearchResult> SearchAsync(EverythingSearchOption option, [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var result in SearchCoreAsync(option, token))
                yield return result;
        }

        public async Task CheckAvailableAsync(CancellationToken token = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool entered;
            try
            {
                entered = await _semaphore.WaitAsync(SearchSemaphoreTimeout, token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }

            if (!entered)
                return;

            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                token.ThrowIfCancellationRequested();

                if (!EverythingClientConnected())
                    throw new IPCErrorException();
            }
            finally
            {
                ExitSemaphoreSafe();
            }
        }

        private async IAsyncEnumerable<SearchResult> SearchCoreAsync(EverythingSearchOption option, [EnumeratorCancellation] CancellationToken token)
        {
            if (Volatile.Read(ref _disposed) != 0 || token.IsCancellationRequested)
                yield break;

            var query = EverythingHelper.PrepareQuery(option);
            var preparedOption = query.Option;

            bool entered;
            try
            {
                entered = await _semaphore.WaitAsync(SearchSemaphoreTimeout, token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                yield break;
            }

            if (!entered)
                yield break;

            List<SearchResult> results = null;
            try
            {
                if (Volatile.Read(ref _disposed) == 0 && !token.IsCancellationRequested)
                {
                    if (!EverythingClientConnected())
                        throw new IPCErrorException();

                    results = SearchWithEverything3(preparedOption, query, token);
                }
            }
            finally
            {
                ExitSemaphoreSafe();
            }

            if (results == null || token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                yield break;

            foreach (var result in results)
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    yield break;

                yield return result;
            }
        }

        public async Task IncrementRunCounterAsync(string fileOrFolder)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool entered;
            try
            {
                entered = await _semaphore.WaitAsync(RunCountSemaphoreTimeout);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!entered)
            {
                // If we can't acquire the semaphore within the timeout, we skip incrementing the run count to avoid blocking.
                return;
            }
            try
            {
                if (Volatile.Read(ref _disposed) == 0 && EverythingClientConnected())
                {
                    try
                    {
                        var incremented = Everything3ApiDllImport.Everything3_IncRunCountFromFilenameW(_client, fileOrFolder) != 0;
                        CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_IncRunCountFromFilenameW), incremented);
                    }
                    catch (IPCErrorException)
                    {
                        // Drop the broken connection so the next call reconnects; run counter failures are non-fatal.
                        DestroyEverythingClient(_client);
                    }
                }
            }
            catch (Exception ex)
            {
                Main.Context?.API?.LogDebug(nameof(EverythingApiV3), $"Failed to increment run count: {ex.Message}");
            }
            finally
            {
                ExitSemaphoreSafe();
            }
        }

        public bool TryGetFolderSize(string folderPath, out ulong size)
        {
            size = 0;
            if (string.IsNullOrEmpty(folderPath) || Volatile.Read(ref _disposed) != 0)
                return false;

            bool entered;
            try
            {
                entered = _semaphore.Wait(FolderSizeSemaphoreTimeout);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            if (!entered)
                return false;

            try
            {
                if (Volatile.Read(ref _disposed) != 0 || !EverythingClientConnected())
                    return false;

                var result = Everything3ApiDllImport.Everything3_GetFolderSizeFromFilenameW(_client, folderPath);
                if (result == ulong.MaxValue)
                    return false;

                size = result;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                ExitSemaphoreSafe();
            }
        }

        public bool IsFastSortOption(EverythingSortOption sortOption)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            bool entered;
            try
            {
                entered = _semaphore.Wait(FastSortSemaphoreTimeout);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            if (!entered)
                return false;

            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return false;

                if (!EverythingClientConnected())
                    throw new IPCErrorException();

                if (TryConvertSortOption(sortOption, out var propertyId, out _))
                {
                    var isFastSort = Everything3ApiDllImport.Everything3_IsPropertyFastSort(_client, propertyId);
                    CheckAndThrowExceptionOnErrorFromEverything3();
                    return isFastSort;
                }
            }
            catch (IPCErrorException)
            {
                // Callers rely on IPCErrorException to tell that the Everything service is unavailable.
                DestroyEverythingClient(_client);
                throw;
            }
            finally
            {
                ExitSemaphoreSafe();
            }

            return false;
        }

        private List<SearchResult> SearchWithEverything3(
            EverythingSearchOption option,
            EverythingHelper.PreparedQuery query,
            CancellationToken token)
        {
            IntPtr searchState = IntPtr.Zero;
            IntPtr resultList = IntPtr.Zero;
            var completed = false;
            var includeRunCount = option.IsRunCounterEnabled || option.SortOption == EverythingSortOption.RUN_COUNT_DESCENDING || option.SortOption == EverythingSortOption.RUN_COUNT_ASCENDING;

            try
            {
                if (Volatile.Read(ref _disposed) != 0 || token.IsCancellationRequested)
                    return null;

                searchState = Everything3ApiDllImport.Everything3_CreateSearchState();
                if (searchState == IntPtr.Zero)
                {
                    CheckAndThrowExceptionOnErrorFromEverything3();
                    return null;
                }

                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchRegex),
                    Everything3ApiDllImport.Everything3_SetSearchRegex(searchState, option.UseRegex));
                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchMatchPath),
                    Everything3ApiDllImport.Everything3_SetSearchMatchPath(searchState, option.IsFullPathSearch));
                if (option.MatchCase)
                {
                    CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchMatchCase),
                        Everything3ApiDllImport.Everything3_SetSearchMatchCase(searchState, true));
                }
                if (option.MatchWholeWord)
                {
                    CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchMatchWholeWords),
                        Everything3ApiDllImport.Everything3_SetSearchMatchWholeWords(searchState, true));
                }
                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchTextW),
                    Everything3ApiDllImport.Everything3_SetSearchTextW(searchState, query.SearchText));
                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchHideResultOmissions),
                    Everything3ApiDllImport.Everything3_SetSearchHideResultOmissions(searchState, true));
                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchViewportOffset),
                    Everything3ApiDllImport.Everything3_SetSearchViewportOffset(searchState, (nuint)option.Offset));
                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_SetSearchViewportCount),
                    Everything3ApiDllImport.Everything3_SetSearchViewportCount(searchState, (nuint)option.MaxCount));

                if (TryConvertSortOption(option.SortOption, out var sortPropertyId, out var ascending))
                {
                    if (!Everything3ApiDllImport.Everything3_AddSearchSort(searchState, sortPropertyId, ascending))
                    {
                        // AddSearchSort returning false means the sort was not applied; surface this as an error
                        // even when the native API reports EVERYTHING3_OK, to avoid silently returning unsorted results.
                        throw new InvalidCallException();
                    }
                }

                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_ClearSearchPropertyRequests),
                    Everything3ApiDllImport.Everything3_ClearSearchPropertyRequests(searchState));
                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_AddSearchPropertyRequestHighlighted),
                    Everything3ApiDllImport.Everything3_AddSearchPropertyRequestHighlighted(searchState, EVERYTHING3_PROPERTY_ID_NAME));
                CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_AddSearchPropertyRequest),
                    Everything3ApiDllImport.Everything3_AddSearchPropertyRequest(searchState, EVERYTHING3_PROPERTY_ID_PATH_AND_NAME));
                if (includeRunCount)
                {
                    CheckEverything3Call(nameof(Everything3ApiDllImport.Everything3_AddSearchPropertyRequest),
                        Everything3ApiDllImport.Everything3_AddSearchPropertyRequest(searchState, EVERYTHING3_PROPERTY_ID_RUN_COUNT));
                }
                if (Volatile.Read(ref _disposed) != 0 || token.IsCancellationRequested)
                    return null;

                resultList = Everything3ApiDllImport.Everything3_Search(_client, searchState);
                if (resultList == IntPtr.Zero)
                {
                    CheckAndThrowExceptionOnErrorFromEverything3();
                    return null;
                }

                var resultCount = Everything3ApiDllImport.Everything3_GetResultListViewportCount(resultList);
                var cappedCount = option.MaxCount > 0
                    ? Math.Min(resultCount, (nuint)option.MaxCount)
                    : resultCount;
                var initialCapacity = (int)Math.Min(cappedCount, (nuint)1024);
                var results = new List<SearchResult>(initialCapacity);

                for (nuint idx = 0; idx < cappedCount; ++idx)
                {
                    if (Volatile.Read(ref _disposed) != 0 || token.IsCancellationRequested)
                        break;

                    if (!TryCreateSearchResult(resultList, idx, includeRunCount, out var result))
                        continue;

                    results.Add(result);
                }

                completed = true;
                return results;
            }
            finally
            {
                if (resultList != IntPtr.Zero)
                    _ = Everything3ApiDllImport.Everything3_DestroyResultList(resultList);

                if (searchState != IntPtr.Zero)
                    _ = Everything3ApiDllImport.Everything3_DestroySearchState(searchState);

                // Keep the connection on success or cancellation (frequent while typing); only drop it on failure or disposal.
                if (Volatile.Read(ref _disposed) != 0 || (!completed && !token.IsCancellationRequested))
                    DestroyEverythingClient(_client);
            }
        }

        private bool TryCreateSearchResult(IntPtr resultList, nuint resultIndex, bool includeRunCount, out SearchResult result)
        {
            result = default;

            if (!TryGetResultFullPath(resultList, resultIndex, out var fullPath))
                return false;

            result = new SearchResult
            {
                FullPath = fullPath,
                Type = GetResultType(resultList, resultIndex),
                Score = includeRunCount ? GetResultScore(resultList, resultIndex) : 0,
                HighlightData = GetHighlightData(resultList, resultIndex)
            };

            return true;
        }

        private int GetResultScore(IntPtr resultList, nuint resultIndex)
        {
            var runCount = Everything3ApiDllImport.Everything3_GetResultRunCount(resultList, resultIndex);
            var lastError = Everything3ApiDllImport.Everything3_GetLastError();

            // if there is any error then set score to zero (this also covers PROPERTY_NOT_FOUND when run count is not requested)
            if (lastError != EVERYTHING3_OK)
            {
                Main.Context?.API?.LogDebug(nameof(EverythingApiV3), $"{nameof(Everything3ApiDllImport.Everything3_GetResultRunCount)} failed with error 0x{lastError:X8}");
                return 0;
            }

            // if genuinely a value too large for int then clamp it
            if (runCount > int.MaxValue)
            {
                return int.MaxValue;
            }

            return (int)runCount;
        }

        private bool TryGetResultFullPath(IntPtr resultList, nuint resultIndex, out string fullPath)
        {
            _buffer.Clear();
            var fullPathLength = Everything3ApiDllImport.Everything3_GetResultFullPathNameW(resultList, resultIndex, _buffer, BufferSize);
            if (fullPathLength == 0)
            {
                CheckAndThrowExceptionOnErrorFromEverything3();
                fullPath = string.Empty;
                return false;
            }

            fullPath = _buffer.ToString();
            return !string.IsNullOrEmpty(fullPath);
        }

        private ResultType GetResultType(IntPtr resultList, nuint resultIndex)
        {
            return Everything3ApiDllImport.Everything3_IsFolderResult(resultList, resultIndex)
                ? ResultType.Folder
                : Everything3ApiDllImport.Everything3_IsRootResult(resultList, resultIndex)
                    ? ResultType.Volume
                    : ResultType.File;
        }

        private List<int> GetHighlightData(IntPtr resultList, nuint resultIndex)
        {
            _buffer.Clear();
            var highlightedFileNameLength = Everything3ApiDllImport.Everything3_GetResultPropertyTextHighlightedW(
                resultList,
                resultIndex,
                EVERYTHING3_PROPERTY_ID_NAME,
                _buffer,
                BufferSize);

            return highlightedFileNameLength > 0
                ? EverythingHelper.EverythingHighlightStringToHighlightList(_buffer.ToString())
                : [];
        }

        private bool EverythingClientConnected()
        {
            if (_client != IntPtr.Zero && Everything3ApiDllImport.Everything3_GetMajorVersion(_client) != 0)
                return true;

            DestroyEverythingClient(_client);
            _client = Everything3ApiDllImport.Everything3_ConnectW(_instanceName);

            return _client != IntPtr.Zero;
        }

        private void DestroyEverythingClient(IntPtr client)
        {
            if (client == IntPtr.Zero || client != _client)
                return;

            _client = IntPtr.Zero;
            DestroyClientAction(client);
        }

        private void ExitSemaphoreSafe()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                DestroyEverythingClient(_client);
            }

            ReleaseSemaphoreSafe();
        }

        private void ReleaseSemaphoreSafe()
        {
            try
            {
                _semaphore.Release();
            }
            catch (ObjectDisposedException)
            {
                // Instance was disposed concurrently.
            }
        }

        /// <summary>
        /// Releases the named pipe client handle when the instance is disposed.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
                return;

            Interlocked.Exchange(ref _disposed, 1);

            bool acquired;
            try
            {
                acquired = _semaphore.Wait(DisposeWaitTimeout);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!acquired)
            {
                // A background worker is still inside native code holding _semaphore.
                // Leave _client destruction and _semaphore release to the worker's finally block
                // so we never trigger a native use-after-free or block the UI thread.
                return;
            }

            try
            {
                DestroyEverythingClient(_client);
            }
            finally
            {
                ReleaseSemaphoreSafe();
            }

            _semaphore.Dispose();
        }

        /// <summary>
        /// Covert the old Everything 1.4 sort options in our UI to Everything 3 property ID and sort direction for compatibility.
        /// </summary>
        private static bool TryConvertSortOption(EverythingSortOption sortOption, out uint propertyId, out bool ascending)
        {
            switch (sortOption)
            {
                case EverythingSortOption.NAME_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_NAME;
                    ascending = true;
                    return true;
                case EverythingSortOption.NAME_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_NAME;
                    ascending = false;
                    return true;
                case EverythingSortOption.PATH_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_PATH;
                    ascending = true;
                    return true;
                case EverythingSortOption.PATH_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_PATH;
                    ascending = false;
                    return true;
                case EverythingSortOption.SIZE_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_SIZE;
                    ascending = true;
                    return true;
                case EverythingSortOption.SIZE_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_SIZE;
                    ascending = false;
                    return true;
                case EverythingSortOption.EXTENSION_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_EXTENSION;
                    ascending = true;
                    return true;
                case EverythingSortOption.EXTENSION_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_EXTENSION;
                    ascending = false;
                    return true;
                case EverythingSortOption.TYPE_NAME_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_TYPE;
                    ascending = true;
                    return true;
                case EverythingSortOption.TYPE_NAME_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_TYPE;
                    ascending = false;
                    return true;
                case EverythingSortOption.DATE_CREATED_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_CREATED;
                    ascending = true;
                    return true;
                case EverythingSortOption.DATE_CREATED_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_CREATED;
                    ascending = false;
                    return true;
                case EverythingSortOption.DATE_MODIFIED_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_MODIFIED;
                    ascending = true;
                    return true;
                case EverythingSortOption.DATE_MODIFIED_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_MODIFIED;
                    ascending = false;
                    return true;
                case EverythingSortOption.ATTRIBUTES_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_ATTRIBUTES;
                    ascending = true;
                    return true;
                case EverythingSortOption.ATTRIBUTES_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_ATTRIBUTES;
                    ascending = false;
                    return true;
                case EverythingSortOption.FILE_LIST_FILENAME_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_FILE_LIST_NAME;
                    ascending = true;
                    return true;
                case EverythingSortOption.FILE_LIST_FILENAME_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_FILE_LIST_NAME;
                    ascending = false;
                    return true;
                case EverythingSortOption.RUN_COUNT_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_RUN_COUNT;
                    ascending = true;
                    return true;
                case EverythingSortOption.RUN_COUNT_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_RUN_COUNT;
                    ascending = false;
                    return true;
                case EverythingSortOption.DATE_RECENTLY_CHANGED_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_RECENTLY_CHANGED;
                    ascending = true;
                    return true;
                case EverythingSortOption.DATE_RECENTLY_CHANGED_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_RECENTLY_CHANGED;
                    ascending = false;
                    return true;
                case EverythingSortOption.DATE_ACCESSED_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_ACCESSED;
                    ascending = true;
                    return true;
                case EverythingSortOption.DATE_ACCESSED_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_ACCESSED;
                    ascending = false;
                    return true;
                case EverythingSortOption.DATE_RUN_ASCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_RUN;
                    ascending = true;
                    return true;
                case EverythingSortOption.DATE_RUN_DESCENDING:
                    propertyId = EVERYTHING3_PROPERTY_ID_DATE_RUN;
                    ascending = false;
                    return true;
                default:
                    propertyId = EVERYTHING3_PROPERTY_ID_NAME;
                    ascending = true;
                    return false;
            }
        }

        private void CheckAndThrowExceptionOnErrorFromEverything3()
        {
            switch (Everything3ApiDllImport.Everything3_GetLastError())
            {
                case EVERYTHING3_ERROR_OUT_OF_MEMORY:
                    throw new MemoryErrorException();
                case EVERYTHING3_ERROR_IPC_PIPE_NOT_FOUND:
                case EVERYTHING3_ERROR_DISCONNECTED:
                    throw new IPCErrorException();
                case EVERYTHING3_ERROR_INVALID_PARAMETER:
                    throw new InvalidCallException();
                case EVERYTHING3_ERROR_PROPERTY_NOT_FOUND:
                    throw new ArgumentException("EVERYTHING3_ERROR_PROPERTY_NOT_FOUND");
                case EVERYTHING3_OK:
                    return;
                default:
                    throw new InvalidCallException();
            }
        }
    }
}
