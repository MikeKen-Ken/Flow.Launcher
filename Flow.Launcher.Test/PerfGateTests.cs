using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.Image;
using Flow.Launcher.Infrastructure.Storage;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using Flow.Launcher.ViewModel;
using Moq;
using NUnit.Framework;
using ExplorerSettings = Flow.Launcher.Plugin.Explorer.Settings;

namespace Flow.Launcher.Test;

[TestFixture]
[Category("PerfGate")]
[NonParallelizable]
public class PerfGateTests
{
    private const uint GrGdiObjects = 0;
    private const uint GrUserObjects = 1;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [Test]
    public void HotPaths_AfterWarmup_AllocateZeroBytesAndTriggerNoGen2()
    {
        // 1. SearchPrecisionMatcher.IsMatch
        var precisionQuery = SearchPrecisionQuery.Parse("report ext:pdf match:prefix");
        var searchResult = new SearchResult { FullPath = @"C:\Docs\report-2026.pdf", Type = ResultType.File };
        for (var i = 0; i < 64; i++)
        {
            _ = SearchPrecisionMatcher.IsMatch(searchResult, precisionQuery, enforceTypeAndExtensions: true);
        }

        // 2. SearchManager.IsExcludedFile
        var explorerSettings = new ExplorerSettings { ExcludedFileTypes = "tmp, log, bak, cache" };
        var searchManager = new SearchManager(explorerSettings, new PluginInitContext());
        for (var i = 0; i < 64; i++)
        {
            _ = searchManager.IsExcludedFile(searchResult);
        }

        // 3. PinyinAlphabet.Translate cache hit
        var appSettings = new Settings { ShouldUsePinyin = true, UseDoublePinyin = false, UsePolyphonicPhraseOverrides = false };
        var pinyin = new PinyinAlphabet(appSettings, static _ => ["ce", "shi"]);
        const string chineseSample = "测试";
        for (var i = 0; i < 64; i++)
        {
            _ = pinyin.Translate(chineseSample);
        }

        // 4. ResultBatchWindow.DelayAfter
        for (var i = 0; i < 64; i++)
        {
            _ = ResultBatchWindow.DelayAfter(TimeSpan.FromMilliseconds(10));
            _ = ResultBatchWindow.DelayAfter(TimeSpan.FromMilliseconds(200));
        }

        ForceFullGc();
        var gen2Before = GC.CollectionCount(2);

        var matcherBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var matched = SearchPrecisionMatcher.IsMatch(searchResult, precisionQuery, enforceTypeAndExtensions: true);
            if (!matched) Assert.Fail("Expected precision match to succeed.");
        }
        var matcherAlloc = GC.GetAllocatedBytesForCurrentThread() - matcherBefore;

        var excludedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var excluded = searchManager.IsExcludedFile(searchResult);
            if (excluded) Assert.Fail("Expected .pdf not to be excluded.");
        }
        var excludedAlloc = GC.GetAllocatedBytesForCurrentThread() - excludedBefore;

        var pinyinBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var (translation, _) = pinyin.Translate(chineseSample);
            if (translation.Length == 0) Assert.Fail("Expected cached pinyin translation.");
        }
        var pinyinAlloc = GC.GetAllocatedBytesForCurrentThread() - pinyinBefore;

        var batchDelayBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var delay = ResultBatchWindow.DelayAfter(TimeSpan.FromMilliseconds((i & 1) == 0 ? 10 : 200));
            if (delay <= TimeSpan.Zero) Assert.Fail("Expected positive batch delay.");
        }
        var batchDelayAlloc = GC.GetAllocatedBytesForCurrentThread() - batchDelayBefore;

        var gen2Delta = GC.CollectionCount(2) - gen2Before;

        TestContext.Out.WriteLine(
            $"[PerfGate] HotPaths 1000 ops: Matcher={matcherAlloc} B, Excluded={excludedAlloc} B, PinyinCacheHit={pinyinAlloc} B, BatchDelay={batchDelayAlloc} B, Gen2Delta={gen2Delta}");

        Assert.Multiple(() =>
        {
            Assert.That(matcherAlloc, Is.EqualTo(0), "SearchPrecisionMatcher.IsMatch must allocate 0 B/op after warmup.");
            Assert.That(excludedAlloc, Is.EqualTo(0), "SearchManager.IsExcludedFile must allocate 0 B/op after warmup.");
            Assert.That(pinyinAlloc, Is.EqualTo(0), "PinyinAlphabet.Translate cache hit must allocate 0 B/op after warmup.");
            Assert.That(batchDelayAlloc, Is.EqualTo(0), "ResultBatchWindow.DelayAfter must allocate 0 B/op after warmup.");
            Assert.That(gen2Delta, Is.EqualTo(0), "Hot paths must not trigger Gen2 GC.");
        });
    }

    [Test]
    public async Task ConcurrentStorage_JsonAndBinary_HaveZeroErrorsAndValidPayloadsAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-perfgate-storage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // JsonStorage: 4 writers + 4 readers across distinct instances = 200 ops
            var jsonPath = Path.Combine(tempDir, "settings.json");
            var jsonSeed = new JsonStorage<GateJsonPayload>(jsonPath);
            (await jsonSeed.LoadAsync()).Value = "seed";
            await jsonSeed.SaveAsync();

            var jsonTasks = new Task[8];
            for (var t = 0; t < 4; t++)
            {
                var writerId = t;
                jsonTasks[t] = Task.Run(async () =>
                {
                    var writer = new JsonStorage<GateJsonPayload>(jsonPath);
                    var data = await writer.LoadAsync();
                    for (var i = 0; i < 25; i++)
                    {
                        data.Value = $"w{writerId}-{i}";
                        await writer.SaveAsync();
                    }
                });
            }

            for (var t = 4; t < 8; t++)
            {
                jsonTasks[t] = Task.Run(async () =>
                {
                    for (var i = 0; i < 25; i++)
                    {
                        var reader = new JsonStorage<GateJsonPayload>(jsonPath);
                        var data = await reader.LoadAsync();
                        Assert.That(data.Value, Is.Not.Null.And.Not.Empty);
                    }
                });
            }

            await Task.WhenAll(jsonTasks);
            var jsonFinal = await new JsonStorage<GateJsonPayload>(jsonPath).LoadAsync();
            Assert.That(jsonFinal.Value, Does.StartWith("w"));

            // BinaryStorage: 4 writers + 4 readers across distinct instances = 200 ops
            var binName = $"perfgate-bin-{Guid.NewGuid():N}";
            var binSeed = new BinaryStorage<List<(string, bool)>>(binName);
            await binSeed.SaveAsync([("seed", false)]);

            var binTasks = new Task[8];
            for (var t = 0; t < 4; t++)
            {
                var writerId = t;
                binTasks[t] = Task.Run(async () =>
                {
                    var writer = new BinaryStorage<List<(string, bool)>>(binName);
                    for (var i = 0; i < 25; i++)
                    {
                        await writer.SaveAsync([($"w{writerId}-{i}", (i & 1) == 0)]);
                    }
                });
            }

            for (var t = 4; t < 8; t++)
            {
                binTasks[t] = Task.Run(async () =>
                {
                    for (var i = 0; i < 25; i++)
                    {
                        var reader = new BinaryStorage<List<(string, bool)>>(binName);
                        var data = await reader.TryLoadAsync([]);
                        Assert.That(data, Is.Not.Null.And.Not.Empty);
                    }
                });
            }

            await Task.WhenAll(binTasks);
            var binFinal = await new BinaryStorage<List<(string, bool)>>(binName).TryLoadAsync([]);
            Assert.That(binFinal, Has.Count.EqualTo(1));

            // Clean up generated cache file
            var cacheFile = Path.Combine(DataLocation.CacheDirectory, $"{binName}{BinaryStorage<List<(string, bool)>>.FileSuffix}");
            if (File.Exists(cacheFile)) File.Delete(cacheFile);

            var tempOrphans = Directory.GetFiles(tempDir, "*.tmp");
            await TestContext.Out.WriteLineAsync($"[PerfGate] ConcurrentStorage: Json=0 err, Binary=0 err, TempOrphans={tempOrphans.Length}");
            Assert.That(tempOrphans, Is.Empty, "No orphaned .tmp files should remain after concurrent saves.");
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
    public async Task ResultBatchWindow_BurstOf200Updates_CoalescesWithinBudgetAndLowAllocationAsync()
    {
        const int totalItems = 200;
        const long maxDrainAllocBytes = 8192;
        var channel = Channel.CreateUnbounded<ResultsForUpdate>();
        var flushCount = 0;
        var totalDrained = 0;
        long consumerDrainAllocBytes = 0;

        ForceFullGc();

        var consumer = Task.Run(async () =>
        {
            var reader = channel.Reader;
            var queue = new Dictionary<string, ResultsForUpdate>(8);
            long lastFlush = 0;

            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var sinceLastFlush = lastFlush == 0
                    ? TimeSpan.MaxValue
                    : System.Diagnostics.Stopwatch.GetElapsedTime(lastFlush);
                await Task.Delay(ResultBatchWindow.DelayAfter(sinceLastFlush)).ConfigureAwait(false);

                var allocBeforeDrain = GC.GetAllocatedBytesForCurrentThread();
                while (reader.TryRead(out var item))
                {
                    queue[item.ID] = item;
                    totalDrained++;
                }

                if (queue.Count > 0)
                {
                    flushCount++;
                    queue.Clear();
                    lastFlush = System.Diagnostics.Stopwatch.GetTimestamp();
                }

                consumerDrainAllocBytes += GC.GetAllocatedBytesForCurrentThread() - allocBeforeDrain;
            }
        });

        for (var i = 0; i < totalItems; i++)
        {
            var update = new ResultsForUpdate(
                [new Result { Title = $"item-{i}" }],
                new PluginMetadata { ID = $"plugin-{i % 5}", Name = "Gate" },
                new Query { TrimmedQuery = "gate", Search = "gate" },
                CancellationToken.None);
            channel.Writer.TryWrite(update);

            if ((i + 1) % 25 == 0)
            {
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        channel.Writer.Complete();
        await consumer.ConfigureAwait(false);

        await TestContext.Out.WriteLineAsync(
            $"[PerfGate] ResultBatchWindow: Total={totalDrained}, Flushes={flushCount}, ConsumerDrainAlloc={consumerDrainAllocBytes} B");

        Assert.Multiple(() =>
        {
            Assert.That(totalDrained, Is.EqualTo(totalItems));
            Assert.That(flushCount, Is.InRange(1, 20), "200 burst updates must coalesce to <= 20 flushes.");
            Assert.That(consumerDrainAllocBytes, Is.LessThanOrEqualTo(maxDrainAllocBytes),
                $"Consumer drain/flush loop must allocate <= {maxDrainAllocBytes} B.");
        });
    }

    [Test]
    public async Task ThemeChange_ParsesThemeDictionaryOnlyOnceAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001 // Uses the WPF STA test dispatcher.
        await application.Dispatcher.InvokeAsync(() =>
        {
            var savedResources = application.Resources;
            var savedWindow = application.MainWindow;
            var savedShutdownMode = application.ShutdownMode;
            var directory = Path.Combine(Path.GetTempPath(), $"fl-perfgate-theme-{Guid.NewGuid():N}");
            var portableDirectoryExisted = Directory.Exists(DataLocation.PortableDataPath);
            Directory.CreateDirectory(directory);
            Directory.CreateDirectory(DataLocation.PortableDataPath);
            var window = new Window();

            try
            {
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                application.Resources = new ResourceDictionary();
                application.MainWindow = window;

                foreach (var (name, hasBlur) in new[] { ("GateSolid", false), ("GateBlur", true) })
                {
                    File.WriteAllText(Path.Combine(directory, $"{name}.xaml"), $$"""
                        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                            xmlns:system="clr-namespace:System;assembly=mscorlib">
                            <system:Boolean x:Key="ThemeBlurEnabled">{{(hasBlur ? "True" : "False")}}</system:Boolean>
                            <Color x:Key="LightBG">#FFEEEEEE</Color>
                            <Color x:Key="DarkBG">#FF222222</Color>
                            <Style x:Key="WindowStyle" TargetType="Window" />
                            <Style x:Key="WindowBorderStyle" TargetType="Border">
                                <Setter Property="BorderThickness" Value="1" />
                                <Setter Property="CornerRadius" Value="6" />
                                <Setter Property="Margin" Value="8" />
                                <Setter Property="Background" Value="#FFEEEEEE" />
                            </Style>
                        </ResourceDictionary>
                        """);
                }

                var settings = new Settings { ColorScheme = "Light", UseDropShadowEffect = true, BackdropType = BackdropTypes.None };
                var theme = new Theme(Mock.Of<IPublicAPI>(), settings);
                var directories = (List<string>)typeof(Theme)
                    .GetField("_themeDirectories", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(theme);
                directories.Insert(0, directory);

                foreach (var (name, useShadow) in new[] { ("GateSolid", true), ("GateSolid", false), ("GateBlur", false) })
                {
                    settings.UseDropShadowEffect = useShadow;
                    theme.ResetThemeDictionaryLoadCount();
                    Assert.That(theme.ChangeTheme(name), Is.True, $"ChangeTheme({name}) should succeed.");

                    // Drain the DispatcherPriority.Render callback queued by ChangeTheme.
                    application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);

                    TestContext.Out.WriteLine(
                        $"[PerfGate] ThemeChange({name}, shadow={useShadow}): DictionaryLoads={theme.ThemeDictionaryLoadCount}");

                    Assert.That(theme.ThemeDictionaryLoadCount, Is.EqualTo(1),
                        $"ChangeTheme({name}, shadow={useShadow}) must parse the theme XAML dictionary only once.");
                    Assert.That(application.Resources["PreviewWindowBorderStyle"], Is.InstanceOf<Style>());
                }
            }
            finally
            {
                window.Close();
                application.Resources = savedResources;
                application.MainWindow = savedWindow;
                application.ShutdownMode = savedShutdownMode;
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
                if (!portableDirectoryExisted && Directory.Exists(DataLocation.PortableDataPath))
                    Directory.Delete(DataLocation.PortableDataPath, true);
            }
        });
#pragma warning restore VSTHRD001
    }

    [Test]
    public async Task ImageLoader_RepeatedLoads_DoNotLeakNativeGuiHandlesAsync()
    {
        await ImageLoader.InitializeAsync();

        var samplePath = Constant.DefaultIcon;
        Assert.That(File.Exists(samplePath), Is.True, $"Expected built-in icon at {samplePath}");

        // Warm up COM / WIC / WPF graphics state before sampling baseline.
        for (var i = 0; i < 100; i++)
        {
            _ = await ImageLoader.LoadAsync(samplePath, loadFullImage: false, cacheImage: false);
        }

        ForceFullGc();
        var processHandle = Process.GetCurrentProcess().Handle;
        var gdiBefore = (int)GetGuiResources(processHandle, GrGdiObjects);
        var userBefore = (int)GetGuiResources(processHandle, GrUserObjects);

        for (var i = 0; i < 1000; i++)
        {
            _ = await ImageLoader.LoadAsync(samplePath, loadFullImage: false, cacheImage: false);
        }

        ForceFullGc();
        var gdiDelta = (int)GetGuiResources(processHandle, GrGdiObjects) - gdiBefore;
        var userDelta = (int)GetGuiResources(processHandle, GrUserObjects) - userBefore;

        await TestContext.Out.WriteLineAsync(
            $"[PerfGate] ImageLoader 1000 loads: GdiDelta={gdiDelta}, UserDelta={userDelta}");

        Assert.Multiple(() =>
        {
            Assert.That(gdiDelta, Is.LessThanOrEqualTo(2), $"GDI handle leak detected: delta={gdiDelta}");
            Assert.That(userDelta, Is.LessThanOrEqualTo(2), $"USER handle leak detected: delta={userDelta}");
        });
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static Task<Application> GetApplicationAsync()
    {
        var current = Application.Current;
        if (current != null)
        {
            if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished ||
                !current.Dispatcher.Thread.IsAlive)
            {
                throw new InvalidOperationException(
                    "The existing WPF application dispatcher is unavailable. Run the tests in a fresh process.");
            }

            return Task.FromResult(current);
        }

        var ready = new TaskCompletionSource<Application>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ready.SetResult(application);
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    private sealed class GateJsonPayload
    {
        public string Value { get; set; } = string.Empty;
    }
}
