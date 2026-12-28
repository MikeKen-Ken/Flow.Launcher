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
using Flow.Launcher.Converters;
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

        // 3. PinyinAlphabet.Translate (real PinyinAlphabet + WordsHelper)
        var appSettings = new Settings { ShouldUsePinyin = true, UseDoublePinyin = false, UsePolyphonicPhraseOverrides = true };
        var pinyin = new PinyinAlphabet(appSettings);
        const string chineseSample = "重启 Flow Launcher";
        const string englishSample = "Visual Studio Code";
        for (var i = 0; i < 64; i++)
        {
            _ = pinyin.Translate(chineseSample);
            _ = pinyin.Translate(englishSample);
        }

        // 4. StringMatcher.FuzzyMatch (real matcher + PinyinAlphabet, prepared + non-match)
        var matcher = new StringMatcher(pinyin, appSettings);
        var preparedVsc = matcher.PrepareQuery("vsc");
        var preparedChongqi = matcher.PrepareQuery("chongqi");
        var preparedMiss = matcher.PrepareQuery("zzzzz");
        for (var i = 0; i < 64; i++)
        {
            _ = matcher.FuzzyMatch(preparedVsc, englishSample);
            _ = matcher.FuzzyMatch(preparedChongqi, "重启");
            _ = matcher.FuzzyMatch(preparedMiss, englishSample);
        }

        // 5. HighlightTextConverter.CollectSegments (0 B) + BuildSegments
        const string highlightSample = @"C:\Users\Developer\Documents\QuarterlyReport2026.pdf";
        int[] highlightIndices = [29, 30, 31, 32, 33, 34, 35, 36, 37];
        Span<(int Start, int Length, bool IsHighlighted)> segmentBuf = stackalloc (int, int, bool)[16];
        for (var i = 0; i < 64; i++)
        {
            _ = HighlightTextConverter.TryCollectSegments(highlightSample, highlightIndices, segmentBuf, out _);
            _ = HighlightTextConverter.BuildSegments(highlightSample, highlightIndices);
        }

        // 6. ResultBatchWindow.DelayAfter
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
            var (enTranslation, _) = pinyin.Translate(englishSample);
            if (translation.Length == 0 || enTranslation.Length == 0) Assert.Fail("Expected pinyin translation.");
        }
        var pinyinAlloc = GC.GetAllocatedBytesForCurrentThread() - pinyinBefore;

        var fuzzyBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var m1 = matcher.FuzzyMatch(preparedVsc, englishSample);
            var m2 = matcher.FuzzyMatch(preparedChongqi, "重启");
            if (!m1.Success || !m2.Success) Assert.Fail("Expected fuzzy matches to succeed.");
        }
        var fuzzyAlloc = GC.GetAllocatedBytesForCurrentThread() - fuzzyBefore;

        var fuzzyMissBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var miss = matcher.FuzzyMatch(preparedMiss, englishSample);
            if (miss.Success) Assert.Fail("Expected fuzzy miss.");
        }
        var fuzzyMissAlloc = GC.GetAllocatedBytesForCurrentThread() - fuzzyMissBefore;

        var collectBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var ok = HighlightTextConverter.TryCollectSegments(highlightSample, highlightIndices, segmentBuf, out var count);
            if (!ok || count == 0) Assert.Fail("Expected highlight segments.");
        }
        var collectAlloc = GC.GetAllocatedBytesForCurrentThread() - collectBefore;

        var highlightBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var segs = HighlightTextConverter.BuildSegments(highlightSample, highlightIndices);
            if (segs.Count == 0) Assert.Fail("Expected highlight segments.");
        }
        var highlightAlloc = GC.GetAllocatedBytesForCurrentThread() - highlightBefore;

        var batchDelayBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var isBurst = (i & 1) == 0;
            var delay = ResultBatchWindow.DelayAfter(TimeSpan.FromMilliseconds(isBurst ? 10 : 200));
            if (isBurst && delay <= TimeSpan.Zero) Assert.Fail("Expected positive burst batch delay.");
            if (!isBurst && delay != TimeSpan.Zero) Assert.Fail("Expected zero first-batch delay after idle gap.");
        }
        var batchDelayAlloc = GC.GetAllocatedBytesForCurrentThread() - batchDelayBefore;

        var gen2Delta = GC.CollectionCount(2) - gen2Before;

        TestContext.Out.WriteLine(
            $"[PerfGate] HotPaths 1000 ops: Matcher={matcherAlloc} B, Excluded={excludedAlloc} B, PinyinCacheHit={pinyinAlloc} B, FuzzyMatch={fuzzyAlloc} B, FuzzyMiss={fuzzyMissAlloc} B, HighlightCollect={collectAlloc} B, HighlightBuild={highlightAlloc} B, BatchDelay={batchDelayAlloc} B, Gen2Delta={gen2Delta}");

        Assert.Multiple(() =>
        {
            Assert.That(matcherAlloc, Is.EqualTo(0), "SearchPrecisionMatcher.IsMatch must allocate 0 B/op after warmup.");
            Assert.That(excludedAlloc, Is.EqualTo(0), "SearchManager.IsExcludedFile must allocate 0 B/op after warmup.");
            Assert.That(pinyinAlloc, Is.EqualTo(0), "PinyinAlphabet.Translate cache hit & English fast path must allocate 0 B/op after warmup.");
            Assert.That(fuzzyAlloc, Is.LessThanOrEqualTo(320_000), $"StringMatcher.FuzzyMatch regression ceiling exceeded: {fuzzyAlloc} B (was 1,784,000 B).");
            Assert.That(fuzzyMissAlloc, Is.LessThanOrEqualTo(48_000), $"StringMatcher.FuzzyMatch non-match ceiling exceeded: {fuzzyMissAlloc} B.");
            Assert.That(collectAlloc, Is.EqualTo(0), "HighlightTextConverter.CollectSegments must allocate 0 B/op after warmup.");
            Assert.That(highlightAlloc, Is.LessThanOrEqualTo(180_000), $"HighlightTextConverter.BuildSegments regression ceiling exceeded: {highlightAlloc} B.");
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
        var previousApi = App.API;
        var apiProp = typeof(App).GetProperty(nameof(App.API), BindingFlags.Static | BindingFlags.Public)!;
        apiProp.SetValue(null, Mock.Of<IPublicAPI>());
        try
        {
        const int totalItems = 200;
        const long maxDrainAllocBytes = 32 * 1024;
        using var resultsVm = new ResultsViewModel(new Settings(), null);
        var channel = Channel.CreateUnbounded<ResultsForUpdate>();
        var flushCount = 0;
        var totalDrained = 0;
        long consumerDrainAllocBytes = 0;

        // Warmup one-time ImageLoader.LoadingImage static init so standalone --filter runs measure steady-state drain alloc.
        _ = new ResultViewModel(new Result(), new Settings());

        ForceFullGc();
        var gen2Before = GC.CollectionCount(2);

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
                    resultsVm.AddResults(queue.Values, CancellationToken.None, reselect: false);
                    flushCount++;
                    queue.Clear();
                    lastFlush = System.Diagnostics.Stopwatch.GetTimestamp();
                }

                consumerDrainAllocBytes += GC.GetAllocatedBytesForCurrentThread() - allocBeforeDrain;
            }
        });

        for (var i = 0; i < totalItems; i++)
        {
            var pluginId = $"plugin-{i % 5}";
            var update = new ResultsForUpdate(
                [new Result { Title = $"item-{i}", PluginID = pluginId, Score = i % 10 }],
                new PluginMetadata { ID = pluginId, Name = "Gate" },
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
        var gen2Delta = GC.CollectionCount(2) - gen2Before;

        await TestContext.Out.WriteLineAsync(
            $"[PerfGate] ResultBatchWindow: Total={totalDrained}, Flushes={flushCount}, FinalCount={resultsVm.Results.Count}, ConsumerDrainAlloc={consumerDrainAllocBytes} B, Gen2Delta={gen2Delta}");

        Assert.Multiple(() =>
        {
            Assert.That(totalDrained, Is.EqualTo(totalItems));
            Assert.That(flushCount, Is.InRange(1, 20), "200 burst updates must coalesce to <= 20 flushes.");
            Assert.That(resultsVm.Results.Count, Is.EqualTo(5), "One latest result per plugin ID must remain in ResultsViewModel.");
            Assert.That(consumerDrainAllocBytes, Is.LessThanOrEqualTo(maxDrainAllocBytes),
                $"Consumer drain/flush loop (including real ResultsViewModel.AddResults) must allocate <= {maxDrainAllocBytes} B.");
            Assert.That(gen2Delta, Is.EqualTo(0), "Burst coalescing must not trigger Gen2 GC.");
        });
        }
        finally
        {
            apiProp.SetValue(null, previousApi);
        }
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

        var sampleIcon = Constant.DefaultIcon;
        Assert.That(File.Exists(sampleIcon), Is.True, $"Expected built-in icon at {sampleIcon}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-perfgate-img-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempTxtPath = Path.Combine(tempDir, $"uncached-{Guid.NewGuid():N}.txt");
        var tempPngPath = Path.Combine(tempDir, $"uncached-{Guid.NewGuid():N}.png");

        try
        {
            await File.WriteAllTextAsync(tempTxtPath, "perfgate thumbnail handle check");
            File.Copy(sampleIcon, tempPngPath, overwrite: true);

            Assert.Multiple(() =>
            {
                Assert.That(ImageLoader.CacheContainImage(tempTxtPath, false), Is.False);
                Assert.That(ImageLoader.CacheContainImage(tempPngPath, true), Is.False);
            });

            // Two-phase steady-state sampling: drain any deferred COM/WPF handles from prior tests first.
            for (var i = 0; i < 20; i++)
            {
                _ = await ImageLoader.LoadAsync(tempTxtPath, loadFullImage: false, cacheImage: false);
                _ = await ImageLoader.LoadAsync(tempPngPath, loadFullImage: true, cacheImage: false);
            }

            ForceFullGc();
            var processHandle = Process.GetCurrentProcess().Handle;
            // Settle baseline across an initial measured pass so negative deltas from prior fixtures cannot mask leaks.
            for (var i = 0; i < 50; i++)
            {
                _ = await ImageLoader.LoadAsync(tempTxtPath, loadFullImage: false, cacheImage: false);
                _ = await ImageLoader.LoadAsync(tempPngPath, loadFullImage: true, cacheImage: false);
            }

            ForceFullGc();
            var gdiBefore = (int)GetGuiResources(processHandle, GrGdiObjects);
            var userBefore = (int)GetGuiResources(processHandle, GrUserObjects);

            for (var i = 0; i < 200; i++)
            {
                _ = await ImageLoader.LoadAsync(tempTxtPath, loadFullImage: false, cacheImage: false);
            }

            for (var i = 0; i < 100; i++)
            {
                _ = await ImageLoader.LoadAsync(tempPngPath, loadFullImage: true, cacheImage: false);
            }

            ForceFullGc();
            var gdiDelta = (int)GetGuiResources(processHandle, GrGdiObjects) - gdiBefore;
            var userDelta = (int)GetGuiResources(processHandle, GrUserObjects) - userBefore;

            await TestContext.Out.WriteLineAsync(
                $"[PerfGate] ImageLoader uncached (200 shell HBITMAP + 100 WIC full): GdiDelta={gdiDelta}, UserDelta={userDelta}");

            Assert.Multiple(() =>
            {
                Assert.That(ImageLoader.CacheContainImage(tempTxtPath, false), Is.False, "Uncached txt path must stay out of ImageCache.");
                Assert.That(ImageLoader.CacheContainImage(tempPngPath, true), Is.False, "Uncached png path must stay out of ImageCache.");
                Assert.That(gdiDelta, Is.InRange(-4, 2), $"GDI handle delta out of steady-state bounds: delta={gdiDelta}");
                Assert.That(userDelta, Is.InRange(-4, 2), $"USER handle delta out of steady-state bounds: delta={userDelta}");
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
    public async Task ExplorerHostedPreview_100Results_AllocatesZeroLazyAndSingleHostControlAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001 // Runs on the WPF application STA dispatcher matching production UI thread affinity.
        await application.Dispatcher.InvokeAsync(() =>
        {
            var previousContext = Flow.Launcher.Plugin.Explorer.Main.Context;
            var rmContextField = typeof(ResultManager).GetField("Context", BindingFlags.Static | BindingFlags.NonPublic)!;
            var rmSettingsProp = typeof(ResultManager).GetProperty("Settings", BindingFlags.Static | BindingFlags.NonPublic)!;
            var previousRmContext = rmContextField.GetValue(null);
            var previousRmSettings = rmSettingsProp.GetValue(null);
            var api = new Mock<IPublicAPI>();
            api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
            api.Setup(a => a.FuzzySearch(It.IsAny<string>(), It.IsAny<string>()))
                .Returns(new Flow.Launcher.Plugin.SharedModels.MatchResult(true, Flow.Launcher.Plugin.SharedModels.SearchPrecisionScore.Regular));
            api.Setup(a => a.LoadImageAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns(ValueTask.FromResult<System.Windows.Media.ImageSource>(null));
            var context = new PluginInitContext { API = api.Object };
            Flow.Launcher.Plugin.Explorer.Main.Context = context;
            ResultManager.Init(context, new ExplorerSettings());
            Flow.Launcher.Plugin.Explorer.Views.PreviewPanel.ResetHostForTests();

            try
            {
                var query = new Query { ActionKeyword = string.Empty, Search = "item" };
                var results = new List<Result>(100);
                var lazyCount = 0;
                for (var i = 0; i < 100; i++)
                {
                    var r = ResultManager.CreateFileResult($@"C:\Docs\item_{i}.txt", query);
                    if (r.PreviewPanel != null) lazyCount++;
                    results.Add(r);
                }

                var mainVm = (MainViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
                var appSettings = new Settings();
                mainVm.ResultAreaColumn = 1;

                System.Windows.Controls.UserControl firstHost = null;
                var distinctHosts = new HashSet<System.Windows.Controls.UserControl>();
                foreach (var r in results)
                {
                    mainVm.PreviewSelectedItem = new ResultViewModel(r, appSettings);
                    var host = mainVm.CustomizedPreviewControl;
                    firstHost ??= host;
                    distinctHosts.Add(host);
                }

                TestContext.Out.WriteLine(
                    $"[PerfGate] ExplorerHostedPreview (100 results): LazyControls={lazyCount}, DistinctHostControls={distinctHosts.Count}");

                Assert.Multiple(() =>
                {
                    Assert.That(lazyCount, Is.EqualTo(0), "Explorer results must not allocate Lazy<UserControl>.");
                    Assert.That(distinctHosts.Count, Is.EqualTo(1), "Cycling 100 Explorer results must reuse exactly 1 PreviewPanel host.");
                    Assert.That(firstHost, Is.InstanceOf<Flow.Launcher.Plugin.Explorer.Views.PreviewPanel>());
                });
            }
            finally
            {
                Flow.Launcher.Plugin.Explorer.Views.PreviewPanel.ResetHostForTests();
                Flow.Launcher.Plugin.Explorer.Main.Context = previousContext;
                rmContextField.SetValue(null, previousRmContext);
                rmSettingsProp.SetValue(null, previousRmSettings);
            }
        });
#pragma warning restore VSTHRD001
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
