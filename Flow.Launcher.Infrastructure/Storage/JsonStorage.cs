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

        private readonly SemaphoreSlim _saveLock = new(1, 1);

        protected string FilePath { get; init; } = null!;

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
            foreach (var path in new[] { FilePath, BackupFilePath, TempFilePath })
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        public async Task<T> LoadAsync()
        {
            if (Data != null)
                return Data;

            string? serialized = null;

            if (File.Exists(FilePath))
            {
                try
                {
                    serialized = await File.ReadAllTextAsync(FilePath);
                }
                catch (IOException e)
                {
                    Log.Warn(ClassName, $"Failed to read {FilePath}: {e.Message}");
                }
            }

            if (!string.IsNullOrEmpty(serialized))
            {
                try
                {
                    Data = JsonSerializer.Deserialize<T>(serialized) ?? await LoadBackupOrDefaultAsync();
                }
                catch (JsonException)
                {
                    Data = await LoadBackupOrDefaultAsync();
                }
            }
            else
            {
                Data = await LoadBackupOrDefaultAsync();
            }

            return Data.NonNull();
        }

        private async ValueTask<T> LoadBackupOrDefaultAsync()
        {
            var backup = await TryLoadBackupAsync();

            return backup ?? LoadDefault();
        }

        private async ValueTask<T?> TryLoadBackupAsync()
        {
            if (!File.Exists(BackupFilePath))
                return default;

            T? data;

            try
            {
                await using var source = File.OpenRead(BackupFilePath);
                data = await JsonSerializer.DeserializeAsync<T>(source) ?? default;
            }
            catch (System.Exception e) when (e is JsonException or IOException)
            {
                return default;
            }

            if (data != null)
                RestoreBackup();

            return data;
        }

        private void RestoreBackup()
        {
            try
            {
                if (File.Exists(FilePath))
                    File.Replace(BackupFilePath, FilePath, null);
                else
                    File.Move(BackupFilePath, FilePath);

                Log.Info(ClassName, $"Failed to load settings.json, {BackupFilePath} restored successfully");
            }
            catch (System.Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Recoverable: the backup data is already loaded and is used for this session.
                // Log.Exception rethrows in DEBUG builds, which would abort loading here.
                Log.Warn(ClassName, $"Loaded {BackupFilePath} but failed to restore it to {FilePath}: {e.Message}");
            }
        }

        public T Load()
        {
            string? serialized = null;

            if (File.Exists(FilePath))
            {
                try
                {
                    serialized = File.ReadAllText(FilePath);
                }
                catch (IOException e)
                {
                    Log.Warn(ClassName, $"Failed to read {FilePath}: {e.Message}");
                }
            }

            if (!string.IsNullOrEmpty(serialized))
            {
                try
                {
                    Data = JsonSerializer.Deserialize<T>(serialized) ?? TryLoadBackup() ?? LoadDefault();
                }
                catch (JsonException)
                {
                    Data = TryLoadBackup() ?? LoadDefault();
                }
            }
            else
            {
                Data = TryLoadBackup() ?? LoadDefault();
            }

            return Data.NonNull();
        }

        private T LoadDefault()
        {
            if (File.Exists(FilePath))
            {
                BackupOriginFile();
            }

            return new T();
        }

        private T? TryLoadBackup()
        {
            if (!File.Exists(BackupFilePath))
                return default;

            try
            {
                var data = JsonSerializer.Deserialize<T>(File.ReadAllText(BackupFilePath));

                if (data != null)
                    RestoreBackup();

                return data;
            }
            catch (System.Exception e) when (e is JsonException or IOException)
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
            _saveLock.Wait();
            var tempFilePath = CreateTempFilePath();
            try
            {
                // User may delete the directory, so we need to check it
                FilesFolders.ValidateDirectory(DirectoryPath);

                var serialized = JsonSerializer.Serialize(Data, JsonStorageDefaults.IndentedOptions);

                File.WriteAllText(tempFilePath, serialized);

                AtomicWriteSetting(tempFilePath);
            }
            finally
            {
                CleanupTempFile(tempFilePath);
                _saveLock.Release();
            }
        }

        public async Task SaveAsync()
        {
            await _saveLock.WaitAsync();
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
                    await JsonSerializer.SerializeAsync(tempOutput, Data, JsonStorageDefaults.IndentedOptions);
                }

                AtomicWriteSetting(tempFilePath);
            }
            finally
            {
                CleanupTempFile(tempFilePath);
                _saveLock.Release();
            }
        }

        private void AtomicWriteSetting(string tempFilePath)
        {
            if (!File.Exists(FilePath))
            {
                File.Move(tempFilePath, FilePath, overwrite: true);
            }
            else
            {
                var finalFilePath = new FileInfo(FilePath).LinkTarget ?? FilePath;
                File.Replace(tempFilePath, finalFilePath, BackupFilePath);
            }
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
