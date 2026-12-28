using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.Image;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.Resources.Controls;
using Flow.Launcher.ViewModel;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
[Category("PerfGate")]
[NonParallelizable]
public class PerfGateV2Tests
{
    [Test]
    public async Task ResultListBox_IncrementalRefresh_ReusesContainersAndStaysWithinBudgetAsync()
    {
        var previousApi = App.API;
        SetAppApi(new StubPublicApi());

        try
        {
            var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var savedResources = application.Resources;
                var savedWindow = application.MainWindow;
                var savedShutdownMode = application.ShutdownMode;
                Window window = null;

                var settings = new Settings
                {
                    MaxResultsToShow = 6,
                    ShowBadges = false,
                    ShowOpenResultHotkey = true
                };
                using var resultsVm = new ResultsViewModel(settings, null);

                try
                {
                    application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    LoadFlowLauncherTestResources(application);

                    var listBox = new ResultListBox { DataContext = resultsVm };
                    window = new Window
                    {
                        Width = 620,
                        Height = 420,
                        Left = -10000,
                        Top = -10000,
                        ShowInTaskbar = false,
                        AllowsTransparency = false,
                        WindowStyle = WindowStyle.None,
                        Content = listBox
                    };
                    application.MainWindow = window;

                    // Warmup one-time static init (ImageLoader.LoadingImage, HighlightTextConverter, etc.).
                    _ = new ResultViewModel(new Result { Title = "Warmup", SubTitle = "Sub" }, settings);

                    window.Show();
                    resultsVm.AddResults(BuildSampleResults("seed", 100), "gate-plugin");
                    listBox.UpdateLayout();

                    var initialContainers = new ListBoxItem[settings.MaxResultsToShow];
                    for (var i = 0; i < initialContainers.Length; i++)
                    {
                        initialContainers[i] = listBox.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
                        Assert.That(initialContainers[i], Is.Not.Null, $"Expected initial realized container at index {i}.");
                    }

                    // Warmup 5 refreshes.
                    for (var w = 0; w < 5; w++)
                    {
                        resultsVm.AddResults(BuildSampleResults($"warm-{w}", 100), "gate-plugin");
                        listBox.UpdateLayout();
                    }

                    // Pre-build 30 batches so measurement isolates UI refresh + layout work.
                    var batches = new List<Result>[30];
                    for (var r = 0; r < batches.Length; r++)
                    {
                        batches[r] = BuildSampleResults($"refresh-{r}", 100);
                    }

                    ForceFullGc();

                    var latenciesMs = new double[batches.Length];
                    long totalAllocBytes = 0;

                    for (var r = 0; r < batches.Length; r++)
                    {
                        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                        var start = System.Diagnostics.Stopwatch.GetTimestamp();

                        resultsVm.AddResults(batches[r], "gate-plugin");
                        listBox.UpdateLayout();

                        latenciesMs[r] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        totalAllocBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                    }

                    var p50Ms = Percentile(latenciesMs, 0.50);
                    var p95Ms = Percentile(latenciesMs, 0.95);
                    var avgAllocBytes = totalAllocBytes / batches.Length;

                    var realizedCount = 0;
                    for (var i = 0; i < 100; i++)
                    {
                        if (listBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem)
                            realizedCount++;
                    }

                    // Verify container reuse via ReferenceEquals after all 30 refreshes.
                    var allContainersReused = true;
                    for (var i = 0; i < initialContainers.Length; i++)
                    {
                        var current = listBox.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
                        if (!ReferenceEquals(initialContainers[i], current))
                        {
                            allContainersReused = false;
                            break;
                        }
                    }

                    // Verify removed outer <Button> wrapper and non-rounded ImageIcon.Clip == null.
                    var firstContainer = initialContainers[0];
                    var contentPresenter = FindVisualChild<ContentPresenter>(firstContainer);
                    var templateRoot = contentPresenter != null && VisualTreeHelper.GetChildrenCount(contentPresenter) > 0
                        ? VisualTreeHelper.GetChild(contentPresenter, 0)
                        : null;
                    var imageIcon = FindVisualChild<Image>(firstContainer, static img => img.Name == "ImageIcon");

                    TestContext.Out.WriteLine(
                        $"[PerfGateV2] IncrementalRefresh(30x100): P50={p50Ms:F2} ms, P95={p95Ms:F2} ms, AvgAlloc={avgAllocBytes:N0} B, Realized={realizedCount}, Reused={allContainersReused}");

                    Assert.Multiple(() =>
                    {
                        Assert.That(allContainersReused, Is.True,
                            "Visible ListBoxItem containers must be reused across incremental refreshes (fails on Reset).");
                        Assert.That(realizedCount, Is.LessThanOrEqualTo(settings.MaxResultsToShow + 4),
                            $"Realized containers must remain virtualized (got {realizedCount}).");
#if DEBUG
                        Assert.That(p50Ms, Is.LessThanOrEqualTo(16.67),
                            $"Debug median 100-item refresh P50={p50Ms:F2} ms exceeded 16.67 ms (pre-S1-1 was 35-59 ms).");
                        Assert.That(p95Ms, Is.LessThanOrEqualTo(25.0),
                            $"Debug P95 100-item refresh P95={p95Ms:F2} ms exceeded 25.0 ms.");
#else
                        Assert.That(p50Ms, Is.LessThanOrEqualTo(12.5),
                            $"Release median 100-item refresh P50={p50Ms:F2} ms exceeded 12.5 ms.");
                        Assert.That(p95Ms, Is.LessThanOrEqualTo(18.0),
                            $"Release P95 100-item refresh P95={p95Ms:F2} ms exceeded 18.0 ms.");
#endif
                        Assert.That(avgAllocBytes, Is.LessThanOrEqualTo(920 * 1024),
                            $"Average UI alloc per 100-item refresh ({avgAllocBytes:N0} B) exceeded 920 KB (pre-S1-1 was 2.62 MB).");
                        Assert.That(templateRoot, Is.InstanceOf<Grid>(),
                            "ResultListBox item template root must be Grid directly without an outer Button wrapper.");
                        Assert.That(imageIcon, Is.Not.Null);
                        Assert.That(imageIcon!.Clip, Is.Null,
                            "Non-rounded icons must leave ImageIcon.Clip null.");
                    });
                }
                finally
                {
                    window?.Close();
                    application.Resources = savedResources;
                    application.MainWindow = savedWindow;
                    application.ShutdownMode = savedShutdownMode;
                }
            });
#pragma warning restore VSTHRD001
        }
        finally
        {
            SetAppApi(previousApi);
        }
    }

    [Test]
    public async Task ResultListBox_ArrowNavigation_StaysWithin8msAndLowAllocAsync()
    {
        var previousApi = App.API;
        SetAppApi(new StubPublicApi());

        try
        {
            var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var savedResources = application.Resources;
                var savedWindow = application.MainWindow;
                var savedShutdownMode = application.ShutdownMode;
                Window window = null;

                var settings = new Settings
                {
                    MaxResultsToShow = 6,
                    ShowBadges = false,
                    ShowOpenResultHotkey = true
                };
                using var resultsVm = new ResultsViewModel(settings, null);

                try
                {
                    application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    LoadFlowLauncherTestResources(application);

                    var listBox = new ResultListBox { DataContext = resultsVm };
                    window = new Window
                    {
                        Width = 620,
                        Height = 420,
                        Left = -10000,
                        Top = -10000,
                        ShowInTaskbar = false,
                        AllowsTransparency = false,
                        WindowStyle = WindowStyle.None,
                        Content = listBox
                    };
                    application.MainWindow = window;

                    window.Show();
                    resultsVm.AddResults(BuildSampleResults("nav", 100), "gate-plugin");
                    listBox.UpdateLayout();

                    // Warmup 10 selection moves (crossing viewport boundary to warm scroll/recycle path).
                    for (var w = 0; w < 10; w++)
                    {
                        resultsVm.SelectNextResult();
                        listBox.UpdateLayout();
                    }
                    resultsVm.SelectFirstResult();
                    listBox.UpdateLayout();

                    ForceFullGc();

                    // 1. In-viewport arrow navigation (indices 0..5, no container recycling).
                    const int steps = 30;
                    var inViewLatenciesMs = new double[steps];
                    long inViewAllocBytes = 0;
                    var movingDown = true;

                    for (var s = 0; s < steps; s++)
                    {
                        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                        var start = System.Diagnostics.Stopwatch.GetTimestamp();

                        if (movingDown)
                        {
                            resultsVm.SelectNextResult();
                            if (resultsVm.SelectedIndex >= settings.MaxResultsToShow - 1)
                                movingDown = false;
                        }
                        else
                        {
                            resultsVm.SelectPrevResult();
                            if (resultsVm.SelectedIndex <= 0)
                                movingDown = true;
                        }

                        listBox.UpdateLayout();

                        inViewLatenciesMs[s] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        inViewAllocBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                    }

                    var inViewP50Ms = Percentile(inViewLatenciesMs, 0.50);
                    var inViewP95Ms = Percentile(inViewLatenciesMs, 0.95);
                    var inViewAvgAlloc = inViewAllocBytes / steps;

                    // 2. Scroll arrow navigation (30 steps of SelectNextResult scrolling virtualized rows).
                    var scrollLatenciesMs = new double[steps];
                    long scrollAllocBytes = 0;

                    for (var s = 0; s < steps; s++)
                    {
                        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                        var start = System.Diagnostics.Stopwatch.GetTimestamp();

                        resultsVm.SelectNextResult();
                        listBox.UpdateLayout();

                        scrollLatenciesMs[s] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        scrollAllocBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                    }

                    var scrollP50Ms = Percentile(scrollLatenciesMs, 0.50);
                    var scrollP95Ms = Percentile(scrollLatenciesMs, 0.95);
                    var scrollAvgAlloc = scrollAllocBytes / steps;

                    TestContext.Out.WriteLine(
                        $"[PerfGateV2] ArrowNavigation(30 steps): InViewport[P50={inViewP50Ms:F2} ms, P95={inViewP95Ms:F2} ms, AvgAlloc={inViewAvgAlloc:N0} B], Scroll[P50={scrollP50Ms:F2} ms, P95={scrollP95Ms:F2} ms, AvgAlloc={scrollAvgAlloc:N0} B]");

                    Assert.Multiple(() =>
                    {
                        Assert.That(inViewP95Ms, Is.LessThanOrEqualTo(8.33),
                            $"In-viewport arrow navigation P95={inViewP95Ms:F2} ms exceeded 8.33 ms (120Hz frame budget).");
                        Assert.That(inViewAvgAlloc, Is.LessThanOrEqualTo(56 * 1024),
                            $"In-viewport arrow navigation avg alloc ({inViewAvgAlloc:N0} B) exceeded 56 KB (pre-S1-1 was 224 KB).");
                        Assert.That(scrollP50Ms, Is.LessThanOrEqualTo(8.33),
                            $"Scroll arrow navigation P50={scrollP50Ms:F2} ms exceeded 8.33 ms.");
                        Assert.That(scrollP95Ms, Is.LessThanOrEqualTo(16.67),
                            $"Scroll arrow navigation P95={scrollP95Ms:F2} ms exceeded 16.67 ms.");
                        Assert.That(scrollAvgAlloc, Is.LessThanOrEqualTo(220 * 1024),
                            $"Scroll arrow navigation avg alloc ({scrollAvgAlloc:N0} B) exceeded 220 KB.");
                    });
                }
                finally
                {
                    window?.Close();
                    application.Resources = savedResources;
                    application.MainWindow = savedWindow;
                    application.ShutdownMode = savedShutdownMode;
                }
            });
#pragma warning restore VSTHRD001
        }
        finally
        {
            SetAppApi(previousApi);
        }
    }

    [Test]
    public async Task CollapsedPreviewAndHiddenBadge_TriggerZeroImageLoadsAndZeroMarkdownParsesAsync()
    {
        // Verify real MainWindow.xaml binds Preview to ActivePreviewItem and gates PreviewMarkdownScrollViewer behind a lazy DataTrigger.
        var mainWindowDoc = XDocument.Load(Path.Combine(FindRepoRoot(), "Flow.Launcher", "MainWindow.xaml"));
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var previewGrid = mainWindowDoc.Descendants()
            .Single(e => e.Name.LocalName == "Grid" && (e.Attribute(xNs + "Name")?.Value ?? e.Attribute("Name")?.Value) == "Preview");
        var previewInnerBorder = previewGrid.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Border" && e.Attribute("DataContext") != null);
        Assert.That(previewInnerBorder?.Attribute("DataContext")?.Value, Is.EqualTo("{Binding ActivePreviewItem, Mode=OneWay}"),
            "MainWindow.xaml Preview inner Border must bind DataContext to ActivePreviewItem (Mode=OneWay).");

        var markdownHostElem = previewGrid.Descendants()
            .Single(e => e.Name.LocalName == "ContentControl" && (e.Attribute(xNs + "Name")?.Value ?? e.Attribute("Name")?.Value) == "MarkdownPreviewHost");
        var lazyTrigger = markdownHostElem.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "DataTrigger"
                && e.Attribute("Binding")?.Value == "{Binding IsMarkdownPreview}"
                && e.Attribute("Value")?.Value == "True");
        Assert.That(lazyTrigger, Is.Not.Null,
            "MarkdownPreviewHost must gate ContentTemplate inside a DataTrigger on IsMarkdownPreview == True.");
        Assert.That(lazyTrigger!.Descendants().Any(e => e.Name.LocalName == "PreviewMarkdownScrollViewer"), Is.True,
            "MarkdownPreviewHost lazy DataTrigger ContentTemplate must contain PreviewMarkdownScrollViewer.");
        var eagerViewers = previewGrid.Descendants()
            .Where(e => e.Name.LocalName == "PreviewMarkdownScrollViewer"
                && !e.Ancestors().Any(a => a.Name.LocalName == "DataTemplate"))
            .ToList();
        Assert.That(eagerViewers, Is.Empty,
            "MainWindow.xaml Preview must not contain an eager PreviewMarkdownScrollViewer outside a lazy DataTemplate.");

        var previousApi = App.API;
        var fullImageLoadCalls = 0;
        var badgeLoadCalls = 0;
        var api = CreateMockApi((path, loadFullImage, _) =>
        {
            if (loadFullImage)
                Interlocked.Increment(ref fullImageLoadCalls);
            if (!string.IsNullOrEmpty(path) && path.Contains("badge_", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref badgeLoadCalls);
        });
        SetAppApi(api.Object);

        try
        {
            var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var savedResources = application.Resources;
                var savedWindow = application.MainWindow;
                var savedShutdownMode = application.ShutdownMode;
                var hadMarkdownViewerBefore = PreviewMarkdownScrollViewer.HasAnyInstance;
                Window window = null;

                var settings = new Settings
                {
                    MaxResultsToShow = 6,
                    ShowBadges = false,
                    AlwaysPreview = false
                };

                var mainVm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
                typeof(MainViewModel).GetField("<Settings>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(mainVm, settings);

                using var resultsVm = new ResultsViewModel(settings, mainVm);
                typeof(MainViewModel).GetField("<Results>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(mainVm, resultsVm);
                typeof(MainViewModel).GetField("_selectedResults", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(mainVm, resultsVm);

                // Collapsed preview state (ResultAreaColumnPreviewHidden = 3).
                mainVm.ResultAreaColumn = 3;

                try
                {
                    application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    LoadFlowLauncherTestResources(application);

                    var rootGrid = new Grid();
                    rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
                    rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });

                    var listBox = new ResultListBox { DataContext = resultsVm };
                    Grid.SetColumn(listBox, 0);
                    rootGrid.Children.Add(listBox);

                    // Host the exact MainWindow preview XAML pattern (ActivePreviewItem + MarkdownPreviewHost lazy DataTemplate).
                    var previewPane = CreateMainWindowPreviewHost(mainVm);
                    Grid.SetColumn(previewPane, 1);
                    rootGrid.Children.Add(previewPane);

                    window = new Window
                    {
                        Width = 680,
                        Height = 420,
                        Left = -10000,
                        Top = -10000,
                        ShowInTaskbar = false,
                        AllowsTransparency = false,
                        WindowStyle = WindowStyle.None,
                        Content = rootGrid
                    };
                    application.MainWindow = window;

                    var items = new List<Result>(20);
                    for (var i = 0; i < 20; i++)
                    {
                        var isMarkdown = (i & 1) == 0;
                        items.Add(new Result
                        {
                            Title = $"PreviewItem-{i}",
                            SubTitle = $"Sub-{i}",
                            IcoPath = $@"C:\fake\icon_{i}.png",
                            BadgeIcoPath = $@"C:\fake\badge_{i}.png",
                            ShowBadge = true,
                            Score = 100 - i,
                            PluginID = "gate-plugin",
                            Preview = new Result.PreviewInfo
                            {
                                PreviewImagePath = $@"C:\fake\preview_{i}.png",
                                Description = $"# Heading {i}\n\n```csharp\nvar value = {i};\n```",
                                ContentType = isMarkdown ? PreviewContentType.Markdown : PreviewContentType.ImageWithText
                            }
                        });
                    }

                    window.Show();
                    resultsVm.AddResults(items, "gate-plugin");
                    mainVm.PreviewSelectedItem = resultsVm.SelectedItem;
                    window.UpdateLayout();

                    var markdownHost = FindVisualChild<ContentControl>(previewPane, static c => c.Name == "MarkdownPreviewHost");
                    Assert.That(markdownHost, Is.Not.Null);

                    for (var step = 0; step < 20; step++)
                    {
                        Assert.That(mainVm.InternalPreviewVisible, Is.False);
                        Assert.That(mainVm.ActivePreviewItem, Is.Null,
                            "ActivePreviewItem must remain null while InternalPreviewVisible is false.");
                        Assert.That(FindVisualChild<PreviewMarkdownScrollViewer>(markdownHost!), Is.Null,
                            "MarkdownPreviewHost must not instantiate PreviewMarkdownScrollViewer while preview is collapsed.");

                        resultsVm.SelectNextResult();
                        mainVm.PreviewSelectedItem = resultsVm.SelectedItem;
                        window.UpdateLayout();
                    }

                    // Also ensure direct ResultViewModel getter guards hold when ShowBadges=false or IsMarkdownPreview=true.
                    foreach (var rvm in resultsVm.Results)
                    {
                        _ = rvm.BadgeImage;
                        if (rvm.IsMarkdownPreview)
                            _ = rvm.PreviewImage;
                    }

                    TestContext.Out.WriteLine(
                        $"[PerfGateV2] CollapsedPreviewAndHiddenBadge (20 items): FullImageLoads={fullImageLoadCalls}, BadgeLoads={badgeLoadCalls}, HasAnyMarkdownInstance={PreviewMarkdownScrollViewer.HasAnyInstance}");

                    Assert.Multiple(() =>
                    {
                        Assert.That(fullImageLoadCalls, Is.EqualTo(0),
                            "Collapsed preview must trigger zero LoadImageAsync(..., loadFullImage: true) calls.");
                        Assert.That(badgeLoadCalls, Is.EqualTo(0),
                            "ShowBadges=false must trigger zero badge LoadImageAsync calls.");
                        Assert.That(FindVisualChild<PreviewMarkdownScrollViewer>(markdownHost!), Is.Null,
                            "Collapsed preview must instantiate zero PreviewMarkdownScrollViewer controls.");
                        if (!hadMarkdownViewerBefore)
                        {
                            Assert.That(PreviewMarkdownScrollViewer.HasAnyInstance, Is.False,
                                "PreviewMarkdownScrollViewer.HasAnyInstance must remain false when no Markdown preview was opened.");
                        }
                    });
                }
                finally
                {
                    window?.Close();
                    application.Resources = savedResources;
                    application.MainWindow = savedWindow;
                    application.ShutdownMode = savedShutdownMode;
                }
            });
#pragma warning restore VSTHRD001
        }
        finally
        {
            SetAppApi(previousApi);
        }
    }

    [Test]
    public async Task ResultBatchWindow_FirstBatch_HasZeroArtificialTimerStallAsync()
    {
        Assert.That(ResultBatchWindow.FirstBatchDelay, Is.EqualTo(TimeSpan.Zero),
            "ResultBatchWindow.FirstBatchDelay must be TimeSpan.Zero.");

        // Warmup both idle and burst wait paths so JIT/timer pool is initialized before timing trials.
        await ResultBatchWindow.WaitForNextBatchAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        await ResultBatchWindow.WaitForNextBatchAsync(TimeSpan.FromMilliseconds(1)).ConfigureAwait(false);

        const int trials = 10;
        var channel = Channel.CreateUnbounded<int>();
        var trialSignal = new SemaphoreSlim(0, trials);
        var latenciesMs = new double[trials];
        long writeTimestamp = 0;

        var consumer = Task.Run(async () =>
        {
            var reader = channel.Reader;
            long lastFlush = 0;

            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var sinceLastFlush = lastFlush == 0
                    ? TimeSpan.MaxValue
                    : System.Diagnostics.Stopwatch.GetElapsedTime(lastFlush);
                await ResultBatchWindow.WaitForNextBatchAsync(sinceLastFlush).ConfigureAwait(false);

                while (reader.TryRead(out var index))
                {
                    latenciesMs[index] = System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref writeTimestamp)).TotalMilliseconds;
                    lastFlush = System.Diagnostics.Stopwatch.GetTimestamp();
                    trialSignal.Release();
                }
            }
        });

        for (var i = 0; i < trials; i++)
        {
            // Wait >= BurstThreshold (100ms) so every trial models a fresh first batch after idle.
            await Task.Delay(150).ConfigureAwait(false);
            Volatile.Write(ref writeTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
            channel.Writer.TryWrite(i);
            await trialSignal.WaitAsync().ConfigureAwait(false);
        }

        channel.Writer.Complete();
        await consumer.ConfigureAwait(false);

        var p50Ms = Percentile(latenciesMs, 0.50);
        var p95Ms = Percentile(latenciesMs, 0.95);

        await TestContext.Out.WriteLineAsync(
            $"[PerfGateV2] ResultBatchWindow FirstBatch (10 trials): P50={p50Ms:F2} ms, P95={p95Ms:F2} ms");

        Assert.That(p95Ms, Is.LessThanOrEqualTo(5.0),
            $"First-batch P95 latency ({p95Ms:F2} ms) exceeded 5.0 ms (pre-S1-2 Task.Delay(4ms) slept ~15.6 ms).");

        // Verify burst coalescing path (~8ms high-res WaitableTimer beats Windows 15.6ms default timer).
        var burstLatenciesMs = new double[trials];
        for (var i = 0; i < trials; i++)
        {
            var burstStart = System.Diagnostics.Stopwatch.GetTimestamp();
            await ResultBatchWindow.WaitForNextBatchAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None).ConfigureAwait(false);
            burstLatenciesMs[i] = System.Diagnostics.Stopwatch.GetElapsedTime(burstStart).TotalMilliseconds;
        }

        var burstP50Ms = Percentile(burstLatenciesMs, 0.50);
        await TestContext.Out.WriteLineAsync(
            $"[PerfGateV2] ResultBatchWindow BurstWait (10 trials): P50={burstP50Ms:F2} ms");
        Assert.That(burstP50Ms, Is.LessThan(14.0),
            $"Burst wait median ({burstP50Ms:F2} ms) must stay below 14.0 ms (beating Windows 15.6 ms clock).");

        // Verify pre-cancelled token and deterministic mid-wait cancellation cancel cleanly without hanging.
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var preCancelledTask = ResultBatchWindow.WaitForNextBatchAsync(TimeSpan.FromMilliseconds(10), preCancelled.Token);
        Assert.That(preCancelledTask.IsCanceled, Is.True, "Pre-cancelled token must return a canceled ValueTask immediately.");

        using var rapidCts = new CancellationTokenSource();
        var pendingWait = ResultBatchWindow.WaitForNextBatchAsync(TimeSpan.FromMilliseconds(10), rapidCts.Token);
        Assert.That(pendingWait.IsCompleted, Is.False, "Burst wait should be pending before cancellation.");
        rapidCts.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await pendingWait.ConfigureAwait(false));
    }

    [Test]
    public async Task ProgramPlugin_MemoryCache_EnforcesSizeLimitOnEmptyResults()
    {
        var programMainType = typeof(Flow.Launcher.Plugin.Program.Main);
        var win32Prop = programMainType.GetProperty("_win32s", BindingFlags.Static | BindingFlags.NonPublic)!;
        var uwpsProp = programMainType.GetProperty("_uwps", BindingFlags.Static | BindingFlags.NonPublic)!;
        var settingsProp = programMainType.GetProperty("_settings", BindingFlags.Static | BindingFlags.NonPublic)!;
        var contextProp = programMainType.GetProperty("Context", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cacheField = programMainType.GetField("cache", BindingFlags.Static | BindingFlags.NonPublic)!;
        var resetCacheMethod = programMainType.GetMethod("ResetCache", BindingFlags.Static | BindingFlags.NonPublic)!;

        var previousWin32s = win32Prop.GetValue(null);
        var previousUwps = uwpsProp.GetValue(null);
        var previousSettings = settingsProp.GetValue(null);
        var previousContext = contextProp.GetValue(null);

        try
        {
            win32Prop.SetValue(null, new List<Flow.Launcher.Plugin.Program.Programs.Win32>());
            uwpsProp.SetValue(null, new List<Flow.Launcher.Plugin.Program.Programs.UWPApp>());
            settingsProp.SetValue(null, new Flow.Launcher.Plugin.Program.Settings
            {
                HideDuplicatedWindowsApp = false,
                HideUninstallers = false
            });
            contextProp.SetValue(null, new PluginInitContext
            {
                API = new StubPublicApi(),
                CurrentPluginMetadata = new PluginMetadata { ID = "program-gate", Name = "Program" }
            });
            resetCacheMethod.Invoke(null, null);

            var plugin = new Flow.Launcher.Plugin.Program.Main();
            for (var i = 0; i < 3000; i++)
            {
                var results = await plugin.QueryAsync(
                    new Query { Search = $"empty_gate_query_{i}_{Guid.NewGuid():N}" },
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(results, Is.Empty);
            }

            // Allow MemoryCache background compaction (SizeLimit = 1560) to finish settling.
            var currentCache = cacheField.GetValue(null)!;
            var countProp = currentCache.GetType().GetProperty("Count")!;
            var deadline = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency;
            var finalCount = (int)countProp.GetValue(currentCache)!;
            while (finalCount > 1600 && System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
            {
                await Task.Delay(20).ConfigureAwait(false);
                finalCount = (int)countProp.GetValue(currentCache)!;
            }

            await TestContext.Out.WriteLineAsync($"[PerfGateV2] ProgramPlugin MemoryCache count after 3000 empty queries: {finalCount}");
            Assert.That(finalCount, Is.LessThanOrEqualTo(1600),
                $"Program plugin MemoryCache must bound empty-result entries via SetSize(Math.Max(1, count)); got {finalCount}.");
        }
        finally
        {
            resetCacheMethod.Invoke(null, null);
            win32Prop.SetValue(null, previousWin32s);
            uwpsProp.SetValue(null, previousUwps);
            settingsProp.SetValue(null, previousSettings);
            contextProp.SetValue(null, previousContext);
        }
    }

    [Test]
    public async Task ImageLoader_UncachedAndOffUi_NeverRunsHashOrRetryOnUiThreadAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-imageloader-gate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var warmupPng = Path.Combine(tempDir, $"warm_{Guid.NewGuid():N}.png");
        var uncachedPng = Path.Combine(tempDir, $"uncached_{Guid.NewGuid():N}.png");
        var retryPng = Path.Combine(tempDir, $"retry_{Guid.NewGuid():N}.png");
        var previewPng = Path.Combine(tempDir, $"preview_{Guid.NewGuid():N}.png");

        var pngBytes = CreateMinimal1x1Png();
        File.WriteAllBytes(warmupPng, pngBytes);
        File.WriteAllBytes(uncachedPng, pngBytes);
        File.WriteAllBytes(retryPng, pngBytes);
        File.WriteAllBytes(previewPng, pngBytes);

        await ImageLoader.WaitForPreloadIdleForTestsAsync().ConfigureAwait(false);

        var previousHashGen = ImageLoader.HashGenerator;
        var previousThumbLoader = ImageLoader.ShellThumbnailLoader;
        var countingHash = new CountingImageHashGenerator();
        ImageLoader.HashGenerator = countingHash;

        try
        {
            var application = await GetApplicationAsync();
            var uiThreadId = application.Dispatcher.Thread.ManagedThreadId;

            var recordedThumbThreads = new List<int>();
            var shouldThrowOnFirstThumb = false;
            var thumbCalls = 0;

            ImageLoader.ShellThumbnailLoader = (_, _, _) =>
            {
                lock (recordedThumbThreads)
                {
                    recordedThumbThreads.Add(Thread.CurrentThread.ManagedThreadId);
                }

                if (shouldThrowOnFirstThumb && Interlocked.Increment(ref thumbCalls) == 1)
                {
                    throw new InvalidOperationException("Simulated shell thumbnail failure");
                }

                var bmp = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[] { 255, 255, 255, 255 }, 4);
                bmp.Freeze();
                return bmp;
            };

            // Warmup JIT & static paths once before timing UI synchronous block.
            await ImageLoader.LoadAsync(warmupPng, loadFullImage: false, cacheImage: false).ConfigureAwait(false);
            countingHash.Reset();
            lock (recordedThumbThreads)
            {
                recordedThumbThreads.Clear();
            }

            // 1. Measure UI synchronous block & off-UI execution for cacheImage == false.
            double syncBlockMs = 0;
            ValueTask<ImageSource> uncachedTask = default;
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                uncachedTask = ImageLoader.LoadAsync(uncachedPng, loadFullImage: false, cacheImage: false);
                syncBlockMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            });
#pragma warning restore VSTHRD001

            var uncachedImg = await uncachedTask.ConfigureAwait(false);

            // 2. Trigger fallback/retry path from UI thread and verify neither attempt nor retry runs on UI thread.
            shouldThrowOnFirstThumb = true;
            thumbCalls = 0;
            double retrySyncBlockMs = 0;
            ValueTask<ImageSource> retryTask = default;
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                retryTask = ImageLoader.LoadAsync(retryPng, loadFullImage: false, cacheImage: false);
                retrySyncBlockMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            });
#pragma warning restore VSTHRD001

            var retryImg = await retryTask.ConfigureAwait(false);
            var uncachedHashCount = countingHash.TotalCount;

            // 3. Verify preview full-image load uses separate PreviewImageCache without evicting/hashing when uncached.
            var previewBefore = ImageLoader.PreviewCacheSize();
            var previewImg = await ImageLoader.LoadAsync(previewPng, loadFullImage: true, cacheImage: true).ConfigureAwait(false);
            var previewAfter = ImageLoader.PreviewCacheSize();

            int[] thumbThreadsSnapshot;
            lock (recordedThumbThreads)
            {
                thumbThreadsSnapshot = [.. recordedThumbThreads];
            }

            await TestContext.Out.WriteLineAsync(
                $"[PerfGateV2] ImageLoader OffUi: SyncBlock={syncBlockMs:F3} ms, RetrySyncBlock={retrySyncBlockMs:F3} ms, UncachedHashCalls={uncachedHashCount}, PreviewCache={previewBefore}->{previewAfter}");

            Assert.Multiple(() =>
            {
                Assert.That(uncachedImg, Is.Not.Null);
                Assert.That(retryImg, Is.Not.Null);
                Assert.That(previewImg, Is.Not.Null);
                Assert.That(uncachedHashCount, Is.EqualTo(0),
                    "GetHashFromImage must never be invoked when cacheImage == false.");
                Assert.That(syncBlockMs, Is.LessThan(1.0),
                    $"UI synchronous block ({syncBlockMs:F3} ms) exceeded 1.0 ms.");
                Assert.That(retrySyncBlockMs, Is.LessThan(1.0),
                    $"Retry UI synchronous block ({retrySyncBlockMs:F3} ms) exceeded 1.0 ms.");
                Assert.That(thumbThreadsSnapshot, Is.Not.Empty);
                Assert.That(thumbThreadsSnapshot, Has.None.EqualTo(uiThreadId),
                    "ShellThumbnailLoader and retry/fallback must never execute on the UI thread.");
                Assert.That(previewAfter, Is.GreaterThanOrEqualTo(previewBefore));
            });
        }
        finally
        {
            await ImageLoader.WaitForPreloadIdleForTestsAsync().ConfigureAwait(false);
            ImageLoader.HashGenerator = previousHashGen;
            ImageLoader.ShellThumbnailLoader = previousThumbLoader;
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    private sealed class CountingImageHashGenerator : IImageHashGenerator
    {
        private int _count;

        public int TotalCount => Volatile.Read(ref _count);

        public void Reset() => Volatile.Write(ref _count, 0);

        public string GetHashFromImage(ImageSource image)
        {
            Interlocked.Increment(ref _count);
            return null;
        }
    }

    private static byte[] CreateMinimal1x1Png() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0xF8, 0xCF, 0xC0, 0xF0,
        0x1F, 0x00, 0x05, 0x00, 0x01, 0xFF, 0x89, 0x99,
        0x3D, 0x1D, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45,
        0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
    ];

    private static List<Result> BuildSampleResults(string prefix, int count)
    {
        var results = new List<Result>(count);
        for (var i = 0; i < count; i++)
        {
            results.Add(new Result
            {
                Title = $"{prefix}-Result-{i}",
                SubTitle = $@"C:\Workspace\Project\{prefix}\file_{i}.cs",
                Score = count - i,
                PluginID = "gate-plugin",
                RoundedIcon = false
            });
        }

        return results;
    }

    private static Mock<IPublicAPI> CreateMockApi(Action<string, bool, bool> onLoadImage = null)
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        api.Setup(a => a.FuzzySearch(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Flow.Launcher.Plugin.SharedModels.MatchResult(false, Flow.Launcher.Plugin.SharedModels.SearchPrecisionScore.Regular));
        api.Setup(a => a.LoadImageAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns((string path, bool loadFullImage, bool cacheImage) =>
            {
                onLoadImage?.Invoke(path, loadFullImage, cacheImage);
                return ValueTask.FromResult<ImageSource>(null);
            });
        return api;
    }

    private sealed class StubPublicApi : IPublicAPI
    {
        private static readonly Flow.Launcher.Plugin.SharedModels.MatchResult NoMatch =
            new(false, Flow.Launcher.Plugin.SharedModels.SearchPrecisionScore.Regular);

        public string GetTranslation(string key) => key;
        public Flow.Launcher.Plugin.SharedModels.MatchResult FuzzySearch(string query, string stringToCompare) => NoMatch;
        public ValueTask<ImageSource> LoadImageAsync(string path, bool loadFullImage = false, bool cacheImage = true) =>
            ValueTask.FromResult<ImageSource>(null);
        public void ChangeQuery(string query, bool requery = false) { }
        public void RestartApp() { }
        public void ShellRun(string cmd, string filename = "cmd.exe") { }
        public void CopyToClipboard(string text, bool directCopy = false, bool showDefaultNotification = true) { }
        public void SaveAppAllSettings() { }
        public void SavePluginSettings() { }
        public Task ReloadAllPluginData() => Task.CompletedTask;
        public void CheckForNewUpdate() { }
        public void ShowMsgError(string title, string subTitle = "") { }
        public void ShowMsgErrorWithButton(string title, string buttonText, Action buttonAction, string subTitle = "") { }
        public void ShowMsg(string title, string subTitle = "", string iconPath = "") { }
        public void ShowMsg(string title, string subTitle, string iconPath, bool useMainWindowAsOwner = true) { }
        public void ShowMsgWithButton(string title, string buttonText, Action buttonAction, string subTitle = "", string iconPath = "") { }
        public void ShowMsgWithButton(string title, string buttonText, Action buttonAction, string subTitle, string iconPath, bool useMainWindowAsOwner = true) { }
        public void OpenSettingDialog() { }
        public bool OpenPluginSettingsWindow(string pluginId) => false;
        public List<PluginPair> GetAllPlugins() => [];
        public List<PluginPair> GetAllInitializedPlugins(bool includeFailed) => [];
        public void OpenAppUri(Uri appUri) { }
        public void OpenAppUri(string appUri) { }
        public void OpenUrl(Uri url, bool? inPrivate = null) { }
        public void OpenUrl(string url, bool? inPrivate = null) { }
        public void OpenWebUrl(Uri url, bool? inPrivate = null) { }
        public void OpenWebUrl(string url, bool? inPrivate = null) { }
        public string GetLogDirectory() => string.Empty;
        public string GetDataDirectory() => string.Empty;
        public event Flow.Launcher.Plugin.VisibilityChangedEventHandler VisibilityChanged { add { } remove { } }
        public event Flow.Launcher.Plugin.ActualApplicationThemeChangedEventHandler ActualApplicationThemeChanged { add { } remove { } }
        public void LogDebug(string className, string message, string methodName = "") { }
        public void LogInfo(string className, string message, string methodName = "") { }
        public void LogWarn(string className, string message, string methodName = "") { }
        public void LogError(string className, string message, string methodName = "") { }
        public void LogException(string className, string message, Exception e, string methodName = "") { }
        public System.Windows.MessageBoxResult ShowMsgBox(string messageBoxText, string caption = "", System.Windows.MessageBoxButton button = System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage icon = System.Windows.MessageBoxImage.None, System.Windows.MessageBoxResult defaultResult = System.Windows.MessageBoxResult.None) => System.Windows.MessageBoxResult.OK;
        public Task ShowProgressBarAsync(string title, Func<Action<double>, Task> action, Action cancelAction = null) => Task.CompletedTask;
        public void StartLoadingBar() { }
        public void StopLoadingBar() { }
        public void ShowMainWindow() { }
        public void HideMainWindow() { }
        public bool IsMainWindowVisible() => false;
        public void BackToQueryResults() { }
        public void ReQuery(bool reselect = true) { }
        public void AddActionKeyword(string pluginId, string newActionKeyword) { }
        public bool ActionKeywordAssigned(string actionKeyword) => false;
        public void RemoveActionKeyword(string pluginId, string oldActionKeyword) { }
        public Task<bool> UpdatePluginManifestAsync(bool usePrimaryUrlOnly = false, CancellationToken token = default) => Task.FromResult(false);
        public IReadOnlyList<UserPlugin> GetPluginManifest() => [];
        public bool PluginModified(string id) => false;
        public Task<bool> InstallPluginAsync(UserPlugin plugin, CancellationToken token = default) => Task.FromResult(false);
        public Task<bool> UninstallPluginAsync(PluginMetadata metadata, bool removeSettings = false) => Task.FromResult(false);
        public Task<bool> UpdatePluginAsync(PluginMetadata metadata, UserPlugin newPlugin, CancellationToken token = default) => Task.FromResult(false);
        public void SavePluginCaches() { }
        public void RegisterGlobalKeyboardCallback(Func<int, int, SpecialKeyState, bool> callback) { }
        public void RemoveGlobalKeyboardCallback(Func<int, int, SpecialKeyState, bool> callback) { }
        public Task<System.IO.Stream> HttpGetStreamAsync(string url, CancellationToken token = default) => Task.FromResult<System.IO.Stream>(null);
        public Task<string> HttpGetStringAsync(string url, CancellationToken token = default) => Task.FromResult(string.Empty);
        public T LoadSettingJsonStorage<T>() where T : new() => new();
        public void SaveSettingJsonStorage<T>() where T : new() { }
        public Task HttpDownloadAsync(string url, string filePath, Action<double> reportProgress = null, CancellationToken token = default) => Task.CompletedTask;
        public void OpenDirectory(string directoryPath, string fileNameOrFilePath = null) { }
        public void SetGameMode(bool value) { }
        public bool IsGameModeOn() => false;
        public Task ShowProgressBoxAsync(string caption, Func<Action<double>, Task> reportProgressAsync, Action cancelProgress = null) => Task.CompletedTask;
        public List<ThemeData> GetAvailableThemes() => [];
        public ThemeData GetCurrentTheme() => new(string.Empty, string.Empty, null, null);
        public bool SetCurrentTheme(ThemeData theme) => false;
        public Task<T> LoadCacheBinaryStorageAsync<T>(string cacheName, string cacheDirectory, T defaultData) where T : new() => Task.FromResult(defaultData);
        public Task SaveCacheBinaryStorageAsync<T>(string cacheName, string cacheDirectory) where T : new() => Task.CompletedTask;
        public Task<bool> UpdatePluginAsync(PluginMetadata metadata, UserPlugin newPlugin, string zipFilePath) => Task.FromResult(false);
        public bool InstallPlugin(UserPlugin plugin, string zipFilePath) => false;
        public long StopwatchLogDebug(string className, string message, Action action, string methodName = "") => 0;
        public Task<long> StopwatchLogDebugAsync(string className, string message, Func<Task> action, string methodName = "") => Task.FromResult(0L);
        public long StopwatchLogInfo(string className, string message, Action action, string methodName = "") => 0;
        public Task<long> StopwatchLogInfoAsync(string className, string message, Func<Task> action, string methodName = "") => Task.FromResult(0L);
        public event EventHandler StringMatcherBehaviorChanged { add { } remove { } }
        public bool IsApplicationDarkTheme() => false;
        public void FocusQueryTextBox() { }
        public void ToggleGameMode() { }
    }

    private static FrameworkElement CreateMainWindowPreviewHost(MainViewModel mainVm)
    {
        const string xaml = """
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:converters="clr-namespace:Flow.Launcher.Converters;assembly=Flow.Launcher"
                    xmlns:controls="clr-namespace:Flow.Launcher.Resources.Controls;assembly=Flow.Launcher"
                    xmlns:vm="clr-namespace:Flow.Launcher.ViewModel;assembly=Flow.Launcher">
                <Border.Resources>
                    <converters:BoolToVisibilityConverter x:Key="BoolToVisibilityConverter" />
                </Border.Resources>
                <Grid x:Name="Preview"
                      Visibility="{Binding InternalPreviewVisible, Converter={StaticResource BoolToVisibilityConverter}}">
                    <Border DataContext="{Binding ActivePreviewItem, Mode=OneWay}"
                            Visibility="{Binding ShowDefaultPreview}">
                        <Grid>
                            <Image x:Name="PreviewImageIcon"
                                   Source="{Binding PreviewImage}"
                                   Visibility="{Binding ShowPreviewImage}" />
                            <ContentControl x:Name="MarkdownPreviewHost"
                                            Focusable="False"
                                            Visibility="{Binding IsMarkdownPreview, Converter={StaticResource BoolToVisibilityConverter}}">
                                <ContentControl.Style>
                                    <Style TargetType="{x:Type ContentControl}">
                                        <Setter Property="Content" Value="{x:Null}" />
                                        <Setter Property="ContentTemplate" Value="{x:Null}" />
                                        <Style.Triggers>
                                            <DataTrigger Binding="{Binding IsMarkdownPreview}" Value="True">
                                                <Setter Property="Content" Value="{Binding}" />
                                                <Setter Property="ContentTemplate">
                                                    <Setter.Value>
                                                        <DataTemplate DataType="{x:Type vm:ResultViewModel}">
                                                            <controls:PreviewMarkdownScrollViewer
                                                                Markdown="{Binding PreviewDescription}"
                                                                MarkdownStyle="{DynamicResource PreviewMarkdownStyle}" />
                                                        </DataTemplate>
                                                    </Setter.Value>
                                                </Setter>
                                            </DataTrigger>
                                        </Style.Triggers>
                                    </Style>
                                </ContentControl.Style>
                            </ContentControl>
                        </Grid>
                    </Border>
                </Grid>
            </Border>
            """;

        var preview = (FrameworkElement)XamlReader.Parse(xaml);
        preview.DataContext = mainVm;
        return preview;
    }

    private static void LoadFlowLauncherTestResources(Application application)
    {
        var repoRoot = FindRepoRoot();
        var basePath = Path.Combine(repoRoot, "Flow.Launcher", "Themes", "Base.xaml");
        var win11LightPath = Path.Combine(repoRoot, "Flow.Launcher", "Themes", "Win11Light.xaml");
        var enLangPath = Path.Combine(repoRoot, "Flow.Launcher", "Languages", "en.xaml");

        var root = new ResourceDictionary();
        application.Resources = root;

        root.MergedDictionaries.Add(new ThemeResources());
        root.MergedDictionaries.Add(new XamlControlsResources());
        root.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Flow.Launcher;component/Resources/Light.xaml", UriKind.Absolute)
        });

        if (application.TryFindResource("SystemAccentColorLight1Brush") == null)
        {
            root["SystemAccentColorLight1Brush"] = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
        }

        if (application.TryFindResource("ContentControlThemeFontFamily") == null)
        {
            root["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI");
        }

        root.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri(basePath, UriKind.Absolute)
        });

        var baseUri = new Uri(basePath, UriKind.Absolute).AbsoluteUri;
        var win11LightXaml = File.ReadAllText(win11LightPath)
            .Replace("pack://application:,,,/Themes/Base.xaml", baseUri, StringComparison.Ordinal);
        root.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(win11LightXaml));

        root.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri(enLangPath, UriKind.Absolute)
        });
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flow.Launcher.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Flow.Launcher.sln from test directory.");
    }

    private static double Percentile(double[] values, double percentile)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        var idx = Math.Clamp((int)Math.Ceiling(percentile * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static T FindVisualChild<T>(DependencyObject parent, Func<T, bool> predicate = null) where T : DependencyObject
    {
        if (parent == null)
            return null;

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && (predicate == null || predicate(typed)))
                return typed;

            var nested = FindVisualChild(child, predicate);
            if (nested != null)
                return nested;
        }

        return null;
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static void SetAppApi(IPublicAPI api)
    {
        typeof(App).GetProperty(nameof(App.API), BindingFlags.Static | BindingFlags.Public)!
            .SetValue(null, api);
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
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }
}
