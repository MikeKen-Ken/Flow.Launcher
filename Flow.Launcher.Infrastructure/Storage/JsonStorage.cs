using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedCommands;

#nullable enable

namespace Flow.Launcher.Infrastructure.Storage
{
    internal static class JsonStorageDefaults
    {
        internal static readonly JsonSerializerOptions IndentedOptions = new()
        {
            WriteIndented = true
        };
    }

    /// <summary>
    /// Serialize object using json format.
    /// </summary>
    public class JsonStorage<T> : ISavable where T : new()
    {
        private static readonly string ClassName = "JsonStorage";

        protected T? Data;

        // need a new directory name
        public const string DirectoryName = Constant.Settings;
        public const string FileSuffix = ".json";

        protected string FilePath { get; init; } = null!;

        private SemaphoreSlim GetFileLock() => StorageFileIo.GetFileLock(FilePath);

        private string TempFilePath => $"{FilePath}.tmp";

        private string CreateTempFilePath() => $"{FilePath}.{Guid.NewGuid():N}.tmp";

        private string BackupFilePath => $"{FilePath}.bak";

        protected string DirectoryPath { get; init; } = null!;

        // Let the derived class to set the file path
        protected JsonStorage()
        {
        }

        public JsonStorage(string filePath)
        {
            FilePath = filePath;
            DirectoryPath = Path.GetDirectoryName(filePath) ?? throw new ArgumentException("Invalid file path");

            FilesFolders.ValidateDirectory(DirectoryPath);
        }

        public bool Exists()
        {
            return File.Exists(FilePath);
        }

        public void Delete()
        {
            var fileLock = GetFileLock();
            fileLock.Wait();
            try
            {
                foreach (var path in new[] { FilePath, BackupFilePath, TempFilePath })
                {
                    if (File.Exists(path))
                    {
                        StorageFileIo.ExecuteWithRetry(() => File.Delete(path));
                    }
                }
            }
            finally
            {
                fileLock.Release();
            }
        }

        public async Task<T> LoadAsync()
        {
            if (Data != null)
                return Data;

            var fileLock = GetFileLock();
            await fileLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Data != null)
                    return Data;

                string? serialized = null;
                var readFailed = false;

                if (File.Exists(FilePath))
                {
                    try
                    {
                        serialized = await StorageFileIo.ExecuteWithRetryAsync(
                            () => StorageFileIo.ReadAllTextSharedAsync(FilePath)).ConfigureAwait(false);
                    }
                    catch (FileNotFoundException)
                    {
                        serialized = null;
                    }
                    catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        readFailed = true;
                        Log.Warn(ClassName, $"Failed to read {FilePath}: {e.Message}");
                    }
                }

                if (!string.IsNullOrEmpty(serialized))
                {
                    try
                    {
                        Data = JsonSerializer.Deserialize<T>(serialized) ?? await LoadBackupOrDefaultAsync(backupOrigin: true).ConfigureAwait(false);
                    }
                    catch (JsonException)
                    {
                        Data = await LoadBackupOrDefaultAsync(backupOrigin: true).ConfigureAwait(false);
                    }
                }
                else
                {
                    Data = await LoadBackupOrDefaultAsync(backupOrigin: !readFailed).ConfigureAwait(false);
                }

                return Data.NonNull();
            }
            finally
            {
                fileLock.Release();
            }
        }

        private async ValueTask<T> LoadBackupOrDefaultAsync(bool backupOrigin)
        {
            var backup = await TryLoadBackupAsync().ConfigureAwait(false);

            return backup ?? LoadDefault(backupOrigin);
        }

        private async ValueTask<T?> TryLoadBackupAsync()
        {
            if (!File.Exists(BackupFilePath))
                return default;

            T? data;

            try
            {
                var serialized = await StorageFileIo.ExecuteWithRetryAsync(
                    () => StorageFileIo.ReadAllTextSharedAsync(BackupFilePath)).ConfigureAwait(false);
                data = JsonSerializer.Deserialize<T>(serialized);
            }
            catch (FileNotFoundException)
            {
                return default;
            }
            catch (System.Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                return default;
            }

            if (data != null)
                RestoreBackup();

            return data;
        }

        private void RestoreBackup()
        {
            var tempFilePath = CreateTempFilePath();
            try
            {
                // Stage backup into a temp file first so an interrupted restore cannot destroy both files.
                StorageFileIo.ExecuteWithRetry(() => File.Copy(BackupFilePath, tempFilePath, overwrite: true));
                StorageFileIo.ExecuteWithRetry(() => File.Move(tempFilePath, FilePath, overwrite: true));

                try
                {
                    if (File.Exists(BackupFilePath))
                    {
                        StorageFileIo.ExecuteWithRetry(() => File.Delete(BackupFilePath), maxAttempts: 3);
                    }
                }
                catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warn(ClassName, $"Restored {FilePath} from {BackupFilePath} but failed to remove backup: {e.Message}");
                }

                Log.Info(ClassName, $"Failed to load settings.json, {BackupFilePath} restored successfully");
            }
            catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Recoverable: the backup data is already loaded and is used for this session.
                // Log.Exception rethrows in DEBUG builds, which would abort loading here.
                Log.Warn(ClassName, $"Loaded {BackupFilePath} but failed to restore it to {FilePath}: {e.Message}");
            }
            finally
            {
                CleanupTempFile(tempFilePath);
            }
        }

        public T Load()
        {
            var fileLock = GetFileLock();
            fileLock.Wait();
            try
            {
                string? serialized = null;
                var readFailed = false;

                if (File.Exists(FilePath))
                {
                    try
                    {
                        serialized = StorageFileIo.ExecuteWithRetry(() => StorageFileIo.ReadAllTextShared(FilePath));
                    }
                    catch (FileNotFoundException)
                    {
                        serialized = null;
                    }
                    catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        readFailed = true;
                        Log.Warn(ClassName, $"Failed to read {FilePath}: {e.Message}");
                    }
                }

                if (!string.IsNullOrEmpty(serialized))
                {
                    try
                    {
                        Data = JsonSerializer.Deserialize<T>(serialized) ?? TryLoadBackup() ?? LoadDefault(backupOrigin: true);
                    }
                    catch (JsonException)
                    {
                        Data = TryLoadBackup() ?? LoadDefault(backupOrigin: true);
                    }
                }
                else
                {
                    Data = TryLoadBackup() ?? LoadDefault(backupOrigin: !readFailed);
                }

                return Data.NonNull();
            }
            finally
            {
                fileLock.Release();
            }
        }

        private T LoadDefault(bool backupOrigin = true)
        {
            if (backupOrigin && File.Exists(FilePath))
            {
                try
                {
                    BackupOriginFile();
                }
                catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warn(ClassName, $"Failed to backup corrupted file {FilePath}: {e.Message}");
                }
            }

            return new T();
        }

        private T? TryLoadBackup()
        {
            if (!File.Exists(BackupFilePath))
                return default;

            try
            {
                var serialized = StorageFileIo.ExecuteWithRetry(() => StorageFileIo.ReadAllTextShared(BackupFilePath));
                var data = JsonSerializer.Deserialize<T>(serialized);

                if (data != null)
                    RestoreBackup();

                return data;
            }
            catch (FileNotFoundException)
            {
                return default;
            }
            catch (System.Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                return default;
            }
        }

        private void BackupOriginFile()
        {
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd-HH-mm-ss-fffffff", CultureInfo.CurrentUICulture);
            var directory = Path.GetDirectoryName(FilePath).NonNull();
            var originName = Path.GetFileNameWithoutExtension(FilePath);
            var backupName = $"{originName}-{timestamp}{FileSuffix}";
            var backupPath = Path.Combine(directory, backupName);
            File.Copy(FilePath, backupPath, true);
            // todo give user notification for the backup process
        }

        public void Save()
        {
            var fileLock = GetFileLock();
            fileLock.Wait();
            var tempFilePath = CreateTempFilePath();
            try
            {
                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);

                var serialized = JsonSerializer.Serialize(Data, JsonStorageDefaults.IndentedOptions);

                using (var tempOutput = new FileStream(
                    tempFilePath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.SequentialScan
                    }))
                using (var writer = new StreamWriter(tempOutput))
                {
                    writer.Write(serialized);
                    writer.Flush();
                    tempOutput.Flush(flushToDisk: false);
                }

                AtomicWriteSetting(tempFilePath);
            }
            finally
            {
                CleanupTempFile(tempFilePath);
                fileLock.Release();
            }
        }

        public async Task SaveAsync()
        {
            var fileLock = GetFileLock();
            await fileLock.WaitAsync().ConfigureAwait(false);
            var tempFilePath = CreateTempFilePath();
            try
            {
                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);

                await using (var tempOutput = new FileStream(
                    tempFilePath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                    }))
                {
                    await JsonSerializer.SerializeAsync(tempOutput, Data, JsonStorageDefaults.IndentedOptions).ConfigureAwait(false);
                    await tempOutput.FlushAsync().ConfigureAwait(false);
                }

                AtomicWriteSetting(tempFilePath);
            }
            finally
            {
                CleanupTempFile(tempFilePath);
                fileLock.Release();
            }
        }

        private void AtomicWriteSetting(string tempFilePath)
        {
            StorageFileIo.ExecuteWithRetry(() =>
            {
                if (!File.Exists(FilePath))
                {
                    File.Move(tempFilePath, FilePath, overwrite: true);
                    return;
                }

                try
                {
                    var finalFilePath = new FileInfo(FilePath).LinkTarget ?? FilePath;
                    File.Replace(tempFilePath, finalFilePath, BackupFilePath);
                }
                catch (FileNotFoundException)
                {
                    File.Move(tempFilePath, FilePath, overwrite: true);
                }
            });
        }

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
    }
}
