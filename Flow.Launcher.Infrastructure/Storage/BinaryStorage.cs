using System;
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

        private readonly SemaphoreSlim _saveLock = new(1, 1);

        protected T? Data;

        public const string FileSuffix = ".cache";

        protected string FilePath { get; init; } = null!;

        protected string DirectoryPath { get; init; } = null!;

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

            if (File.Exists(FilePath))
            {
                if (new FileInfo(FilePath).Length == 0)
                {
                    Log.Error(ClassName, $"Zero length cache file <{FilePath}>");
                    Data = defaultData;
                    Save();
                    return Data;
                }

                var bytes = File.ReadAllBytes(FilePath);
                Data = Deserialize(bytes, defaultData);
            }
            else
            {
                Log.Info(ClassName, "Cache file not exist, load default data");
                Data = defaultData;
                Save();
            }
            return Data;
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

            if (File.Exists(FilePath))
            {
                if (new FileInfo(FilePath).Length == 0)
                {
                    Log.Error(ClassName, $"Zero length cache file <{FilePath}>");
                    Data = defaultData;
                    await SaveAsync();
                    return Data;
                }

                await using var stream = new FileStream(
                    FilePath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Open,
                        Access = FileAccess.Read,
                        Share = FileShare.Read,
                        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                    });
                Data = await DeserializeAsync(stream, defaultData);
            }
            else
            {
                Log.Info(ClassName, "Cache file not exist, load default data");
                Data = defaultData;
                await SaveAsync();
            }

            return Data;
        }

        private async ValueTask<T> DeserializeAsync(Stream stream, T defaultData)
        {
            try
            {
                var t = await MemoryPackSerializer.DeserializeAsync<T>(stream);
                return t ?? defaultData;
            }
            catch (System.Exception e)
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
            _saveLock.Wait();
            var tempFilePath = CreateTempFilePath();
            try
            {
                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);

                var serialized = MemoryPackSerializer.Serialize(data);
                File.WriteAllBytes(tempFilePath, serialized);
                File.Move(tempFilePath, FilePath, overwrite: true);
            }
            finally
            {
                CleanupTempFile(tempFilePath);
                _saveLock.Release();
            }
        }

        public async ValueTask SaveAsync()
        {
            await SaveAsync(Data.NonNull());
        }

        public async ValueTask SaveAsync(T data)
        {
            await _saveLock.WaitAsync();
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
                    await MemoryPackSerializer.SerializeAsync(stream, data);
                }

                File.Move(tempFilePath, FilePath, overwrite: true);
            }
            finally
            {
                CleanupTempFile(tempFilePath);
                _saveLock.Release();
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
