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
        private bool _loadFailedWithoutBackup;

        // need a new directory name
        public const string DirectoryName = Constant.Settings;
        public const string FileSuffix = ".json";

        protected string FilePath { get; init; } = null!;

        private SemaphoreSlim GetFileLock() => StorageFileIo.GetFileLock(ResolveTargetFilePath());

        private string TempFilePath => $"{FilePath}.tmp";

        private string CreateTempFilePath(string? targetPath = null)
        {
            var basePath = string.IsNullOrEmpty(targetPath) ? FilePath : targetPath;
            return $"{basePath}.{Guid.NewGuid():N}.tmp";
        }

        internal string ResolveTargetFilePath()
        {
            try
            {
                var info = new FileInfo(FilePath);
                if (info.LinkTarget is null)
                    return FilePath;

                var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                    return resolved.FullName;

                if (Path.IsPathRooted(info.LinkTarget))
                    return info.LinkTarget;

                var linkDir = Path.GetDirectoryName(FilePath) ?? DirectoryPath;
                return Path.GetFullPath(Path.Combine(linkDir, info.LinkTarget));
            }
            catch (System.Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return FilePath;
            }
        }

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

                T? deserialized = default;
                var hasContent = false;
                var readFailed = false;

                if (File.Exists(FilePath))
                {
                    try
                    {
                        (hasContent, deserialized) = await StorageFileIo.ExecuteWithRetryAsync(async () =>
                        {
                            await using var stream = StorageFileIo.OpenReadSharedOverlapped(FilePath);
                            if (stream.CanSeek && stream.Length == 0)
                                return (false, default(T));

                            try
                            {
                                var value = await JsonSerializer.DeserializeAsync<T>(stream).ConfigureAwait(false);
                                return (true, value);
                            }
                            catch (JsonException)
                            {
                                return (true, default(T));
                            }
                        }).ConfigureAwait(false);
                    }
                    catch (FileNotFoundException)
                    {
                        hasContent = false;
                    }
                    catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        readFailed = true;
                        Log.Warn(ClassName, $"Failed to read {FilePath}: {e.Message}");
                    }
                }

                if (readFailed)
                {
                    // Do not restore stale .bak over a potentially newer locked main file; fall back in memory only
                    // and block subsequent Save from clobbering the main file until a clean load succeeds.
                    _loadFailedWithoutBackup = true;
                    var backup = await TryLoadBackupAsync(restoreToMainFile: false).ConfigureAwait(false);
                    return backup ?? new T();
                }

                Data = hasContent && deserialized != null
                    ? deserialized
                    : await LoadBackupOrDefaultAsync(backupOrigin: true).ConfigureAwait(false);

                _loadFailedWithoutBackup = false;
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

        private async ValueTask<T?> TryLoadBackupAsync(bool restoreToMainFile = true)
        {
            if (!File.Exists(BackupFilePath))
                return default;

            T? data;

            try
            {
                data = await StorageFileIo.ExecuteWithRetryAsync(async () =>
                {
                    await using var stream = StorageFileIo.OpenReadSharedOverlapped(BackupFilePath);
                    if (stream.CanSeek && stream.Length == 0)
                        return default;

                    return await JsonSerializer.DeserializeAsync<T>(stream).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return default;
            }
            catch (System.Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                return default;
            }

            if (data != null && restoreToMainFile)
                RestoreBackup();

            return data;
        }

        private void RestoreBackup()
        {
            var targetPath = ResolveTargetFilePath();
            var tempFilePath = CreateTempFilePath(targetPath);
            try
            {
                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir))
                {
                    FilesFolders.ValidateDirectory(targetDir);
                }

                // Stage backup into a temp file first so an interrupted restore cannot destroy both files.
                StorageFileIo.ExecuteWithRetry(() => File.Copy(BackupFilePath, tempFilePath, overwrite: true));
                StorageFileIo.ExecuteWithRetry(() => File.Move(tempFilePath, targetPath, overwrite: true));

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
                T? deserialized = default;
                var hasContent = false;
                var readFailed = false;

                if (File.Exists(FilePath))
                {
                    try
                    {
                        (hasContent, deserialized) = StorageFileIo.ExecuteWithRetry(() =>
                        {
                            using var stream = StorageFileIo.OpenReadShared(FilePath);
                            if (stream.CanSeek && stream.Length == 0)
                                return (false, default(T));

                            try
                            {
                                var value = JsonSerializer.Deserialize<T>(stream);
                                return (true, value);
                            }
                            catch (JsonException)
                            {
                                return (true, default(T));
                            }
                        });
                    }
                    catch (FileNotFoundException)
                    {
                        hasContent = false;
                    }
                    catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        readFailed = true;
                        Log.Warn(ClassName, $"Failed to read {FilePath}: {e.Message}");
                    }
                }

                if (readFailed)
                {
                    // Do not restore stale .bak over a potentially newer locked main file; fall back in memory only
                    // and block subsequent Save from clobbering the main file until a clean load succeeds.
                    _loadFailedWithoutBackup = true;
                    var backup = TryLoadBackup(restoreToMainFile: false);
                    return backup ?? new T();
                }

                Data = hasContent && deserialized != null
                    ? deserialized
                    : TryLoadBackup() ?? LoadDefault(backupOrigin: true);

                _loadFailedWithoutBackup = false;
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

        private T? TryLoadBackup(bool restoreToMainFile = true)
        {
            if (!File.Exists(BackupFilePath))
                return default;

            try
            {
                var data = StorageFileIo.ExecuteWithRetry(() =>
                {
                    using var stream = StorageFileIo.OpenReadShared(BackupFilePath);
                    if (stream.CanSeek && stream.Length == 0)
                        return default;

                    return JsonSerializer.Deserialize<T>(stream);
                });

                if (data != null && restoreToMainFile)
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
            string? tempFilePath = null;
            try
            {
                if (_loadFailedWithoutBackup && Data == null)
                {
                    Log.Warn(ClassName, $"Skipping save for {FilePath} after transient load failure to preserve existing file.");
                    return;
                }

                var targetPath = ResolveTargetFilePath();
                tempFilePath = CreateTempFilePath(targetPath);

                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);
                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir))
                {
                    FilesFolders.ValidateDirectory(targetDir);
                }

                using (var tempOutput = new FileStream(
                    tempFilePath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.SequentialScan
                    }))
                {
                    JsonSerializer.Serialize(tempOutput, Data, JsonStorageDefaults.IndentedOptions);
                    tempOutput.Flush(flushToDisk: false);
                }

                AtomicWriteSetting(tempFilePath, targetPath);
            }
            finally
            {
                if (tempFilePath is not null)
                {
                    CleanupTempFile(tempFilePath);
                }

                fileLock.Release();
            }
        }

        public async Task SaveAsync()
        {
            var fileLock = GetFileLock();
            await fileLock.WaitAsync().ConfigureAwait(false);
            string? tempFilePath = null;
            try
            {
                if (_loadFailedWithoutBackup && Data == null)
                {
                    Log.Warn(ClassName, $"Skipping save for {FilePath} after transient load failure to preserve existing file.");
                    return;
                }

                var targetPath = ResolveTargetFilePath();
                tempFilePath = CreateTempFilePath(targetPath);

                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);
                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir))
                {
                    FilesFolders.ValidateDirectory(targetDir);
                }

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

                AtomicWriteSetting(tempFilePath, targetPath);
            }
            finally
            {
                if (tempFilePath is not null)
                {
                    CleanupTempFile(tempFilePath);
                }

                fileLock.Release();
            }
        }

        private void AtomicWriteSetting(string tempFilePath, string targetPath)
        {
            const int ErrorNotSameDeviceHResult = unchecked((int)0x80070011);

            StorageFileIo.ExecuteWithRetry(() =>
            {
                if (!File.Exists(targetPath))
                {
                    File.Move(tempFilePath, targetPath, overwrite: true);
                    return;
                }

                try
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetPathRoot(targetPath), Path.GetPathRoot(BackupFilePath)))
                    {
                        try
                        {
                            File.Replace(tempFilePath, targetPath, BackupFilePath);
                            return;
                        }
                        catch (IOException ex) when (ex.HResult == ErrorNotSameDeviceHResult)
                        {
                            // Fall through to atomic cross-volume backup staging.
                        }
                    }

                    var backupTempPath = CreateTempFilePath(BackupFilePath);
                    try
                    {
                        File.Copy(targetPath, backupTempPath, overwrite: true);
                        File.Move(backupTempPath, BackupFilePath, overwrite: true);
                    }
                    finally
                    {
                        CleanupTempFile(backupTempPath);
                    }

                    File.Move(tempFilePath, targetPath, overwrite: true);
                }
                catch (FileNotFoundException)
                {
                    File.Move(tempFilePath, targetPath, overwrite: true);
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
