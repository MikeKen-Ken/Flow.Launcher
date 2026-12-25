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

                using var exclusiveLock = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var data = new JsonStorage<JsonStoragePayload>(filePath).Load();

                Assert.That(data.Value, Is.EqualTo("backup"));
                Assert.That(File.Exists(backupPath), Is.True);
                Assert.That(Directory.GetFiles(tempDir, "settings-*.json"), Is.Empty);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        private sealed class JsonStoragePayload
        {
            public string Value { get; set; } = string.Empty;
        }
    }
}
