#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Core;
using Flow.Launcher.Core.ImportExport;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Infrastructure.Http;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.ViewModel;
using Moq;
using NUnit.Framework;
using ExplorerSettings = Flow.Launcher.Plugin.Explorer.Settings;
using InfraJsonStorage = Flow.Launcher.Infrastructure.Storage.JsonStorage<System.Collections.Generic.Dictionary<string, string>>;

namespace Flow.Launcher.Test;

[TestFixture]
[NonParallelizable]
public class DeepenFileTransferAndBugAuditTests
{
    private IPublicAPI? _previousApi;
    private PluginInitContext? _previousExplorerContext;
    private object? _previousResultManagerContext;
    private object? _previousResultManagerSettings;

    private static readonly System.Reflection.FieldInfo ResultManagerContextField =
        typeof(ResultManager).GetField("Context", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

    private static readonly System.Reflection.PropertyInfo ResultManagerSettingsProperty =
        typeof(ResultManager).GetProperty("Settings", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        try
        {
            var services = new Mock<IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API);
            services.Setup(p => p.GetService(typeof(Settings))).Returns(() => new Settings());
            Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured by another fixture.
        }
    }

    [SetUp]
    public void SetUp()
    {
        _previousApi = App.API;
        _previousExplorerContext = Flow.Launcher.Plugin.Explorer.Main.Context;
        _previousResultManagerContext = ResultManagerContextField.GetValue(null);
        _previousResultManagerSettings = ResultManagerSettingsProperty.GetValue(null);

        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        api.Setup(a => a.FuzzySearch(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Flow.Launcher.Plugin.SharedModels.MatchResult(true, Flow.Launcher.Plugin.SharedModels.SearchPrecisionScore.Regular));
        SetApi(api.Object);
    }

    [TearDown]
    public void TearDown()
    {
        Flow.Launcher.Plugin.Explorer.Main.Context = _previousExplorerContext;
        ResultManagerContextField.SetValue(null, _previousResultManagerContext);
        ResultManagerSettingsProperty.SetValue(null, _previousResultManagerSettings);
        SetApi(_previousApi);
    }

    // =========================================================================
    // PART 1: CHAOS & BUG REPRODUCTION TESTS (Must FAIL before fix, PASS after)
    // =========================================================================

    [Test]
    public async Task Bug01_HttpDownloadAsync_ChunkedResponseWithoutContentLength_StillReportsStartAndCompletionAsync()
    {
        var payload = new byte[512 * 1024];
        Random.Shared.NextBytes(payload);
        var tempFile = Path.Combine(Path.GetTempPath(), $"FlowChunkedTest_{Guid.NewGuid():N}", "nested", "payload.bin");
        var reported = new List<double>();

        await using var server = LoopbackServer.Start(async stream =>
        {
            await ReadHttpHeadersAsync(stream);
            var header = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header));

            const int chunkSize = 32 * 1024;
            for (var offset = 0; offset < payload.Length; offset += chunkSize)
            {
                var len = Math.Min(chunkSize, payload.Length - offset);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"{len:X}\r\n"));
                await stream.WriteAsync(payload.AsMemory(offset, len));
                await stream.WriteAsync(Encoding.ASCII.GetBytes("\r\n"));
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"));
        });

        try
        {
            await Http.DownloadAsync(server.Url, tempFile, p =>
            {
                lock (reported)
                {
                    reported.Add(p);
                }
            });

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(tempFile), Is.True, "Parent directory should be auto-created and file saved.");
                Assert.That(new FileInfo(tempFile).Length, Is.EqualTo(payload.Length));
                Assert.That(reported, Is.Not.Empty, "Chunked downloads must still invoke reportProgress for UI/watchdog.");
                Assert.That(reported[^1], Is.EqualTo(100d));
            });
        }
        finally
        {
            var rootDir = Path.GetDirectoryName(Path.GetDirectoryName(tempFile));
            if (!string.IsNullOrEmpty(rootDir) && Directory.Exists(rootDir))
                Directory.Delete(rootDir, recursive: true);
        }
    }

    [Test]
    public void Bug02_HttpFileDownloader_MidStreamIOException_IsTreatedAsRetryableForMirrorFallback()
    {
        // Mid-stream TCP reset or HttpIOException surfaces as IOException / SocketException.
        var ioEx = new IOException("The response ended prematurely.");
        var socketEx = new SocketException((int)SocketError.ConnectionReset);
        var method = typeof(HttpFileDownloader).GetMethod(
            "IsRetryableDownloadError",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        Assert.Multiple(() =>
        {
            Assert.That((bool)method.Invoke(null, [ioEx])!, Is.True,
                "Mid-stream IOException must trigger fallback to the next mirror/origin.");
            Assert.That((bool)method.Invoke(null, [socketEx])!, Is.True,
                "Raw SocketException must trigger fallback to the next mirror/origin.");
        });
    }

    [Test]
    public async Task Bug03_ResultsViewModel_ConcurrentAddAndClear_NeverThrowsCollectionModifiedAsync()
    {
        using var vm = new ResultsViewModel(new Settings(), null);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        var exceptions = new List<Exception>();

        var writerA = Task.Run(() =>
        {
            var i = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    vm.AddResults(
                    [
                        new Result { Title = $"A-{i++}", PluginID = "plugin-a", Score = i % 100 },
                        new Result { Title = $"A2-{i}", PluginID = "plugin-a", Score = (i + 30) % 100 }
                    ], "plugin-a");
                }
                catch (Exception ex)
                {
                    lock (exceptions) exceptions.Add(ex);
                    break;
                }
            }
        });

        var writerB = Task.Run(() =>
        {
            var i = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var meta = new PluginMetadata { ID = "plugin-b" };
                    var query = new Query { OriginalQuery = "q", TrimmedQuery = "q" };
                    var update = new ResultsForUpdate(
                        [new Result { Title = $"B-{i++}", PluginID = "plugin-b", Score = i % 80 }],
                        meta,
                        query,
                        CancellationToken.None,
                        ReSelectFirstResult: false);
                    vm.AddResults([update], CancellationToken.None, reselect: false);
                    if (i % 4 == 0)
                        vm.Clear();
                }
                catch (Exception ex)
                {
                    lock (exceptions) exceptions.Add(ex);
                    break;
                }
            }
        });

        await Task.WhenAll(writerA, writerB);
        Assert.That(exceptions, Is.Empty, () => $"Concurrent ResultsViewModel access threw: {exceptions[0]}");
    }

    [Test]
    public void Bug04_FilesFolders_VerifyBothFolderFilesEqual_DetectsContentSizeAndNameMismatch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"FlowVerifyBug_{Guid.NewGuid():N}");
        var dirA = Path.Combine(root, "a");
        var dirB = Path.Combine(root, "b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        try
        {
            File.WriteAllBytes(Path.Combine(dirA, "settings.json"), new byte[2048]);
            // Corrupted 0-byte file with same file count!
            File.WriteAllBytes(Path.Combine(dirB, "settings.json"), Array.Empty<byte>());

            Assert.That(FilesFolders.VerifyBothFolderFilesEqual(dirA, dirB, _ => System.Windows.MessageBoxResult.OK),
                Is.False, "Truncated 0-byte file must NOT pass folder equality verification!");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Bug05_ImportExportService_ImportFromFolder_HonorsCancellationDuringLargeStaging()
    {
        var root = Path.Combine(Path.GetTempPath(), $"FlowImportCancel_{Guid.NewGuid():N}");
        var packageDir = Path.Combine(root, "pkg");
        var pluginsDir = Path.Combine(packageDir, "Plugins", "DemoPlugin");
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            for (var i = 0; i < 20; i++)
            {
                File.WriteAllBytes(Path.Combine(pluginsDir, $"asset_{i}.bin"), new byte[64 * 1024]);
            }

            var paths = new ImportExportPaths
            {
                DataDirectory = dataDir,
                SettingsDirectory = Path.Combine(dataDir, "Settings"),
                PluginsDirectory = Path.Combine(dataDir, "Plugins"),
                ThemesDirectory = Path.Combine(dataDir, "Themes")
            };
            var service = new ImportExportService(paths);
            using var cts = new CancellationTokenSource();

            // Cancel inside progress callback at 40% right before StageDirectory runs!
            var result = service.ImportFromFolder(
                packageDir,
                applySettings: false,
                applyPlugins: true,
                reportProgress: p =>
                {
                    if (p >= 40)
                        cts.Cancel();
                },
                token: cts.Token);

            Assert.Multiple(() =>
            {
                Assert.That(result.Success, Is.False, "Cancelled import must not report Success.");
                Assert.That(Directory.Exists(ImportExportPendingApply.GetPendingDirectory(dataDir)), Is.False,
                    "Cancelled staging must clean up partial pending directory.");
            });
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Bug06_PluginManager_InstallPlugin_CleansTempOnCorruptZipAndSanitizesSlashInPluginName()
    {
        var root = Path.Combine(Path.GetTempPath(), $"FlowPluginSanitize_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var corruptZip = Path.Combine(root, "corrupt.zip");
        // Construct a zip where entry #1 extracts to disk (creating tempFolderPluginPath), and entry #2 has a corrupted CRC/stream!
        using (var fs = new FileStream(corruptZip, FileMode.Create, FileAccess.ReadWrite))
        {
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var okEntry = archive.CreateEntry("first.txt", CompressionLevel.NoCompression);
                using (var writer = new StreamWriter(okEntry.Open()))
                    writer.Write("extracted-before-crash");

                var badEntry = archive.CreateEntry("second.bin", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(badEntry.Open()))
                    writer.Write(new string('X', 2048));
            }

            // Corrupt the compressed deflate payload of second.bin (located right after first.txt local header + data ~90 bytes)
            // while keeping the Central Directory at the end of the file intact so ExtractToDirectory creates temp dir & extracts first.txt before throwing!
            fs.Position = 95;
            fs.Write([0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0xFF, 0xFF]);
        }

        try
        {
            var beforeDirs = Directory.GetDirectories(Path.GetTempPath()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var userPlugin = new UserPlugin
            {
                ID = Guid.NewGuid().ToString("N"),
                Name = "HTML / CSS: Helper",
                Version = "1.0.0",
                LocalInstallPath = corruptZip
            };

            Assert.Throws<InvalidDataException>(() => PluginManager.InstallPlugin(userPlugin, corruptZip, checkModified: false));

            var leakedDirs = Directory.GetDirectories(Path.GetTempPath())
                .Where(d => !beforeDirs.Contains(d))
                .ToList();

            Assert.Multiple(() =>
            {
                Assert.That(leakedDirs, Is.Empty, "Corrupt zip extraction must not leak GUID temp directory.");
                Assert.That(PluginManager.SanitizeFileNameSegment("HTML / CSS: Helper.."), Is.EqualTo("HTML _ CSS_ Helper"));
                Assert.That(PluginManager.SanitizeFileNameSegment(".."), Is.EqualTo("plugin"));
            });
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Bug07_SearchPrecisionAndExcludedTypes_HandlesDotPrefixedSpacedExclusionsAndCaseSensitiveDoubleExtension()
    {
        // 1) Case-sensitive exact match on file "App.exe.EXE" when searching "App.exe ext:EXE match:exact case:"
        var query = SearchPrecisionQuery.Parse("App.exe ext:EXE match:exact case:");
        var doubleExtResult = new SearchResult { FullPath = @"C:\Tools\App.exe.EXE", Type = ResultType.File };
        Assert.That(SearchPrecisionMatcher.IsMatch(doubleExtResult, query), Is.True,
            "Case-sensitive extension check must not confuse lowercase .exe in stem with requested .EXE extension.");

        // 2) ExcludedFileTypes configured by user as ".tmp, .log" (with leading dot and space)
        var explorerSettings = new ExplorerSettings { ExcludedFileTypes = ".tmp, .log" };
        var pluginContext = new PluginInitContext(
            new PluginMetadata { ID = "explorer", ActionKeywords = ["*"] },
            App.API);
        Flow.Launcher.Plugin.Explorer.Main.Context = pluginContext;
        var searchManager = new SearchManager(explorerSettings, pluginContext);
        var isExcludedMethod = typeof(SearchManager).GetMethod(
            "IsExcludedFile",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        var tmpExcluded = (bool)isExcludedMethod.Invoke(
            searchManager,
            [new SearchResult { FullPath = @"C:\Temp\cache.tmp", Type = ResultType.File }])!;
        var logExcluded = (bool)isExcludedMethod.Invoke(
            searchManager,
            [new SearchResult { FullPath = @"C:\Temp\debug.LOG", Type = ResultType.File }])!;

        Assert.Multiple(() =>
        {
            Assert.That(tmpExcluded, Is.True, "ExcludedFileTypes '.tmp, .log' must exclude .tmp files.");
            Assert.That(logExcluded, Is.True, "ExcludedFileTypes '.tmp, .log' must exclude .LOG files.");
        });
    }

    [Test]
    public void Bug08_ImportExportFileCopy_DirectoryWithSelfReferencingJunction_DoesNotInfiniteLoop()
    {
        var root = Path.Combine(Path.GetTempPath(), $"FlowJunctionTest_{Guid.NewGuid():N}");
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "real.txt"), "hello");
        var loopLink = Path.Combine(src, "loop_junction");

        try
        {
            // Create NTFS directory symbolic link / junction pointing back to src (requires no admin for mklink /J!)
            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{loopLink}\" \"{src}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            }))
            {
                proc?.WaitForExit(3000);
            }

            if (!Directory.Exists(loopLink))
            {
                Assert.Ignore("Current environment prevented creating NTFS junction.");
            }

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            Assert.DoesNotThrow(() => ImportExportFileCopy.CopyDirectory(src, dst, overwrite: true, timeoutCts.Token));
            Assert.That(File.Exists(Path.Combine(dst, "real.txt")), Is.True);
        }
        finally
        {
            try
            {
                if (Directory.Exists(loopLink))
                    Directory.Delete(loopLink, recursive: false);
            }
            catch
            {
                // Ignore junction removal failure
            }

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Bug09_HttpDownloadAsync_IncompleteMidStreamAbort_ThrowsAndDeletesPartialFileCleanlyAsync()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"FlowIncompleteAbort_{Guid.NewGuid():N}.bin");

        await using var server = LoopbackServer.Start(async stream =>
        {
            await ReadHttpHeadersAsync(stream);
            // Advertise 1 MB but abruptly close TCP connection after sending 64 KB!
            var header = "HTTP/1.1 200 OK\r\nContent-Length: 1048576\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
            await stream.WriteAsync(new byte[64 * 1024]);
        });

        try
        {
            Assert.CatchAsync(async () => await Http.DownloadAsync(server.Url, tempFile));
            Assert.That(File.Exists(tempFile), Is.False, "Aborted mid-stream download must never leave partial corrupt file on disk.");
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Bug10_HttpFileDownloader_EndToEndFallback_AbortsStalledMirror_RetriesTruncatedMirror_AndKeepsSubHalfPercentSlowOriginAliveAsync()
    {
        var targetFile = Path.Combine(Path.GetTempPath(), $"FlowE2EWatchdog_{Guid.NewGuid():N}.bin");
        const int expectedTotalBytes = 100_000;

        // Candidate 1 (Mirror #1): sends 1 KB then stalls indefinitely -> must be aborted by 360ms mirror idle watchdog!
        await using var stalledMirror = LoopbackServer.Start(async stream =>
        {
            await ReadHttpHeadersAsync(stream);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {expectedTotalBytes}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(new byte[1024]);
            await Task.Delay(3000);
        });

        // Candidate 2 (Mirror #2): sends 4 KB of advertised 100 KB then drops TCP -> throws IOException -> must fall back to origin!
        await using var truncatedMirror = LoopbackServer.Start(async stream =>
        {
            await ReadHttpHeadersAsync(stream);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {expectedTotalBytes}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(new byte[4096]);
        });

        // Candidate 3 (Direct Origin): trickles 100 bytes (0.1% < 0.5% progress step!) every 80ms for 640ms (> 360ms watchdog!),
        // relying on the 250ms heartbeat keep-alive before flushing the remaining 99,200 bytes.
        await using var slowSubStepOrigin = LoopbackServer.Start(async stream =>
        {
            await ReadHttpHeadersAsync(stream);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {expectedTotalBytes}\r\nConnection: close\r\n\r\n"));
            var trickle = new byte[100]; // 0.1% of 100,000 bytes
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(80);
                await stream.WriteAsync(trickle);
            }

            await stream.WriteAsync(new byte[expectedTotalBytes - 800]);
        });

        var downloader = new HttpFileDownloader(
            directGitHubIdleTimeout: TimeSpan.FromMilliseconds(360),
            mirrorIdleTimeout: TimeSpan.FromMilliseconds(360),
            candidatesProvider: _ => [stalledMirror.Url, truncatedMirror.Url, slowSubStepOrigin.Url],
            canMirrorPredicate: _ => true);

        try
        {
            var lastProgress = -1;
            var sw = Stopwatch.StartNew();
            await downloader.DownloadFile(slowSubStepOrigin.Url, targetFile, p => Volatile.Write(ref lastProgress, p));
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(targetFile), Is.True);
                Assert.That(new FileInfo(targetFile).Length, Is.EqualTo(expectedTotalBytes),
                    "HttpFileDownloader must switch past stalled & truncated mirrors and keep <0.5%/step slow origin alive.");
                Assert.That(lastProgress, Is.EqualTo(100));
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2500),
                    "Stalled mirror must abort near 360ms watchdog rather than hanging.");
            });
        }
        finally
        {
            if (File.Exists(targetFile))
                File.Delete(targetFile);
        }
    }

    [Test]
    public async Task Bug11_ImageLoader_BuiltinFallbackIcons_SurviveCacheEvictionBeyond150EntriesAsync()
    {
        await Flow.Launcher.Infrastructure.Image.ImageLoader.InitializeAsync();

        // Flood ImageCache well past its MaxCached = 150 LFU capacity using missing paths (which cache MissingImage under each path)
        for (var i = 0; i < 260; i++)
        {
            var fakePath = Path.Combine(Path.GetTempPath(), $"flow-evict-{i}-{Guid.NewGuid():N}.nonexistent");
            _ = await Flow.Launcher.Infrastructure.Image.ImageLoader.LoadAsync(fakePath, loadFullImage: false, cacheImage: true);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Flow.Launcher.Infrastructure.Image.ImageLoader.MissingImage, Is.Not.Null,
                "MissingImage must remain pinned even after >150 cache insertions.");
            Assert.That(Flow.Launcher.Infrastructure.Image.ImageLoader.FolderImage, Is.Not.Null,
                "FolderImage must remain pinned even after >150 cache insertions.");
            Assert.That(Flow.Launcher.Infrastructure.Image.ImageLoader.LoadingImage, Is.Not.Null,
                "LoadingImage must remain pinned even after >150 cache insertions.");
        });
    }

    [Test]
    public void Bug12_PostCheckAuditFixes_EmptySubdirs_SafeJunctionDelete_NullPluginId_AndDosDeviceSanitization()
    {
        var root = Path.Combine(Path.GetTempPath(), $"FlowPostCheck_{Guid.NewGuid():N}");
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        var externalTarget = Path.Combine(root, "external_keep");
        var toDelete = Path.Combine(root, "to_delete");
        Directory.CreateDirectory(Path.Combine(src, "empty_cache_dir", "nested_empty"));
        Directory.CreateDirectory(externalTarget);
        Directory.CreateDirectory(toDelete);

        try
        {
            // 1) CopyDirectory preserves empty subdirectories and matches VerifyBothFolderFilesEqual
            File.WriteAllText(Path.Combine(src, "config.json"), "{}");
            ImportExportFileCopy.CopyDirectory(src, dst, overwrite: true);
            Assert.Multiple(() =>
            {
                Assert.That(Directory.Exists(Path.Combine(dst, "empty_cache_dir", "nested_empty")), Is.True,
                    "Empty subdirectories must be preserved by CopyDirectory.");
                Assert.That(FilesFolders.VerifyBothFolderFilesEqual(src, dst, _ => System.Windows.MessageBoxResult.OK), Is.True,
                    "Copied directory with empty subdirectories must pass VerifyBothFolderFilesEqual.");
            });

            // 2) TryDeleteDirectoryRobust unlinks NTFS directory junctions WITHOUT deleting target external files!
            var externalPreciousFile = Path.Combine(externalTarget, "precious.txt");
            File.WriteAllText(externalPreciousFile, "do-not-delete-me");
            File.WriteAllText(Path.Combine(toDelete, "temp.txt"), "delete-me");
            var junctionInToDelete = Path.Combine(toDelete, "linked_external");
            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionInToDelete}\" \"{externalTarget}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            }))
            {
                proc?.WaitForExit(3000);
            }

            if (Directory.Exists(junctionInToDelete))
            {
                var deleted = FilesFolders.TryDeleteDirectoryRobust(toDelete);
                Assert.Multiple(() =>
                {
                    Assert.That(deleted, Is.True);
                    Assert.That(Directory.Exists(toDelete), Is.False);
                    Assert.That(File.Exists(externalPreciousFile), Is.True,
                        "TryDeleteDirectoryRobust must NEVER follow junctions and delete external target files!");
                });
            }

            // 3) ResultsViewModel preserves existing entries with null PluginID when updating a named plugin
            using var vm = new ResultsViewModel(new Settings(), null);
            vm.AddResults([new Result { Title = "SystemManualItem", PluginID = null, Score = 99 }], "manual");
            var update = new ResultsForUpdate(
                [new Result { Title = "PluginAItem", PluginID = "plugin-a", Score = 50 }],
                new PluginMetadata { ID = "plugin-a" },
                new Query { OriginalQuery = "q", TrimmedQuery = "q" },
                CancellationToken.None,
                ReSelectFirstResult: false);
            vm.AddResults([update], CancellationToken.None, reselect: false);

            Assert.That(vm.Results.Select(r => r.Result.Title), Does.Contain("SystemManualItem"),
                "Existing results with null PluginID must not be silently dropped.");

            // 4) SanitizeFileNameSegment neutralizes reserved DOS device names
            Assert.Multiple(() =>
            {
                Assert.That(PluginManager.SanitizeFileNameSegment("CON"), Is.EqualTo("_CON"));
                Assert.That(PluginManager.SanitizeFileNameSegment("com1.zip"), Is.EqualTo("_com1.zip"));
                Assert.That(PluginManager.SanitizeFileNameSegment(new string('a', 90)).Length, Is.LessThanOrEqualTo(64));
            });
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // =========================================================================
    // PART 2: QUANTITATIVE BENCHMARK HARNESS (Measures Throughput & GC Bytes)
    // =========================================================================

    [Test]
    public async Task Benchmark_AllPipelines_MeasureThroughputAndAllocationsAsync()
    {
        // --- Bench 1: 16MB Loopback HTTP Download with simulated UI callback overhead (CI-friendly disk footprint) ---
        const int downloadBytes = 16 * 1024 * 1024;
        var chunkPayload = new byte[256 * 1024];
        Random.Shared.NextBytes(chunkPayload);
        var downloadTarget = Path.Combine(Path.GetTempPath(), $"FlowBenchDownload_{Guid.NewGuid():N}.bin");

        await using var server = LoopbackServer.Start(async stream =>
        {
            await ReadHttpHeadersAsync(stream);
            var header = $"HTTP/1.1 200 OK\r\nContent-Length: {downloadBytes}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
            var remaining = downloadBytes;
            while (remaining > 0)
            {
                var toSend = Math.Min(chunkPayload.Length, remaining);
                await stream.WriteAsync(chunkPayload.AsMemory(0, toSend));
                remaining -= toSend;
            }
        });

        int progressCallbacks = 0;
        long downloadElapsedMs;
        long downloadAllocatedBytes;
        try
        {
            // Simulate realistic cross-thread progress reporting cost (~15 microseconds spin per callback)
            var sw = Stopwatch.StartNew();
            var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
            await Http.DownloadAsync(server.Url, downloadTarget, _ =>
            {
                Interlocked.Increment(ref progressCallbacks);
                var spinUntil = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 66_000); // ~15us
                while (Stopwatch.GetTimestamp() < spinUntil) { }
            });
            downloadElapsedMs = sw.ElapsedMilliseconds;
            downloadAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false) - allocBefore;
        }
        finally
        {
            if (File.Exists(downloadTarget))
                File.Delete(downloadTarget);
        }

        // --- Bench 2: Local Directory Copy (400 small files + 4 x 4MB files = ~20MB) ---
        var copyRoot = Path.Combine(Path.GetTempPath(), $"FlowBenchCopy_{Guid.NewGuid():N}");
        var copySrc = Path.Combine(copyRoot, "src");
        var copyDst = Path.Combine(copyRoot, "dst");
        Directory.CreateDirectory(copySrc);
        long copyElapsedMs;
        long copyAllocatedBytes;
        try
        {
            var smallBuf = new byte[4096];
            for (var d = 0; d < 10; d++)
            {
                var sub = Path.Combine(copySrc, $"sub_{d}");
                Directory.CreateDirectory(sub);
                for (var f = 0; f < 40; f++)
                    File.WriteAllBytes(Path.Combine(sub, $"file_{f}.json"), smallBuf);
            }
            var largeBuf = new byte[1024 * 1024];
            for (var l = 0; l < 4; l++)
                File.WriteAllBytes(Path.Combine(copySrc, $"large_{l}.dll"), largeBuf);

            GC.Collect();
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            ImportExportFileCopy.CopyDirectory(copySrc, copyDst, overwrite: true);
            copyElapsedMs = sw.ElapsedMilliseconds;
            copyAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        }
        finally
        {
            if (Directory.Exists(copyRoot))
                Directory.Delete(copyRoot, recursive: true);
        }

        // --- Bench 3: JsonStorage SaveAsync x 50 ---
        var jsonRoot = Path.Combine(Path.GetTempPath(), $"FlowBenchJson_{Guid.NewGuid():N}");
        Directory.CreateDirectory(jsonRoot);
        long jsonElapsedMs;
        long jsonAllocatedBytes;
        try
        {
            var storage = new InfraJsonStorage(Path.Combine(jsonRoot, "bench.json"));
            var dict = await storage.LoadAsync();
            for (var i = 0; i < 150; i++)
                dict[$"Key_{i}_SettingPath"] = $"Value_{i}_SomeRealisticConfigurationString";

            var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 50; i++)
                await storage.SaveAsync();
            jsonElapsedMs = sw.ElapsedMilliseconds;
            jsonAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false) - allocBefore;
        }
        finally
        {
            if (Directory.Exists(jsonRoot))
                Directory.Delete(jsonRoot, recursive: true);
        }

        // --- Bench 4: Explorer 20,000 candidates filtering (SearchPrecisionMatcher + IsExcludedFile) ---
        var explorerSettings = new ExplorerSettings { ExcludedFileTypes = "tmp,log,bak,cache,pdb,obj" };
        var pluginContext = new PluginInitContext(
            new PluginMetadata { ID = "explorer", ActionKeywords = ["*"] },
            App.API);
        Flow.Launcher.Plugin.Explorer.Main.Context = pluginContext;
        var searchManager = new SearchManager(explorerSettings, pluginContext);
        var precisionQuery = SearchPrecisionQuery.Parse("report ext:pdf;docx;xlsx match:prefix");
        var candidates = Enumerable.Range(0, 20_000)
            .Select(i => new SearchResult
            {
                FullPath = i % 3 == 0
                    ? $@"C:\Docs\report_{i}.pdf"
                    : i % 3 == 1
                        ? $@"C:\Docs\temp_{i}.tmp"
                        : $@"C:\Docs\notes_{i}.txt",
                Type = ResultType.File
            })
            .ToArray();

        // Warmup
        _ = SearchPrecisionMatcher.IsMatch(candidates[0], precisionQuery, enforceTypeAndExtensions: true);
        _ = searchManager.IsExcludedFile(candidates[0]);

        var filterAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var filterSw = Stopwatch.StartNew();
        var matched = 0;
        for (var i = 0; i < candidates.Length; i++)
        {
            if (SearchPrecisionMatcher.IsMatch(candidates[i], precisionQuery, enforceTypeAndExtensions: true)
                && !searchManager.IsExcludedFile(candidates[i]))
            {
                matched++;
            }
        }
        var filterElapsedMs = filterSw.ElapsedMilliseconds;
        var filterAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - filterAllocBefore;

        // --- Bench 5: Explorer Folder Result Construction with DisplayMoreInformationInToolTip = true ---
        var tooltipRoot = Path.Combine(Path.GetTempPath(), $"FlowBenchTooltip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tooltipRoot);
        long tooltipElapsedMs;
        try
        {
            var folderPaths = new string[8];
            for (var d = 0; d < folderPaths.Length; d++)
            {
                var folder = Path.Combine(tooltipRoot, $"folder_{d}");
                folderPaths[d] = folder;
                for (var s = 0; s < 5; s++)
                {
                    var sub = Path.Combine(folder, $"nested_{s}");
                    Directory.CreateDirectory(sub);
                    for (var f = 0; f < 30; f++)
                        File.WriteAllText(Path.Combine(sub, $"item_{f}.txt"), "sample");
                }
            }

            var tooltipSettings = new ExplorerSettings
            {
                DisplayMoreInformationInToolTip = true,
                BoostHomeFolderScore = false
            };
            ResultManager.Init(pluginContext, tooltipSettings);
            var dummyQuery = new Query { Search = "folder", ActionKeyword = "" };

            var tooltipSw = Stopwatch.StartNew();
            foreach (var folder in folderPaths)
            {
                _ = ResultManager.CreateFolderResult(Path.GetFileName(folder), folder, folder, dummyQuery);
            }
            tooltipElapsedMs = tooltipSw.ElapsedMilliseconds;
        }
        finally
        {
            if (Directory.Exists(tooltipRoot))
                Directory.Delete(tooltipRoot, recursive: true);
        }

        await TestContext.Progress.WriteLineAsync($"[BENCH-1 HTTP 16MB] Time={downloadElapsedMs}ms ({16.0 / Math.Max(0.001, downloadElapsedMs / 1000.0):F1} MB/s), Callbacks={progressCallbacks}, Alloc={downloadAllocatedBytes:N0} B");
        await TestContext.Progress.WriteLineAsync($"[BENCH-2 CopyDir ~5.6MB/404files] Time={copyElapsedMs}ms, Alloc(Thread)={copyAllocatedBytes:N0} B");
        await TestContext.Progress.WriteLineAsync($"[BENCH-3 JsonStorage 50x SaveAsync] Time={jsonElapsedMs}ms, Alloc={jsonAllocatedBytes:N0} B");
        await TestContext.Progress.WriteLineAsync($"[BENCH-4 Explorer Filter 20k] Time={filterElapsedMs}ms, Matched={matched}, Alloc(Thread)={filterAllocatedBytes:N0} B");
        await TestContext.Progress.WriteLineAsync($"[BENCH-5 FolderResult Tooltip 8x150files] Time={tooltipElapsedMs}ms");

        Assert.Multiple(() =>
        {
            Assert.That(matched, Is.EqualTo(6667));
            Assert.That(progressCallbacks, Is.LessThanOrEqualTo(202), "Progress callbacks must remain throttled.");
            Assert.That(filterAllocatedBytes, Is.LessThan(16 * 1024), "Hot-path Explorer filter must remain near zero-allocation.");
        });
    }

    private static async Task ReadHttpHeadersAsync(NetworkStream stream)
    {
        var buf = new byte[1024];
        var sb = new StringBuilder();
        while (true)
        {
            var r = await stream.ReadAsync(buf);
            if (r <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, r));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                break;
        }
    }

    private static void SetApi(IPublicAPI? api)
    {
        typeof(App)
            .GetProperty(nameof(App.API), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!
            .SetValue(null, api);
    }

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _acceptTask;
        private readonly CancellationTokenSource _cts = new();

        public string Url { get; }

        private LoopbackServer(TcpListener listener, Func<NetworkStream, Task> handler)
        {
            _listener = listener;
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/payload.bin";
            _acceptTask = Task.Run(async () =>
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    client.NoDelay = true;
                    await using var stream = client.GetStream();
                    await handler(stream);
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        public static LoopbackServer Start(Func<NetworkStream, Task> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new LoopbackServer(listener, handler);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try
            {
#pragma warning disable VSTHRD003
                await _acceptTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch
            {
                // Ignore server shutdown errors
            }
            _cts.Dispose();
        }
    }
}
