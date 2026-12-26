using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace Flow.Launcher.Infrastructure.Storage
{
    /// <summary>
    /// Provides process-wide per-path serialization and short retry backoff for transient
    /// Windows file sharing violations across storage instances.
    /// </summary>
    internal static class StorageFileIo
    {
        private const int DefaultMaxAttempts = 7;
        private static readonly int[] RetryDelaysMs = [10, 20, 40, 80, 160, 320];
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileLocks =
            new(StringComparer.OrdinalIgnoreCase);

        internal static SemaphoreSlim GetFileLock(string filePath)
        {
            var normalizedPath = NormalizePath(filePath);
            return FileLocks.GetOrAdd(normalizedPath, static _ => new SemaphoreSlim(1, 1));
        }

        private static string NormalizePath(string filePath)
        {
            try
            {
                return Path.GetFullPath(filePath);
            }
            catch
            {
                return filePath;
            }
        }

        private static bool IsTransientIoException(System.Exception ex) =>
            ex is (IOException or UnauthorizedAccessException)
            and not FileNotFoundException
            and not DirectoryNotFoundException;

        private static int GetRetryDelayMs(int attemptIndex) =>
            attemptIndex < RetryDelaysMs.Length ? RetryDelaysMs[attemptIndex] : RetryDelaysMs[^1];

        internal static void ExecuteWithRetry(Action action, int maxAttempts = DefaultMaxAttempts)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (System.Exception ex) when (attempt + 1 < maxAttempts && IsTransientIoException(ex))
                {
                    Thread.Sleep(GetRetryDelayMs(attempt));
                }
            }
        }

        internal static T ExecuteWithRetry<T>(Func<T> action, int maxAttempts = DefaultMaxAttempts)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (System.Exception ex) when (attempt + 1 < maxAttempts && IsTransientIoException(ex))
                {
                    Thread.Sleep(GetRetryDelayMs(attempt));
                }
            }
        }

        internal static async Task ExecuteWithRetryAsync(Func<Task> action, int maxAttempts = DefaultMaxAttempts)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await action().ConfigureAwait(false);
                    return;
                }
                catch (System.Exception ex) when (attempt + 1 < maxAttempts && IsTransientIoException(ex))
                {
                    await Task.Delay(GetRetryDelayMs(attempt)).ConfigureAwait(false);
                }
            }
        }

        internal static async Task<T> ExecuteWithRetryAsync<T>(Func<Task<T>> action, int maxAttempts = DefaultMaxAttempts)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return await action().ConfigureAwait(false);
                }
                catch (System.Exception ex) when (attempt + 1 < maxAttempts && IsTransientIoException(ex))
                {
                    await Task.Delay(GetRetryDelayMs(attempt)).ConfigureAwait(false);
                }
            }
        }

        internal static FileStream OpenReadShared(string path) =>
            new(
                path,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    Options = FileOptions.SequentialScan
                });

        internal static FileStream OpenReadSharedOverlapped(string path) =>
            new(
                path,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });

        internal static string ReadAllTextShared(string path)
        {
            using var stream = OpenReadShared(path);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        internal static async Task<string> ReadAllTextSharedAsync(string path)
        {
            await using var stream = OpenReadSharedOverlapped(path);
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        internal static byte[] ReadAllBytesShared(string path)
        {
            using var stream = OpenReadShared(path);
            using var memory = new MemoryStream(stream.CanSeek && stream.Length is > 0 and <= int.MaxValue ? (int)stream.Length : 0);
            stream.CopyTo(memory);
            return memory.ToArray();
        }
    }
}
