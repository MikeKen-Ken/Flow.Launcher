using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Flow.Launcher.Plugin.Explorer.Search.Everything
{
    public interface IEverythingApi
    {
        Task CheckAvailableAsync(CancellationToken token = default);
        IAsyncEnumerable<SearchResult> SearchAsync(EverythingSearchOption option, CancellationToken token = default);
        Task IncrementRunCounterAsync(string fileOrFolder);
        bool IsFastSortOption(EverythingSortOption sortOption);
        bool TryGetFolderSize(string folderPath, out ulong size)
        {
            size = 0;
            return false;
        }
    }
}
