using System;
using System.IO;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure.Storage;
using NUnit.Framework;

namespace Flow.Launcher.Test
{
    [TestFixture]
    public class JsonStorageTest
    {
        [Test]
        public async Task SaveAsync_WhenExistingTempFileIsLonger_OverwritesWithoutTrailingBytesAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                await File.WriteAllTextAsync($"{filePath}.tmp", new string('x', 4096));

                var storage = new JsonStorage<JsonStoragePayload>(filePath);
                var data = await storage.LoadAsync();
                data.Value = "ok";

                await storage.SaveAsync();

                var reloaded = await new JsonStorage<JsonStoragePayload>(filePath).LoadAsync();

                Assert.That(reloaded.Value, Is.EqualTo("ok"));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public async Task LoadAsync_WhenOnlyBackupExists_RestoresBackupAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                var backupPath = $"{filePath}.bak";
                await File.WriteAllTextAsync(backupPath, "{\"Value\":\"from-backup\"}");

                var data = await new JsonStorage<JsonStoragePayload>(filePath).LoadAsync();

                Assert.That(data.Value, Is.EqualTo("from-backup"));
                Assert.That(File.Exists(filePath), Is.True);
                Assert.That(File.Exists(backupPath), Is.False);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public async Task LoadAsync_WhenBackupIsInvalidJson_ReturnsDefaultAndKeepsBackupAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                var backupPath = $"{filePath}.bak";
                await File.WriteAllTextAsync(backupPath, "{");

                var data = await new JsonStorage<JsonStoragePayload>(filePath).LoadAsync();

                Assert.That(data.Value, Is.EqualTo(string.Empty));
                Assert.That(File.Exists(backupPath), Is.True);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public async Task LoadAsync_WhenFileNonExistent_StillReturnsBackupDataAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                var backupPath = $"{filePath}.bak";
                await File.WriteAllTextAsync(backupPath, "{\"Value\":\"from-backup\"}");

                var storage = new JsonStorage<JsonStoragePayload>(filePath);
                using var lockOnBackup = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read);

                var data = await storage.LoadAsync();

                Assert.That(data.Value, Is.EqualTo("from-backup"));
                Assert.That(File.Exists(backupPath), Is.True);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [TestCase("")]
        [TestCase("{")]
        [TestCase("null")]
        public async Task LoadAsync_WhenFileIsUnusableAndBackupExists_ReplacesFileWithBackupAsync(string unusableContent)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                var backupPath = $"{filePath}.bak";
                await File.WriteAllTextAsync(filePath, unusableContent);
                await File.WriteAllTextAsync(backupPath, "{\"Value\":\"from-backup\"}");

                var data = await new JsonStorage<JsonStoragePayload>(filePath).LoadAsync();
                var reloaded = await new JsonStorage<JsonStoragePayload>(filePath).LoadAsync();

                Assert.That(data.Value, Is.EqualTo("from-backup"));
                Assert.That(reloaded.Value, Is.EqualTo("from-backup"));
                Assert.That(File.Exists(backupPath), Is.False);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public async Task LoadAndSave_WhenAccessedConcurrentlyAcrossInstances_HasZeroErrorsAndValidDataAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-conc-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                var seed = new JsonStorage<JsonStoragePayload>(filePath);
                (await seed.LoadAsync()).Value = "seed";
                await seed.SaveAsync();

                var tasks = new Task[8];
                for (var t = 0; t < 4; t++)
                {
                    var writerId = t;
                    tasks[t] = Task.Run(async () =>
                    {
                        var storage = new JsonStorage<JsonStoragePayload>(filePath);
                        var payload = await storage.LoadAsync();
                        for (var i = 0; i < 25; i++)
                        {
                            payload.Value = $"w{writerId}-{i}";
                            await storage.SaveAsync();
                        }
                    });
                }

                for (var t = 4; t < 8; t++)
                {
                    tasks[t] = Task.Run(async () =>
                    {
                        for (var i = 0; i < 25; i++)
                        {
                            var reader = new JsonStorage<JsonStoragePayload>(filePath);
                            var payload = await reader.LoadAsync();
                            Assert.That(payload.Value, Is.Not.Null.And.Not.Empty);
                        }
                    });
                }

                await Task.WhenAll(tasks);

                var finalData = await new JsonStorage<JsonStoragePayload>(filePath).LoadAsync();
                Assert.That(finalData.Value, Does.StartWith("w"));
                Assert.That(Directory.GetFiles(tempDir, "*.tmp"), Is.Empty);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public void Load_WhenMainFileIsExternallyLocked_ReturnsBackupWithoutCorruptingBackup()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-lock-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                var backupPath = $"{filePath}.bak";
                File.WriteAllText(filePath, "{\"Value\":\"main\"}");
                File.WriteAllText(backupPath, "{\"Value\":\"backup\"}");

                JsonStorage<JsonStoragePayload> storage;
                JsonStoragePayload data;
                using (new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    storage = new JsonStorage<JsonStoragePayload>(filePath);
                    data = storage.Load();
                }

                // A stale backup must never overwrite the main file or be deleted on a transient lock.
                storage.Save();
                Assert.Multiple(() =>
                {
                    Assert.That(data.Value, Is.EqualTo("backup"));
                    Assert.That(File.Exists(backupPath), Is.True);
                    Assert.That(Directory.GetFiles(tempDir, "settings-*.json"), Is.Empty);
                    Assert.That(File.ReadAllText(filePath), Is.EqualTo("{\"Value\":\"main\"}"));
                });
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public async Task LoadAndSave_WhenMainFileIsLockedWithoutBackup_DoesNotClobberOriginalAndRecoversAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-noluck-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var filePath = Path.Combine(tempDir, "settings.json");
                await File.WriteAllTextAsync(filePath, "{\"Value\":\"original\"}");

                var syncStorage = new JsonStorage<JsonStoragePayload>(filePath);
                var asyncStorage = new JsonStorage<JsonStoragePayload>(filePath);

                using (new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var syncData = syncStorage.Load();
                    var asyncData = await asyncStorage.LoadAsync();
                    Assert.Multiple(() =>
                    {
                        Assert.That(syncData.Value, Is.EqualTo(string.Empty));
                        Assert.That(asyncData.Value, Is.EqualTo(string.Empty));
                    });
                }

                // After lock is released, saving the failed instances must NOT clobber original file.
                syncStorage.Save();
                await asyncStorage.SaveAsync();
                Assert.That(await File.ReadAllTextAsync(filePath), Is.EqualTo("{\"Value\":\"original\"}"));

                // Retrying LoadAsync on the same instance must recover the real data from disk.
                var recovered = await asyncStorage.LoadAsync();
                Assert.That(recovered.Value, Is.EqualTo("original"));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public async Task SaveAndRestoreBackup_WithRelativeSymlink_UpdatesTargetAndPreservesLinkAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"json-storage-sym-{Guid.NewGuid():N}");
            var linkDir = Path.Combine(tempDir, "links");
            var realDir = Path.Combine(tempDir, "real");
            Directory.CreateDirectory(linkDir);
            Directory.CreateDirectory(realDir);

            try
            {
                var realFile = Path.Combine(realDir, "settings.json");
                var linkFile = Path.Combine(linkDir, "settings.json");
                await File.WriteAllTextAsync(realFile, "{\"Value\":\"initial\"}");

                try
                {
                    File.CreateSymbolicLink(linkFile, @"..\real\settings.json");
                }
                catch (System.Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Assert.Ignore($"Symbolic links require Developer Mode or elevation in this environment: {ex.Message}");
                }

                var storage = new JsonStorage<JsonStoragePayload>(linkFile);
                Assert.That(storage.ResolveTargetFilePath(), Is.EqualTo(Path.GetFullPath(realFile)));

                var data = await storage.LoadAsync();
                data.Value = "updated-via-link";
                await storage.SaveAsync();

                Assert.Multiple(() =>
                {
                    Assert.That(new FileInfo(linkFile).LinkTarget, Is.Not.Null, "SaveAsync must preserve the symlink.");
                    Assert.That(File.ReadAllText(realFile), Does.Contain("updated-via-link"));
                });

                // Corrupt target and restore from backup; symlink must stay intact.
                await File.WriteAllTextAsync(realFile, "{");
                await File.WriteAllTextAsync($"{linkFile}.bak", "{\"Value\":\"restored-from-bak\"}");
                var restored = await new JsonStorage<JsonStoragePayload>(linkFile).LoadAsync();

                Assert.Multiple(() =>
                {
                    Assert.That(restored.Value, Is.EqualTo("restored-from-bak"));
                    Assert.That(new FileInfo(linkFile).LinkTarget, Is.Not.Null, "RestoreBackup must preserve the symlink.");
                    Assert.That(File.ReadAllText(realFile), Does.Contain("restored-from-bak"));
                });
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Test]
        public async Task BinaryStorage_StreamingLoadAndZeroLengthRecovery_WorkProperlyAsync()
        {
            var binName = $"fl-stream-test-{Guid.NewGuid():N}";
            var cacheFile = Path.Combine(Flow.Launcher.Infrastructure.UserSettings.DataLocation.CacheDirectory, $"{binName}{BinaryStorage<System.Collections.Generic.List<(string, bool)>>.FileSuffix}");
            try
            {
                var writer = new BinaryStorage<System.Collections.Generic.List<(string, bool)>>(binName);
                await writer.SaveAsync([("alpha", true), ("beta", false)]);

                var syncLoaded = new BinaryStorage<System.Collections.Generic.List<(string, bool)>> (binName).TryLoad([]);
                var asyncLoaded = await new BinaryStorage<System.Collections.Generic.List<(string, bool)>>(binName).TryLoadAsync([]);
                Assert.Multiple(() =>
                {
                    Assert.That(syncLoaded, Is.EqualTo(new[] { ("alpha", true), ("beta", false) }));
                    Assert.That(asyncLoaded, Is.EqualTo(new[] { ("alpha", true), ("beta", false) }));
                });

                // Zero-length cache file should recover to default and rewrite.
                await File.WriteAllBytesAsync(cacheFile, []);
                var recoveredSync = new BinaryStorage<System.Collections.Generic.List<(string, bool)>>(binName).TryLoad([("fallback", true)]);
                await File.WriteAllBytesAsync(cacheFile, []);
                var recoveredAsync = await new BinaryStorage<System.Collections.Generic.List<(string, bool)>>(binName).TryLoadAsync([("fallback-async", true)]);
                Assert.Multiple(() =>
                {
                    Assert.That(recoveredSync, Is.EqualTo(new[] { ("fallback", true) }));
                    Assert.That(recoveredAsync, Is.EqualTo(new[] { ("fallback-async", true) }));
                });
            }
            finally
            {
                if (File.Exists(cacheFile))
                    File.Delete(cacheFile);
            }
        }

        private sealed class JsonStoragePayload
        {
            public string Value { get; set; } = string.Empty;
        }
    }
}
