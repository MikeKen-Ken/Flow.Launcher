using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedCommands;
using MemoryPack;

#nullable enable

namespace Flow.Launcher.Infrastructure.Storage
{
    /// <summary>
    /// Storage object using binary data
    /// Normally, it has better performance, but not readable
    /// </summary>
    /// <remarks>
    /// It utilizes MemoryPack, which means the object must be MemoryPackSerializable <see href="https://github.com/Cysharp/MemoryPack"/>
    /// </remarks>
    public class BinaryStorage<T> : ISavable
    {
        private static readonly string ClassName = "BinaryStorage";

        protected T? Data;

        public const string FileSuffix = ".cache";

        protected string FilePath { get; init; } = null!;

        protected string DirectoryPath { get; init; } = null!;

        private SemaphoreSlim GetFileLock() => StorageFileIo.GetFileLock(FilePath);

        // Let the derived class to set the file path
        protected BinaryStorage()
        {
        }

        public BinaryStorage(string filename)
        {
            DirectoryPath = DataLocation.CacheDirectory;
            FilesFolders.ValidateDirectory(DirectoryPath);

            FilePath = Path.Combine(DirectoryPath, $"{filename}{FileSuffix}");
        }

        // Let the old Program plugin get this constructor
        [Obsolete("This constructor is obsolete. Use BinaryStorage(string filename) instead.")]
        public BinaryStorage(string filename, string directoryPath = null!)
        {
            DirectoryPath = directoryPath ?? DataLocation.CacheDirectory;
            FilesFolders.ValidateDirectory(DirectoryPath);

            FilePath = Path.Combine(DirectoryPath, $"{filename}{FileSuffix}");
        }

        public T TryLoad(T defaultData)
        {
            if (Data != null) return Data;

            var fileLock = GetFileLock();
            fileLock.Wait();
            try
            {
                if (Data != null) return Data;

                if (File.Exists(FilePath))
                {
                    var notFound = false;
                    var isEmpty = false;
                    var readFailed = false;
                    T? loaded = default;
                    try
                    {
                        loaded = StorageFileIo.ExecuteWithRetry(() =>
                        {
                            using var stream = StorageFileIo.OpenReadShared(FilePath);
                            if (stream.CanSeek)
                            {
                                if (stream.Length == 0)
                                {
                                    isEmpty = true;
                                    return default;
                                }

                                isEmpty = false;
                                if (stream.Length <= int.MaxValue)
                                {
                                    var length = (int)stream.Length;
                                    var rented = ArrayPool<byte>.Shared.Rent(length);
                                    try
                                    {
                                        var offset = 0;
                                        while (offset < length)
                                        {
                                            var read = stream.Read(rented, offset, length - offset);
                                            if (read == 0)
                                                break;
                                            offset += read;
                                        }

                                        if (offset == 0)
                                        {
                                            isEmpty = true;
                                            return default;
                                        }

                                        return Deserialize(rented.AsSpan(0, offset), defaultData);
                                    }
                                    finally
                                    {
                                        ArrayPool<byte>.Shared.Return(rented);
                                    }
                                }
                            }

                            var bytes = StorageFileIo.ReadAllBytesShared(FilePath);
                            if (bytes.Length == 0)
                            {
                                isEmpty = true;
                                return default;
                            }

                            isEmpty = false;
                            return Deserialize(bytes, defaultData);
                        });
                    }
                    catch (FileNotFoundException)
                    {
                        notFound = true;
                    }
                    catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        readFailed = true;
                        Log.Warn(ClassName, $"Failed to read cache file <{FilePath}>: {e.Message}");
                    }

                    if (readFailed)
                    {
                        Data = defaultData;
                        return Data;
                    }

                    if (notFound)
                    {
                        Log.Info(ClassName, "Cache file not exist, load default data");
                        Data = defaultData;
                        SaveCoreLocked(Data);
                        return Data;
                    }

                    if (isEmpty)
                    {
                        Log.Error(ClassName, $"Zero length cache file <{FilePath}>");
                        Data = defaultData;
                        SaveCoreLocked(Data);
                        return Data;
                    }

                    Data = loaded ?? defaultData;
                }
                else
                {
                    Log.Info(ClassName, "Cache file not exist, load default data");
                    Data = defaultData;
                    SaveCoreLocked(Data);
                }
                return Data;
            }
            finally
            {
                fileLock.Release();
            }
        }

        private T Deserialize(ReadOnlySpan<byte> bytes, T defaultData)
        {
            try
            {
                var t = MemoryPackSerializer.Deserialize<T>(bytes);
                return t ?? defaultData;
            }
            catch (System.Exception e)
            {
                Log.Exception(ClassName, $"Deserialize error for file <{FilePath}>", e);
                return defaultData;
            }
        }

        public async ValueTask<T> TryLoadAsync(T defaultData)
        {
            if (Data != null) return Data;

            var fileLock = GetFileLock();
            await fileLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Data != null) return Data;

                if (File.Exists(FilePath))
                {
                    var notFound = false;
                    var isEmpty = false;
                    var readFailed = false;
                    T? loaded = default;
                    try
                    {
                        loaded = await StorageFileIo.ExecuteWithRetryAsync(async () =>
                        {
                            await using var stream = StorageFileIo.OpenReadSharedOverlapped(FilePath);
                            if (stream.CanSeek && stream.Length == 0)
                            {
                                isEmpty = true;
                                return default;
                            }

                            isEmpty = false;
                            return await DeserializeAsync(stream, defaultData).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                    }
                    catch (FileNotFoundException)
                    {
                        notFound = true;
                    }
                    catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        readFailed = true;
                        Log.Warn(ClassName, $"Failed to read cache file <{FilePath}>: {e.Message}");
                    }

                    if (readFailed)
                    {
                        Data = defaultData;
                        return Data;
                    }

                    if (notFound)
                    {
                        Log.Info(ClassName, "Cache file not exist, load default data");
                        Data = defaultData;
                        await SaveCoreLockedAsync(Data).ConfigureAwait(false);
                        return Data;
                    }

                    if (isEmpty)
                    {
                        Log.Error(ClassName, $"Zero length cache file <{FilePath}>");
                        Data = defaultData;
                        await SaveCoreLockedAsync(Data).ConfigureAwait(false);
                        return Data;
                    }

                    Data = loaded ?? defaultData;
                }
                else
                {
                    Log.Info(ClassName, "Cache file not exist, load default data");
                    Data = defaultData;
                    await SaveCoreLockedAsync(Data).ConfigureAwait(false);
                }

                return Data;
            }
            finally
            {
                fileLock.Release();
            }
        }

        private async ValueTask<T> DeserializeAsync(Stream stream, T defaultData)
        {
            try
            {
                var t = await MemoryPackSerializer.DeserializeAsync<T>(stream).ConfigureAwait(false);
                return t ?? defaultData;
            }
            catch (System.Exception e) when (e is not (IOException or UnauthorizedAccessException))
            {
                Log.Exception(ClassName, $"Deserialize error for file <{FilePath}>", e);
                return defaultData;
            }
        }

        public void Save()
        {
            Save(Data.NonNull());
        }

        private string CreateTempFilePath() => $"{FilePath}.{Guid.NewGuid():N}.tmp";

        private static void CleanupTempFile(string tempFilePath)
        {
            try
            {
                if (File.Exists(tempFilePath))
                {
                    File.Delete(tempFilePath);
                }
            }
            catch
            {
                // Best-effort cleanup of temp file
            }
        }

        public void Save(T data)
        {
            var fileLock = GetFileLock();
            fileLock.Wait();
            try
            {
                SaveCoreLocked(data);
            }
            finally
            {
                fileLock.Release();
            }
        }

        private void SaveCoreLocked(T data)
        {
            var tempFilePath = CreateTempFilePath();
            try
            {
                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);

                var serialized = MemoryPackSerializer.Serialize(data);
                using (var stream = new FileStream(
                    tempFilePath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.SequentialScan
                    }))
                {
                    stream.Write(serialized);
                    stream.Flush(flushToDisk: false);
                }

                StorageFileIo.ExecuteWithRetry(() => File.Move(tempFilePath, FilePath, overwrite: true));
            }
            finally
            {
                CleanupTempFile(tempFilePath);
            }
        }

        public async ValueTask SaveAsync()
        {
            await SaveAsync(Data.NonNull());
        }

        public async ValueTask SaveAsync(T data)
        {
            var fileLock = GetFileLock();
            await fileLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await SaveCoreLockedAsync(data).ConfigureAwait(false);
            }
            finally
            {
                fileLock.Release();
            }
        }

        private async ValueTask SaveCoreLockedAsync(T data)
        {
            var tempFilePath = CreateTempFilePath();
            try
            {
                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);

                await using (var stream = new FileStream(
                    tempFilePath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                    }))
                {
                    await MemoryPackSerializer.SerializeAsync(stream, data).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }

                StorageFileIo.ExecuteWithRetry(() => File.Move(tempFilePath, FilePath, overwrite: true));
            }
            finally
            {
                CleanupTempFile(tempFilePath);
            }
        }

        // ImageCache need to convert data into concurrent dictionary for usage,
        // so we would better to clear the data
        public void ClearData()
        {
            Data = default;
        }
    }
}
