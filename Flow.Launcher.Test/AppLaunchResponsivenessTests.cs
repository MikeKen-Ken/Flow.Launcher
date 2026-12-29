extern alias Infrastructure;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Flow.Launcher.Helper;
using Flow.Launcher.History;
using Flow.Launcher.Infrastructure.DialogJump;
using Flow.Launcher.Infrastructure.DialogJump.Models;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Explorer;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.Everything;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.Storage;
using Flow.Launcher.ViewModel;
using Moq;
using NUnit.Framework;
using ExplorerContextMenu = Flow.Launcher.Plugin.Explorer.ContextMenu;
using ExplorerMain = Flow.Launcher.Plugin.Explorer.Main;
using ExplorerSettings = Flow.Launcher.Plugin.Explorer.Settings;
using ProgramMain = Flow.Launcher.Plugin.Program.Main;
using ProgramSettings = Flow.Launcher.Plugin.Program.Settings;
using ProgramWin32 = Flow.Launcher.Plugin.Program.Programs.Win32;
using ProcessKillerHelper = Flow.Launcher.Plugin.ProcessKiller.ProcessHelper;
using ProcessKillerMain = Flow.Launcher.Plugin.ProcessKiller.Main;
using ProcessKillerSettings = Flow.Launcher.Plugin.ProcessKiller.Settings;
using ProcessKillerSnapshot = Flow.Launcher.Plugin.ProcessKiller.ProcessSnapshot;
using QueryHistory = Flow.Launcher.Storage.History;
using ShellMain = Flow.Launcher.Plugin.Shell.Main;
using ShellMode = Flow.Launcher.Plugin.Shell.Shell;
using ShellSettings = Flow.Launcher.Plugin.Shell.Settings;
using SysMain = Flow.Launcher.Plugin.Sys.Main;
using SysSettings = Flow.Launcher.Plugin.Sys.Settings;
using AppSettings = Flow.Launcher.Infrastructure.UserSettings.Settings;
using Win32PInvoke = Infrastructure::Windows.Win32.PInvoke;
using Win32Hwnd = Infrastructure::Windows.Win32.Foundation.HWND;

namespace Flow.Launcher.Test;

[TestFixture]
[NonParallelizable]
public class AppLaunchResponsivenessTests
{
    private static readonly string ExplorerPluginId = "572be03c74c642baae319fc283e561a8";

    [Test]
    public async Task Explorer_CreateFileResult_And_ContextMenuOpen_DoNotBlockCallerThreadAsync()
    {
        var previousContext = ExplorerMain.Context;
        var previousInvoker = ResultManager.OpenFileInvoker;
        using var gate = new ManualResetEventSlim(false);
        var workerCompletions = new ConcurrentQueue<Task>();
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchedCount = 0;

        var api = CreateBasicApiMock();
        var context = new PluginInitContext { API = api.Object };
        var settings = new ExplorerSettings();
        ExplorerMain.Context = context;
        ResultManager.Init(context, settings);
        ResultManager.OpenFileInvoker = (path, workingDir, asAdmin) =>
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            workerCompletions.Enqueue(completion.Task);
            try
            {
                Interlocked.Increment(ref launchedCount);
                started.TrySetResult(Environment.CurrentManagedThreadId);
                gate.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                completion.TrySetResult(true);
            }
        };

        try
        {
            var callerThreadId = Environment.CurrentManagedThreadId;
            var fileResult = ResultManager.CreateFileResult(@"C:\Fake\app.exe", new Query { Search = "app" });

            var sw = Stopwatch.StartNew();
            var hideWindow = await fileResult.ExecuteAsync(new ActionContext
            {
                SpecialKeyState = new SpecialKeyState()
            });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(hideWindow, Is.True);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500),
                    $"CreateFileResult.ExecuteAsync blocked caller thread for {sw.ElapsedMilliseconds}ms.");
            });

            var workerThreadId = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(workerThreadId, Is.Not.EqualTo(callerThreadId),
                "OpenFileInvoker must run on a background thread, not the caller thread.");

            // Also verify Ctrl+Shift+Enter admin launch is non-blocking.
            var adminStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ResultManager.OpenFileInvoker = (_, _, asAdmin) =>
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                workerCompletions.Enqueue(completion.Task);
                try
                {
                    adminStarted.TrySetResult(asAdmin);
                    gate.Wait(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    completion.TrySetResult(true);
                }
            };

            sw.Restart();
            var adminHide = await fileResult.ExecuteAsync(new ActionContext
            {
                SpecialKeyState = new SpecialKeyState { CtrlPressed = true, ShiftPressed = true }
            });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(adminHide, Is.True);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500));
            });
            Assert.That(await adminStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);

            // Verify ContextMenu Open item is non-blocking too.
            var menuStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ResultManager.OpenFileInvoker = (_, _, _) =>
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                workerCompletions.Enqueue(completion.Task);
                try
                {
                    menuStarted.TrySetResult(true);
                    gate.Wait(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    completion.TrySetResult(true);
                }
            };

            var contextMenu = new ExplorerContextMenu(context, settings);
            var menuItems = contextMenu.LoadContextMenus(fileResult);
            var openItem = menuItems.First(m => m.HistoryAction?.Id == "explorer.open");

            sw.Restart();
            var menuHide = await openItem.ExecuteAsync(new ActionContext());
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(menuHide, Is.True);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500));
            });
            Assert.That(await menuStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        }
        finally
        {
            gate.Set();
            ResultManager.OpenFileInvoker = previousInvoker;
            ExplorerMain.Context = previousContext;
            await Task.WhenAll(workerCompletions).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task Explorer_OpenFile_IgnoresUacCancellationAndUsesNonBlockingErrorNotificationAsync()
    {
        var previousContext = ExplorerMain.Context;
        var previousInvoker = ResultManager.OpenFileInvoker;
        var shownModalMessages = new ConcurrentQueue<string>();
        var shownErrors = new ConcurrentQueue<(string Title, string Message)>();
        var errorShown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var missingErrorShown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var api = CreateBasicApiMock();
        api.Setup(a => a.GetTranslation("plugin_explorer_file_not_found")).Returns("File not found: {0}");
        api.Setup(a => a.ShowMsgBox(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageBoxButton>(), It.IsAny<MessageBoxImage>(), It.IsAny<MessageBoxResult>()))
            .Callback<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((msg, _, _, _, _) => shownModalMessages.Enqueue(msg))
            .Returns(MessageBoxResult.OK);
        api.Setup(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((title, subTitle) =>
            {
                shownErrors.Enqueue((title, subTitle));
                if (subTitle.Contains("missing_nonexistent", StringComparison.OrdinalIgnoreCase))
                    missingErrorShown.TrySetResult(true);
                else
                    errorShown.TrySetResult(true);
            });

        var context = new PluginInitContext { API = api.Object };
        ExplorerMain.Context = context;
        ResultManager.Init(context, new ExplorerSettings());

        var uacThrown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ResultManager.OpenFileInvoker = (_, _, _) =>
        {
            uacThrown.TrySetResult(true);
            throw new Win32Exception(1223);
        };

        try
        {
            // 1. UAC cancellation (1223) must be silently ignored without modal or error notification.
            ResultManager.OpenFile(@"C:\Fake\elevated.exe", @"C:\Fake", asAdmin: true);
            await uacThrown.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Yield();
            Thread.Yield();

            Assert.Multiple(() =>
            {
                Assert.That(shownModalMessages, Is.Empty, "UAC cancellation (1223) must not show a modal error dialog.");
                Assert.That(shownErrors, Is.Empty, "UAC cancellation (1223) must not show an error notification.");
            });

            // 2. Non-1223 failure must use non-blocking ShowMsgError (not modal ShowMsgBox).
            ResultManager.OpenFileInvoker = (_, _, _) => throw new InvalidOperationException("launch failed");
            ResultManager.OpenFile(@"C:\Fake\broken.exe", @"C:\Fake", asAdmin: false);
            await errorShown.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // 3. Default OpenFileCore missing file must notify via non-blocking ShowMsgError (not ShowMsgBox).
            ResultManager.OpenFileInvoker = previousInvoker;
            ResultManager.OpenFile($@"C:\Fake\missing_nonexistent_{Guid.NewGuid():N}.exe", @"C:\Fake", asAdmin: false);
            await missingErrorShown.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(shownModalMessages, Is.Empty, "OpenFile failures must not call modal ShowMsgBox.");
                Assert.That(shownErrors.Count, Is.EqualTo(2));
            });
        }
        finally
        {
            ResultManager.OpenFileInvoker = previousInvoker;
            ExplorerMain.Context = previousContext;
        }
    }

    [Test]
    public async Task Shell_Execute_DoesNotBlockCallerThread_AndEmptyFileNameReturnsFalseAsync()
    {
        var api = CreateBasicApiMock();
        api.Setup(a => a.LoadSettingJsonStorage<ShellSettings>()).Returns(new ShellSettings());

        using var gate = new ManualResetEventSlim(false);
        var workerCompletions = new ConcurrentQueue<Task>();
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var plugin = new ShellMain
        {
            DefaultProcessStarter = _ =>
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                workerCompletions.Enqueue(completion.Task);
                try
                {
                    started.TrySetResult(Environment.CurrentManagedThreadId);
                    gate.Wait(TimeSpan.FromSeconds(5));
                    return null;
                }
                finally
                {
                    completion.TrySetResult(true);
                }
            }
        };
        await plugin.InitAsync(new PluginInitContext { API = api.Object });

        try
        {
            var callerThreadId = Environment.CurrentManagedThreadId;
            var results = plugin.Query(new Query { Search = "echo hello" });
            var cmdResult = results.First(r => r.Title == "echo hello");

            var sw = Stopwatch.StartNew();
            var hideWindow = await cmdResult.ExecuteAsync(new ActionContext
            {
                SpecialKeyState = new SpecialKeyState()
            });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(hideWindow, Is.True);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500),
                    $"Shell Execute blocked caller thread for {sw.ElapsedMilliseconds}ms.");
            });

            var workerThreadId = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(workerThreadId, Is.Not.EqualTo(callerThreadId),
                "Shell ProcessStarter must run on a background thread.");

            // Verify empty FileName still validates synchronously and returns false.
            var executeMethod = typeof(ShellMain).GetMethod("Execute", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var emptyResult = (bool)executeMethod.Invoke(plugin, [plugin.DefaultProcessStarter, new ProcessStartInfo { FileName = string.Empty }])!;
            Assert.That(emptyResult, Is.False);
            api.Verify(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        }
        finally
        {
            gate.Set();
            await Task.WhenAll(workerCompletions).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task Program_Win32_ChecksExistenceOffCallerThread_AndHandlesMissingFileAsync()
    {
        var contextProp = typeof(ProgramMain).GetProperty("Context", BindingFlags.Static | BindingFlags.NonPublic)!;
        var settingsProp = typeof(ProgramMain).GetProperty("_settings", BindingFlags.Static | BindingFlags.NonPublic)!;
        var checkerProp = typeof(ProgramMain).GetProperty("ProgramExistsChecker", BindingFlags.Static | BindingFlags.NonPublic)!;

        var previousContext = contextProp.GetValue(null);
        var previousSettings = settingsProp.GetValue(null);
        var previousChecker = checkerProp.GetValue(null);

        var api = CreateBasicApiMock();
        var checkThreadId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        contextProp.SetValue(null, new PluginInitContext { API = api.Object });
        settingsProp.SetValue(null, new ProgramSettings());
        checkerProp.SetValue(null, (Func<string, bool, bool>)((_, _) =>
        {
            checkThreadId.TrySetResult(Environment.CurrentManagedThreadId);
            return false;
        }));

        try
        {
            var callerThreadId = Environment.CurrentManagedThreadId;
            var app = new ProgramWin32
            {
                Name = "MissingApp",
                FullPath = @"C:\Fake\missing.exe",
                ParentDirectory = @"C:\Fake",
                IcoPath = @"C:\Fake\missing.exe",
                Valid = true,
                Enabled = true
            };

            var result = app.Result("MissingApp", api.Object);
            var hideWindow = await result.ExecuteAsync(new ActionContext
            {
                SpecialKeyState = new SpecialKeyState()
            });

            var probedThread = await checkThreadId.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Multiple(() =>
            {
                Assert.That(hideWindow, Is.False);
                Assert.That(probedThread, Is.Not.EqualTo(callerThreadId),
                    "Program existence check must not run synchronously on the caller thread.");
            });
            api.Verify(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        }
        finally
        {
            checkerProp.SetValue(null, previousChecker);
            settingsProp.SetValue(null, previousSettings);
            contextProp.SetValue(null, previousContext);
        }
    }

    [Test]
    public async Task DialogJump_ForegroundChangeCallback_ReturnsImmediatelyAndCoalescesStaleEventsAsync()
    {
        var explorersField = typeof(DialogJump).GetField("_dialogJumpExplorers", BindingFlags.Static | BindingFlags.NonPublic)!;
        var enabledField = typeof(DialogJump).GetField("_enabled", BindingFlags.Static | BindingFlags.NonPublic)!;
        var callbackMethod = typeof(DialogJump).GetMethod("ForegroundChangeCallback", BindingFlags.Static | BindingFlags.NonPublic)!;
        var explorers = (ConcurrentDictionary<DialogJumpExplorerPair, IDialogJumpExplorerWindow>)explorersField.GetValue(null)!;
        var previousEnabled = (bool)enabledField.GetValue(null)!;
        var hwndType = callbackMethod.GetParameters()[2].ParameterType;
        var hookType = callbackMethod.GetParameters()[0].ParameterType;

        using var gate = new ManualResetEventSlim(false);
        var workerCompletions = new ConcurrentQueue<Task>();
        var probedHwnds = new ConcurrentQueue<nint>();
        var firstProbeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdProbeCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeExplorer = new Mock<IDialogJumpExplorer>();
        fakeExplorer.Setup(e => e.CheckExplorerWindow(It.IsAny<IntPtr>()))
            .Returns((IntPtr hwnd) =>
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                workerCompletions.Enqueue(completion.Task);
                try
                {
                    probedHwnds.Enqueue(hwnd);
                    if (hwnd == new IntPtr(0x1001))
                    {
                        firstProbeEntered.TrySetResult(true);
                        gate.Wait(TimeSpan.FromSeconds(5));
                    }
                    else if (hwnd == new IntPtr(0x1003))
                    {
                        thirdProbeCompleted.TrySetResult(true);
                    }
                    return null;
                }
                finally
                {
                    completion.TrySetResult(true);
                }
            });

        var pair = new DialogJumpExplorerPair
        {
            Metadata = new PluginMetadata { ID = "test-dialog-jump-explorer", Disabled = false },
            Plugin = fakeExplorer.Object
        };

        var api = CreateBasicApiMock();
        api.Setup(a => a.PluginModified(It.IsAny<string>())).Returns(false);
        var previousAppApi = App.API;
        typeof(App).GetProperty(nameof(App.API))!.SetValue(null, api.Object);
        try
        {
            var services = new Mock<System.IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API);
            CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured by another test fixture in this process.
        }

        explorers.TryAdd(pair, null);
        enabledField.SetValue(null, true);

        object MakeHwnd(int value)
        {
            var hwnd = Activator.CreateInstance(hwndType)!;
            var valueField = hwndType.GetField("Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            valueField.SetValue(hwnd, new IntPtr(value));
            return hwnd;
        }
        object defaultHook = Activator.CreateInstance(hookType)!;

        try
        {
            var sw = Stopwatch.StartNew();
            callbackMethod.Invoke(null, [defaultHook, 0x0003u, MakeHwnd(0x1001), 0, 0, 0u, 0u]);
            sw.Stop();

            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(200),
                $"ForegroundChangeCallback blocked caller thread for {sw.ElapsedMilliseconds}ms.");

            await firstProbeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Fire two rapid foreground changes while the first probe is blocked.
            // Middle handle (0x1002) should be coalesced and skipped once gate opens.
            callbackMethod.Invoke(null, [defaultHook, 0x0003u, MakeHwnd(0x1002), 0, 0, 0u, 0u]);
            callbackMethod.Invoke(null, [defaultHook, 0x0003u, MakeHwnd(0x1003), 0, 0, 0u, 0u]);

            gate.Set();
            await thirdProbeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(probedHwnds, Does.Contain(new IntPtr(0x1001)));
                Assert.That(probedHwnds, Does.Contain(new IntPtr(0x1003)));
                Assert.That(probedHwnds, Does.Not.Contain(new IntPtr(0x1002)),
                    "Superseded foreground event 0x1002 should be coalesced when 0x1003 supersedes it.");
            });
        }
        finally
        {
            gate.Set();
            enabledField.SetValue(null, previousEnabled);
            explorers.TryRemove(pair, out _);
            typeof(App).GetProperty(nameof(App.API))!.SetValue(null, previousAppApi);
            await Task.WhenAll(workerCompletions).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task ResultHelper_PopulateResultsAsync_TimesOutAndCancelsStalledPluginAsync()
    {
        var previousTimeout = ResultHelper.QueryTimeout;
        ResultHelper.QueryTimeout = TimeSpan.FromMilliseconds(150);

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new LastOpenedHistoryResult
        {
            Title = "stalled.exe",
            SubTitle = @"C:\Fake",
            PluginID = ExplorerPluginId,
            Query = "stalled"
        };

        try
        {
            var sw = Stopwatch.StartNew();
            var result = await ResultHelper.PopulateResultsAsync(
                item,
                _ => new PluginMetadata { ID = ExplorerPluginId, Name = "Explorer", ActionKeyword = "*" },
                async (_, token) =>
                {
                    using var reg = token.Register(() => cancelled.TrySetResult(true));
                    await Task.Delay(Timeout.Infinite, token);
                    return [];
                });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.Null);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1500),
                    $"PopulateResultsAsync took {sw.ElapsedMilliseconds}ms instead of timing out.");
            });
            Assert.That(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1)), Is.True);
        }
        finally
        {
            ResultHelper.QueryTimeout = previousTimeout;
        }
    }

    [Test]
    public async Task Sys_TryStartProcess_DoesNotBlockCallerThread_AndIgnoresUacCancelAsync()
    {
        var previousStarter = SysMain.ProcessStarter;
        using var gate = new ManualResetEventSlim(false);
        var workerCompletions = new ConcurrentQueue<Task>();
        var startedThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var api = CreateBasicApiMock();
        api.Setup(a => a.LoadSettingJsonStorage<SysSettings>()).Returns(new SysSettings());
        api.Setup(a => a.GetLogDirectory()).Returns(@"C:\Fake\Logs");
        api.Setup(a => a.GetDataDirectory()).Returns(@"C:\Fake\Data");

        var plugin = new SysMain();
        plugin.Init(new PluginInitContext(new PluginMetadata { ID = "sys" }, api.Object));

        SysMain.ProcessStarter = (_, _) =>
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            workerCompletions.Enqueue(completion.Task);
            try
            {
                startedThread.TrySetResult(Environment.CurrentManagedThreadId);
                gate.Wait(TimeSpan.FromSeconds(5));
                return null;
            }
            finally
            {
                completion.TrySetResult(true);
            }
        };

        try
        {
            var callerThreadId = Environment.CurrentManagedThreadId;
            var results = plugin.Query(new Query { Search = string.Empty, SearchTerms = [] });
            var openRecycleBin = results.First(r => r.HistoryAction?.Id == "sys.open-recycle-bin");

            var sw = Stopwatch.StartNew();
            var hideWindow = await openRecycleBin.ExecuteAsync(new ActionContext { SpecialKeyState = new SpecialKeyState() });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(hideWindow, Is.True);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500),
                    $"Sys.TryStartProcess blocked caller thread for {sw.ElapsedMilliseconds}ms.");
            });

            var workerThreadId = await startedThread.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(workerThreadId, Is.Not.EqualTo(callerThreadId));

            // UAC cancellation (1223) must not raise ShowMsgError, whereas real errors must.
            var cancelStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SysMain.ProcessStarter = (_, _) =>
            {
                cancelStarted.TrySetResult(true);
                throw new Win32Exception(1223);
            };
            await openRecycleBin.ExecuteAsync(new ActionContext { SpecialKeyState = new SpecialKeyState() });
            await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Yield();
            Thread.Yield();
            api.Verify(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            var errorShown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Setup(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()))
                .Callback(() => errorShown.TrySetResult(true));
            SysMain.ProcessStarter = (_, _) => throw new Win32Exception(2, "Missing");
            await openRecycleBin.ExecuteAsync(new ActionContext { SpecialKeyState = new SpecialKeyState() });
            await errorShown.Task.WaitAsync(TimeSpan.FromSeconds(2));
            api.Verify(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        }
        finally
        {
            gate.Set();
            SysMain.ProcessStarter = previousStarter;
            await Task.WhenAll(workerCompletions).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task ProcessKiller_KillAction_RunsOffCallerThreadAndReQueriesAsync()
    {
        var api = CreateBasicApiMock();
        api.Setup(a => a.LoadSettingJsonStorage<ProcessKillerSettings>())
            .Returns(new ProcessKillerSettings());

        var plugin = new ProcessKillerMain();
        plugin.Init(new PluginInitContext(new PluginMetadata { ID = "process-killer", ActionKeyword = "ki" }, api.Object));

        var fakeHelper = new ProcessKillerHelper(
            TimeSpan.FromSeconds(5),
            processCollector: () =>
            [
                new ProcessKillerSnapshot(1001, "FakeApp", @"C:\Fake\FakeApp.exe", 10L),
                new ProcessKillerSnapshot(1002, "FakeApp", @"C:\Fake\FakeApp.exe", 20L),
            ],
            windowTitleCollector: () => []);

        typeof(ProcessKillerMain)
            .GetField("processHelper", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(plugin, fakeHelper);

        var killedPids = new ConcurrentQueue<(int Pid, int ThreadId)>();
        plugin.KillProcessInvoker = (pid, _, _) =>
        {
            killedPids.Enqueue((pid, Environment.CurrentManagedThreadId));
            return (true, null);
        };

        var callerThreadId = Environment.CurrentManagedThreadId;
        var results = await plugin.QueryAsync(new Query { Search = "FakeApp" }, CancellationToken.None);
        var killAll = results.First(r => r.HistoryAction?.Id == "process.kill-all");
        var killOne = results.First(r => r.HistoryAction?.Id == "process.kill-one");

        var oneOk = await killOne.ExecuteAsync(new ActionContext { SpecialKeyState = new SpecialKeyState() });
        var allOk = await killAll.ExecuteAsync(new ActionContext { SpecialKeyState = new SpecialKeyState() });

        Assert.Multiple(() =>
        {
            Assert.That(oneOk, Is.True);
            Assert.That(allOk, Is.True);
            Assert.That(killedPids.Count, Is.EqualTo(3));
            Assert.That(killedPids.All(k => k.ThreadId != callerThreadId), Is.True,
                "ProcessKiller must invoke kills off the caller thread.");
        });
        api.Verify(a => a.ReQuery(It.IsAny<bool>()), Times.Exactly(2));
    }

    [Test]
    public async Task ResultHelper_TryExecuteContextMenuAsync_TimesOutWhenContextMenuLoaderStallsAsync()
    {
        var previousTimeout = ResultHelper.QueryTimeout;
        ResultHelper.QueryTimeout = TimeSpan.FromMilliseconds(150);

        var item = new LastOpenedHistoryResult
        {
            Title = "app.exe",
            SubTitle = @"C:\Fake",
            PluginID = ExplorerPluginId,
            Query = "app",
            Provenance = new HistoryProvenance
            {
                ActionId = "explorer.open",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        try
        {
            var sw = Stopwatch.StartNew();
            var result = await ResultHelper.TryExecuteContextMenuAsync(
                item,
                new ActionContext { SpecialKeyState = new SpecialKeyState() },
                _ => new PluginMetadata { ID = ExplorerPluginId, Name = "Explorer", ActionKeyword = "*" },
                (_, _) => Task.FromResult<List<Result>>([new Result { Title = "app.exe", SubTitle = @"C:\Fake" }]),
                async _ =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                    return [];
                });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.Null);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1500),
                    $"TryExecuteContextMenuAsync took {sw.ElapsedMilliseconds}ms instead of timing out.");
            });
        }
        finally
        {
            ResultHelper.QueryTimeout = previousTimeout;
        }
    }

    [Test]
    public async Task DialogJump_SetupDialogJump_DoesNotBlockCallerThreadOnExplorerProbeAsync()
    {
        var explorersField = typeof(DialogJump).GetField("_dialogJumpExplorers", BindingFlags.Static | BindingFlags.NonPublic)!;
        var explorers = (ConcurrentDictionary<DialogJumpExplorerPair, IDialogJumpExplorerWindow>)explorersField.GetValue(null)!;

        using var gate = new ManualResetEventSlim(false);
        var workerCompletions = new ConcurrentQueue<Task>();
        var probeEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeExplorer = new Mock<IDialogJumpExplorer>();
        fakeExplorer.Setup(e => e.CheckExplorerWindow(It.IsAny<IntPtr>()))
            .Returns(() =>
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                workerCompletions.Enqueue(completion.Task);
                try
                {
                    probeEntered.TrySetResult(Environment.CurrentManagedThreadId);
                    gate.Wait(TimeSpan.FromSeconds(5));
                    return null;
                }
                finally
                {
                    completion.TrySetResult(true);
                }
            });

        var pair = new DialogJumpExplorerPair
        {
            Metadata = new PluginMetadata { ID = "test-setup-dialog-jump-explorer", Disabled = false },
            Plugin = fakeExplorer.Object
        };

        var api = CreateBasicApiMock();
        api.Setup(a => a.PluginModified(It.IsAny<string>())).Returns(false);
        var previousAppApi = App.API;
        typeof(App).GetProperty(nameof(App.API))!.SetValue(null, api.Object);
        try
        {
            var services = new Mock<System.IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API);
            services.Setup(p => p.GetService(typeof(AppSettings)))
                .Returns(() => new AppSettings());
            CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured by another test fixture in this process.
        }

        explorers.TryAdd(pair, null);
        try
        {
            var callerThreadId = Environment.CurrentManagedThreadId;
            var sw = Stopwatch.StartNew();
            DialogJump.SetupDialogJump(true);
            sw.Stop();

            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500),
                $"SetupDialogJump(true) blocked caller thread for {sw.ElapsedMilliseconds}ms.");

            var probeThread = await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(probeThread, Is.Not.EqualTo(callerThreadId),
                "Initial RefreshLastExplorer probe must run on a background thread.");
        }
        finally
        {
            gate.Set();
            DialogJump.SetupDialogJump(false);
            explorers.TryRemove(pair, out _);
            typeof(App).GetProperty(nameof(App.API))!.SetValue(null, previousAppApi);
            await Task.WhenAll(workerCompletions).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task SelectFileManagerViewModel_IsFileManagerValid_And_SaveSettingsAsync_DoNotHangAsync()
    {
        var previousTimeout = SelectFileManagerViewModel.ValidationTimeout;
        SelectFileManagerViewModel.ValidationTimeout = TimeSpan.FromMilliseconds(200);

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(SelectFileManagerViewModel.IsFileManagerValid("explorer"), Is.True);
                Assert.That(SelectFileManagerViewModel.IsFileManagerValid("explorer.exe"), Is.True);
                Assert.That(SelectFileManagerViewModel.IsFileManagerValid(string.Empty), Is.False);
            });

            var missingCmd = $"nonexistent_fm_{Guid.NewGuid():N}.exe";
            var sw = Stopwatch.StartNew();
            var isValid = SelectFileManagerViewModel.IsFileManagerValid(missingCmd);
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(isValid, Is.False);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1000),
                    $"IsFileManagerValid took {sw.ElapsedMilliseconds}ms for a missing command.");
            });

            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                SelectFileManagerViewModel.IsFileManagerValid(missingCmd, canceledCts.Token));

            var settings = new AppSettings
            {
                CustomExplorerList =
                [
                    new CustomExplorerViewModel { Name = "MissingFM", Path = missingCmd }
                ],
                CustomExplorerIndex = 0
            };
            var vm = new SelectFileManagerViewModel(settings);
            var confirmCalls = 0;
            vm.ConfirmInvalidPath = (_, _) =>
            {
                confirmCalls++;
                return MessageBoxResult.No;
            };

            var rejected = await vm.SaveSettingsAsync();
            Assert.Multiple(() =>
            {
                Assert.That(rejected, Is.False);
                Assert.That(confirmCalls, Is.EqualTo(1));
            });

            vm.ConfirmInvalidPath = (_, _) =>
            {
                confirmCalls++;
                return MessageBoxResult.Yes;
            };

            var accepted = await vm.SaveSettingsAsync();
            Assert.Multiple(() =>
            {
                Assert.That(accepted, Is.True);
                Assert.That(confirmCalls, Is.EqualTo(2));
                Assert.That(settings.CustomExplorerList[0].Path, Is.EqualTo(missingCmd));
            });
        }
        finally
        {
            SelectFileManagerViewModel.ValidationTimeout = previousTimeout;
        }
    }

    [Test]
    public async Task EverythingApiV3_Dispose_TimesOutWithoutNativeUaf_And_WorkerDestroysClientOnExitAsync()
    {
        var semaphoreField = typeof(EverythingApiV3).GetField("_semaphore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var clientField = typeof(EverythingApiV3).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var exitMethod = typeof(EverythingApiV3).GetMethod("ExitSemaphoreSafe", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var api = new EverythingApiV3(string.Empty);
        var semaphore = (SemaphoreSlim)semaphoreField.GetValue(api)!;
        var destroyed = new ConcurrentQueue<(IntPtr Client, int ThreadId)>();
        api.DestroyClientAction = client => destroyed.Enqueue((client, Environment.CurrentManagedThreadId));

        var workerHoldingLock = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWorker = new ManualResetEventSlim(false);

        var workerTask = Task.Run(() =>
        {
            semaphore.Wait();
            try
            {
                clientField.SetValue(api, new IntPtr(0x1234));
                workerHoldingLock.TrySetResult(Environment.CurrentManagedThreadId);
                releaseWorker.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                exitMethod.Invoke(api, null);
            }
        });

        try
        {
            var workerThreadId = await workerHoldingLock.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var sw = Stopwatch.StartNew();
            api.Dispose();
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1500),
                    $"EverythingApiV3.Dispose blocked for {sw.ElapsedMilliseconds}ms while worker held _semaphore.");
                Assert.That(destroyed, Is.Empty,
                    "Dispose must NOT destroy _client while a background worker is still inside native code.");
            });

            releaseWorker.Set();
            await workerTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(destroyed.Count, Is.EqualTo(1));
                Assert.That(destroyed.TryDequeue(out var entry), Is.True);
                Assert.That(entry.Client, Is.EqualTo(new IntPtr(0x1234)));
                Assert.That(entry.ThreadId, Is.EqualTo(workerThreadId));
                Assert.That((IntPtr)clientField.GetValue(api)!, Is.EqualTo(IntPtr.Zero));
                Assert.That(semaphore.CurrentCount, Is.EqualTo(1));
            });

            // Also verify idle Dispose destroys _client immediately and is idempotent.
            using var idleApi = new EverythingApiV3(string.Empty);
            var idleDestroyed = new ConcurrentQueue<IntPtr>();
            idleApi.DestroyClientAction = c => idleDestroyed.Enqueue(c);
            clientField.SetValue(idleApi, new IntPtr(0x5678));
            idleApi.Dispose();
            idleApi.Dispose();

            Assert.That(idleDestroyed.ToArray(), Is.EqualTo(new[] { new IntPtr(0x5678) }));
        }
        finally
        {
            releaseWorker.Set();
            await workerTask;
        }
    }

    [Test]
    public async Task Everything_SemaphoreContention_And_SearchManager_DoNotDeadlockOrHoldAcrossYieldAsync()
    {
        var v3SemaphoreField = typeof(EverythingApiV3).GetField("_semaphore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var v3Api = new EverythingApiV3(string.Empty);
        var v3Semaphore = (SemaphoreSlim)v3SemaphoreField.GetValue(v3Api)!;

        // Hold _semaphore to simulate an active/stalled Everything IPC call.
        await v3Semaphore.WaitAsync();
        try
        {
            var sw = Stopwatch.StartNew();
            await v3Api.IncrementRunCounterAsync(@"C:\Fake\app.exe");
            var folderSizeOk = v3Api.TryGetFolderSize(@"C:\Fake", out _);
            var fastSortOk = v3Api.IsFastSortOption(EverythingSortOption.NAME_ASCENDING);

            var streamed = new List<SearchResult>();
            await foreach (var item in v3Api.SearchAsync(new EverythingSearchOption("app", EverythingSortOption.NAME_ASCENDING)))
            {
                streamed.Add(item);
            }
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(folderSizeOk, Is.False);
                Assert.That(fastSortOk, Is.False);
                Assert.That(streamed, Is.Empty);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2000),
                    $"Contended EverythingApiV3 operations took {sw.ElapsedMilliseconds}ms.");
            });
        }
        finally
        {
            v3Semaphore.Release();
        }

        // Verify EverythingSearchManager streams results without keeping any lock across yield return,
        // and ReloadApi() / Dispose() safely tears down a busy EverythingApiV3 without blocking or UAF.
        var manager = new EverythingSearchManager(new ExplorerSettings { MaxResult = 10 });
        var mockApi = new Mock<IEverythingApi>();
        var yieldGate = new ManualResetEventSlim(false);
        mockApi.Setup(a => a.SearchAsync(It.IsAny<EverythingSearchOption>(), It.IsAny<CancellationToken>()))
            .Returns(YieldTwoResultsAsync());

        async IAsyncEnumerable<SearchResult> YieldTwoResultsAsync()
        {
            yield return new SearchResult { FullPath = @"C:\Fake\first.exe", Type = ResultType.File };
            await Task.Run(() => yieldGate.Wait(TimeSpan.FromSeconds(5)));
            yield return new SearchResult { FullPath = @"C:\Fake\second.exe", Type = ResultType.File };
        }

        typeof(EverythingSearchManager).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, mockApi.Object);

        var enumerator = manager.SearchAsync("app", CancellationToken.None).GetAsyncEnumerator();
        try
        {
            Assert.That(await enumerator.MoveNextAsync(), Is.True);
            Assert.That(enumerator.Current.FullPath, Is.EqualTo(@"C:\Fake\first.exe"));
            yieldGate.Set();
            Assert.That(await enumerator.MoveNextAsync(), Is.True);
            Assert.That(enumerator.Current.FullPath, Is.EqualTo(@"C:\Fake\second.exe"));
            Assert.That(await enumerator.MoveNextAsync(), Is.False);
        }
        finally
        {
            yieldGate.Set();
            await enumerator.DisposeAsync();
        }

        // Now attach a contended EverythingApiV3 and verify Dispose() finishes quickly without destroying _client prematurely.
        var busyV3 = new EverythingApiV3(string.Empty);
        var busySemaphore = (SemaphoreSlim)v3SemaphoreField.GetValue(busyV3)!;
        var clientField = typeof(EverythingApiV3).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var exitMethod = typeof(EverythingApiV3).GetMethod("ExitSemaphoreSafe", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var destroyed = new ConcurrentQueue<IntPtr>();
        busyV3.DestroyClientAction = c => destroyed.Enqueue(c);
        await busySemaphore.WaitAsync();
        clientField.SetValue(busyV3, new IntPtr(0x9999));

        typeof(EverythingSearchManager).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, busyV3);

        try
        {
            var disposeSw = Stopwatch.StartNew();
            manager.Dispose();
            disposeSw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(disposeSw.ElapsedMilliseconds, Is.LessThan(1500));
                Assert.That(destroyed, Is.Empty);
            });
        }
        finally
        {
            exitMethod.Invoke(busyV3, null);
        }

        Assert.That(destroyed.ToArray(), Is.EqualTo(new[] { new IntPtr(0x9999) }));
    }

    [Test]
    public async Task Notification_ShowAndShowWithButton_DoNotBlockWhenDispatcherUnavailableOrBusyAsync()
    {
        var previousAppApi = App.API;
        typeof(App).GetProperty(nameof(App.API))!.SetValue(null, null);

        try
        {
            if (Application.Current == null)
            {
                Assert.DoesNotThrow(() =>
                {
                    Notification.Show("NoApp", "SubTitle");
                    Notification.ShowWithButton("NoApp", "OK", static () => { }, "SubTitle");
                });
            }

            var app = await GetOrCreateWpfApplicationAsync();
            var dispatcherBlocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseDispatcher = new ManualResetEventSlim(false);

            var blockOperation = app.Dispatcher.BeginInvoke(() =>
            {
                dispatcherBlocked.TrySetResult(true);
                releaseDispatcher.Wait(TimeSpan.FromSeconds(5));
            });

            try
            {
                await dispatcherBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));

                var sw = Stopwatch.StartNew();
                await Task.Run(() =>
                {
                    Notification.Show("BusyTest", "Non-blocking");
                    Notification.ShowWithButton("BusyTestBtn", "OK", static () => { }, "Non-blocking");
                });
                sw.Stop();

                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500),
                    $"Notification.Show/ShowWithButton blocked for {sw.ElapsedMilliseconds}ms while UI dispatcher was busy.");
            }
            finally
            {
                releaseDispatcher.Set();
                await blockOperation.Task.WaitAsync(TimeSpan.FromSeconds(2));
                await app.Dispatcher.InvokeAsync(() =>
                {
                    foreach (var window in app.Windows.OfType<Window>().Where(w => w is Msg or MsgWithButton).ToList())
                    {
                        window.Close();
                    }
                });
            }
        }
        finally
        {
            typeof(App).GetProperty(nameof(App.API))!.SetValue(null, previousAppApi);
        }
    }

    [Test]
    public async Task History_ConcurrentAddSnapshotAndSerialization_AreThreadSafe_And_OpenResultContinuesOnUiContextAsync()
    {
        // 1. Concurrent Add + GetLastOpenedHistoryItemsSnapshot + JsonSerializer.Serialize
        var history = new QueryHistory();
        const int writerCount = 4;
        const int itemsPerWriter = 40;
        var exceptions = new ConcurrentQueue<Exception>();
        using var stopReaders = new CancellationTokenSource();

        var writerTasks = Enumerable.Range(0, writerCount).Select(w => Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < itemsPerWriter; i++)
                {
                    var result = new Result
                    {
                        Title = $"app_{w}_{i}.exe",
                        SubTitle = $@"C:\Apps\{w}",
                        PluginID = "non-existent-test-plugin",
                        OriginQuery = new Query { TrimmedQuery = $"app {w} {i}" }
                    };
                    history.Add(result);
                }
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        })).ToArray();

        var readerTasks = Enumerable.Range(0, 3).Select(_reader => Task.Run(() =>
        {
            try
            {
                while (!stopReaders.IsCancellationRequested)
                {
                    var snapshot = history.GetLastOpenedHistoryItemsSnapshot();
                    foreach (var entry in snapshot)
                    {
                        _ = entry.Title;
                    }
                    var json = JsonSerializer.Serialize(history);
                    if (string.IsNullOrEmpty(json))
                        throw new InvalidOperationException("Serialized history JSON should not be empty.");
                }
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        })).ToArray();

        await Task.WhenAll(writerTasks);
        await stopReaders.CancelAsync();
        await Task.WhenAll(readerTasks);

        Assert.Multiple(() =>
        {
            Assert.That(exceptions, Is.Empty, string.Join(Environment.NewLine, exceptions));
            Assert.That(history.GetLastOpenedHistoryItemsSnapshot().Count, Is.EqualTo(writerCount * itemsPerWriter));
        });

        // 2. MainViewModel.OpenResultAsync must resume onto the caller SynchronizationContext (no ConfigureAwait(false))
        // so Hide() and _userSelectedRecord.Add(result) run on the UI context.
        var previousContext = SynchronizationContext.Current;
        var uiSyncContext = new TrackingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(uiSyncContext);

        try
        {
            var settings = new AppSettings { LastQueryMode = LastQueryMode.Preserved };
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            typeof(MainViewModel).GetField("<Settings>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, settings);

            var resultsVm = new ResultsViewModel(settings, vm);
            var contextMenuVm = new ResultsViewModel(settings, vm);
            var historyVm = new ResultsViewModel(settings, vm);
            var userSelectedRecord = new UserSelectedRecord();

            typeof(MainViewModel).GetField("<Results>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, resultsVm);
            typeof(MainViewModel).GetField("<ContextMenu>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, contextMenuVm);
            typeof(MainViewModel).GetField("<History>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, historyVm);
            typeof(MainViewModel).GetField("_selectedResults", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, resultsVm);
            typeof(MainViewModel).GetField("_history", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, new QueryHistory());
            typeof(MainViewModel).GetField("_userSelectedRecord", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, userSelectedRecord);
            vm.BypassLoadingOrExitingCheck = true;
            vm.MainWindowVisibilityStatus = true;
            vm.MainWindowVisibility = Visibility.Visible;
            vm.HideDelayAsync = _ => Task.CompletedTask;

            var launchedResult = new Result
            {
                Title = "sample.exe",
                SubTitle = @"C:\Fake",
                OriginQuery = new Query { TrimmedQuery = "sample" },
                AsyncAction = async _ =>
                {
                    await Task.Run(() => { }).ConfigureAwait(false);
                    return true;
                }
            };
            resultsVm.AddResults([launchedResult], "sample");
            resultsVm.SelectedIndex = 0;

            var visibilityChanged = new TaskCompletionSource<(SynchronizationContext SyncContext, int ThreadId)>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.VisibilityChanged += (_, args) =>
            {
                if (!args.IsVisible)
                    visibilityChanged.TrySetResult((SynchronizationContext.Current, Environment.CurrentManagedThreadId));
            };

            var openMethod = typeof(MainViewModel).GetMethod("OpenResultAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var openTask = (Task)openMethod.Invoke(vm, [null])!;
            await openTask;

            var (visibilitySyncContext, visibilityThreadId) = await visibilityChanged.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var appDispatcher = Application.Current?.Dispatcher;

            Assert.Multiple(() =>
            {
                Assert.That(uiSyncContext.PostCount, Is.GreaterThanOrEqualTo(1),
                    "OpenResultAsync must post its post-ExecuteAsync continuation back to the UI SynchronizationContext.");
                if (appDispatcher == null)
                {
                    Assert.That(visibilitySyncContext, Is.SameAs(uiSyncContext),
                        "Hide() must execute on the UI SynchronizationContext after ExecuteAsync completes.");
                }
                else
                {
                    Assert.That(visibilityThreadId, Is.EqualTo(appDispatcher.Thread.ManagedThreadId),
                        "Hide() must marshal VisibilityChanged onto Application.Current.Dispatcher when WPF Application is initialized.");
                }
                Assert.That(userSelectedRecord.GetSelectedCount(launchedResult), Is.GreaterThan(0));
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    [Test]
    public async Task ResultHelper_TokenIgnoringPluginTimeout_DoesNotCauseUnobservedTaskExceptionAsync()
    {
        var previousTimeout = ResultHelper.QueryTimeout;
        ResultHelper.QueryTimeout = TimeSpan.FromMilliseconds(120);

        var unobservedExceptions = new ConcurrentQueue<Exception>();
        void OnUnobserved(object sender, UnobservedTaskExceptionEventArgs e)
        {
            unobservedExceptions.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        var allowLateFault = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledTaskObserved = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contextMenuFaultGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contextMenuTaskObserved = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);

        var item = new LastOpenedHistoryResult
        {
            Title = "ignoring-token.exe",
            SubTitle = @"C:\Fake",
            PluginID = ExplorerPluginId,
            Query = "ignoring",
            Provenance = new HistoryProvenance
            {
                ActionId = "explorer.open",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        try
        {
            var sw = Stopwatch.StartNew();
            var result = await ResultHelper.PopulateResultsAsync(
                item,
                _ => new PluginMetadata { ID = ExplorerPluginId, Name = "Explorer", ActionKeyword = "*" },
                (_, _) =>
                {
                    var t = Task.Run<List<Result>>(async () =>
                    {
                        await allowLateFault.Task;
                        throw new InvalidOperationException("Late fault from token-ignoring plugin");
                    });
                    stalledTaskObserved.TrySetResult(t);
                    return t;
                });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.Null);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1500),
                    $"PopulateResultsAsync took {sw.ElapsedMilliseconds}ms on a token-ignoring plugin.");
            });

            var cmSw = Stopwatch.StartNew();
            var cmResult = await ResultHelper.TryExecuteContextMenuAsync(
                item,
                new ActionContext { SpecialKeyState = new SpecialKeyState() },
                _ => new PluginMetadata { ID = ExplorerPluginId, Name = "Explorer", ActionKeyword = "*" },
                (_, _) => Task.FromResult<List<Result>>([new Result { Title = "ignoring-token.exe", SubTitle = @"C:\Fake" }]),
                _ =>
                {
                    var t = Task.Run<List<Result>>(async () =>
                    {
                        await contextMenuFaultGate.Task;
                        throw new InvalidOperationException("Late fault from stalled context menu loader");
                    });
                    contextMenuTaskObserved.TrySetResult(t);
                    return t;
                });
            cmSw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(cmResult, Is.Null);
                Assert.That(cmSw.ElapsedMilliseconds, Is.LessThan(1500));
            });

            allowLateFault.TrySetResult(true);
            contextMenuFaultGate.TrySetResult(true);

            var stalledTask = await stalledTaskObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var cmTask = await contextMenuTaskObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            try { await stalledTask; } catch (InvalidOperationException) { }
            try { await cmTask; } catch (InvalidOperationException) { }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.That(unobservedExceptions, Is.Empty,
                $"Timed-out tasks must have faults observed: {string.Join(Environment.NewLine, unobservedExceptions)}");
        }
        finally
        {
            allowLateFault.TrySetResult(true);
            contextMenuFaultGate.TrySetResult(true);
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            ResultHelper.QueryTimeout = previousTimeout;
        }
    }

    [Test]
    public void Program_StartProcess_IgnoresUacCancellationAndSurfacesRealFailures()
    {
        var contextProp = typeof(ProgramMain).GetProperty("Context", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousContext = contextProp.GetValue(null);
        var api = CreateBasicApiMock();
        contextProp.SetValue(null, new PluginInitContext { API = api.Object });

        try
        {
            ProgramMain.StartProcess(_ => throw new Win32Exception(1223), new ProcessStartInfo("elevated.exe"));
            api.Verify(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            api.Verify(a => a.LogError(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            ProgramMain.StartProcess(_ => throw new Win32Exception(5, "Access denied"), new ProcessStartInfo("denied.exe"));
            api.Verify(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            api.Verify(a => a.LogError(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        }
        finally
        {
            contextProp.SetValue(null, previousContext);
        }
    }

    [Test]
    public async Task Shell_RunCommand_DoesNotScanPathOrLaunchSynchronouslyOnCallerThreadAsync()
    {
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        var tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"FlowShellTest_{Guid.NewGuid():N}")).FullName;
        var cmdName = "flowtest_shell_probe";
        var cmdPath = Path.Combine(tempDir, $"{cmdName}.cmd");
        File.WriteAllText(cmdPath, "@echo off\r\n");

        var api = CreateBasicApiMock();
        api.Setup(a => a.LoadSettingJsonStorage<ShellSettings>()).Returns(new ShellSettings { Shell = ShellMode.RunCommand });

        using var gate = new ManualResetEventSlim(false);
        var workerCompletions = new ConcurrentQueue<Task>();
        var launched = new TaskCompletionSource<(int ThreadId, ProcessStartInfo Info)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorShown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Setup(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()))
            .Callback(() => errorShown.TrySetResult(true));

        var plugin = new ShellMain
        {
            DefaultProcessStarter = info =>
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                workerCompletions.Enqueue(completion.Task);
                try
                {
                    launched.TrySetResult((Environment.CurrentManagedThreadId, info));
                    gate.Wait(TimeSpan.FromSeconds(5));
                    return null;
                }
                finally
                {
                    completion.TrySetResult(true);
                }
            }
        };
        await plugin.InitAsync(new PluginInitContext { API = api.Object });

        try
        {
            Environment.SetEnvironmentVariable("PATH", $"{tempDir}{Path.PathSeparator}{previousPath}");
            var callerThreadId = Environment.CurrentManagedThreadId;
            var results = plugin.Query(new Query { Search = $"{cmdName} --probe" });
            var cmdResult = results.First(r => r.Title == $"{cmdName} --probe");

            var sw = Stopwatch.StartNew();
            var hideWindow = await cmdResult.ExecuteAsync(new ActionContext { SpecialKeyState = new SpecialKeyState() });
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(hideWindow, Is.True);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500),
                    $"Shell RunCommand blocked caller thread for {sw.ElapsedMilliseconds}ms.");
            });

            var (workerThreadId, psi) = await launched.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Multiple(() =>
            {
                Assert.That(workerThreadId, Is.Not.EqualTo(callerThreadId));
                Assert.That(psi.FileName, Is.EqualTo(cmdName));
                Assert.That(psi.Arguments, Is.EqualTo("--probe"));
            });

            // Empty RunCommand must synchronously reject and notify error.
            var executeCommandMethod = typeof(ShellMain).GetMethod("ExecuteCommand", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var emptyOk = (bool)executeCommandMethod.Invoke(plugin, [plugin.DefaultProcessStarter, "   ", false])!;
            Assert.That(emptyOk, Is.False);
            await errorShown.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            gate.Set();
            await Task.WhenAll(workerCompletions).WaitAsync(TimeSpan.FromSeconds(5));
            Environment.SetEnvironmentVariable("PATH", previousPath);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task WindowsExplorer_SkipsNonExplorerClasses_And_DialogJump_HandlesConcurrentDisableCleanlyAsync()
    {
        var previousAppApi = App.API;
        var api = CreateBasicApiMock();
        typeof(App).GetProperty(nameof(App.API))!.SetValue(null, api.Object);
        try
        {
            var services = new Mock<System.IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API);
            services.Setup(p => p.GetService(typeof(AppSettings)))
                .Returns(() => new AppSettings());
            CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured by another test fixture in this process.
        }

        Application app = null;
        Window testWindow = null;

        try
        {
            app = await GetOrCreateWpfApplicationAsync();
            var nonExplorerHwnd = await app.Dispatcher.InvokeAsync(() =>
            {
                testWindow = new Window { Width = 100, Height = 100, ShowActivated = false };
                return new System.Windows.Interop.WindowInteropHelper(testWindow).EnsureHandle();
            });

            var explorer = new WindowsExplorer();
            var desktopHwnd = Win32PInvoke.GetDesktopWindow();

            Assert.Multiple(() =>
            {
                Assert.That(explorer.CheckExplorerWindow(IntPtr.Zero), Is.Null);
                Assert.That(explorer.CheckExplorerWindow(nonExplorerHwnd), Is.Null);
                Assert.That(explorer.CheckExplorerWindow(desktopHwnd), Is.Null);
            });

            var taskbarHwnd = Win32PInvoke.FindWindowEx(Win32Hwnd.Null, Win32Hwnd.Null, "Shell_TrayWnd", null);
            if (!taskbarHwnd.IsNull)
            {
                var sw = Stopwatch.StartNew();
                var taskbarResult = explorer.CheckExplorerWindow(taskbarHwnd);
                sw.Stop();
                Assert.Multiple(() =>
                {
                    Assert.That(taskbarResult, Is.Null);
                    Assert.That(sw.ElapsedMilliseconds, Is.LessThan(200),
                        "Non-CabinetWClass/ExploreWClass explorer.exe windows (e.g. Shell_TrayWnd) must be skipped immediately.");
                });
            }

            // Verify SetupDialogJump(true/false) + EnsureDialogTrackingHooksAsync concurrent lifecycle safety.
            var ensureMethod = typeof(DialogJump).GetMethod("EnsureDialogTrackingHooksAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var enabledField = typeof(DialogJump).GetField("_enabled", BindingFlags.Static | BindingFlags.NonPublic)!;
            var hookFields = new[]
            {
                "_foregroundChangeHook",
                "_dialogEndChangeHook",
                "_locationChangeHook",
                "_destroyChangeHook",
                "_hideChangeHook",
                "_moveSizeHook"
            }.Select(name => typeof(DialogJump).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!).ToArray();

            for (var i = 0; i < 5; i++)
            {
                DialogJump.SetupDialogJump(true);
                await (Task)ensureMethod.Invoke(null, null)!;
                DialogJump.SetupDialogJump(false);
            }

            Assert.That((bool)enabledField.GetValue(null)!, Is.False);
            foreach (var field in hookFields)
            {
                var hookValue = field.GetValue(null)!;
                var isNull = (bool)hookValue.GetType().GetProperty("IsNull", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(hookValue)!;
                Assert.That(isNull, Is.True, $"Hook field {field.Name} must be unhooked after SetupDialogJump(false).");
            }
        }
        finally
        {
            DialogJump.SetupDialogJump(false);
            if (app != null && testWindow != null)
            {
                await app.Dispatcher.InvokeAsync(() => testWindow.Close());
            }
            typeof(App).GetProperty(nameof(App.API))!.SetValue(null, previousAppApi);
        }
    }

    [Test]
    public async Task MainViewModel_ReQueryAndBackToQueryResults_AreSafeOffUiThreadAsync()
    {
        var previousAppApi = App.API;
        var api = CreateBasicApiMock();
        typeof(App).GetProperty(nameof(App.API))!.SetValue(null, api.Object);

        try
        {
            var settings = new AppSettings();
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            typeof(MainViewModel).GetField("<Settings>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, settings);

            var resultsVm = new ResultsViewModel(settings, vm);
            var contextMenuVm = new ResultsViewModel(settings, vm);
            var historyVm = new ResultsViewModel(settings, vm);
            typeof(MainViewModel).GetField("<Results>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, resultsVm);
            typeof(MainViewModel).GetField("<ContextMenu>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, contextMenuVm);
            typeof(MainViewModel).GetField("<History>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, historyVm);
            typeof(MainViewModel).GetField("_queryTextBeforeLeaveResults", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, string.Empty);

            // When Application.Current is null, off-UI-thread calls must not throw.
            if (Application.Current == null)
            {
                typeof(MainViewModel).GetField("_selectedResults", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, contextMenuVm);
                await Task.Run(() =>
                {
                    vm.ReQuery();
                    vm.BackToQueryResults();
                });
                Assert.That(vm.SelectedResults, Is.SameAs(resultsVm));
            }

            // When Application.Current.Dispatcher exists on a separate STA thread, calling BackToQueryResults
            // or ReQuery() from a background ThreadPool thread must marshal cleanly onto the UI Dispatcher thread.
            var app = await GetOrCreateWpfApplicationAsync();
            typeof(MainViewModel).GetField("_selectedResults", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, contextMenuVm);

            var switchedOnThreadId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.SelectedResults) && ReferenceEquals(vm.SelectedResults, resultsVm))
                {
                    switchedOnThreadId.TrySetResult(Environment.CurrentManagedThreadId);
                }
            };

            await Task.Run(() =>
            {
                // ReQuery() when ContextMenu is selected is safe and does not touch WPF state on background thread.
                vm.ReQuery();
                vm.BackToQueryResults();
            });

            var actualThreadId = await switchedOnThreadId.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Multiple(() =>
            {
                Assert.That(actualThreadId, Is.EqualTo(app.Dispatcher.Thread.ManagedThreadId),
                    "BackToQueryResults must marshal SelectedResults update to the UI Dispatcher thread.");
                Assert.That(vm.SelectedResults, Is.SameAs(resultsVm));
            });
        }
        finally
        {
            typeof(App).GetProperty(nameof(App.API))!.SetValue(null, previousAppApi);
        }
    }

    [Test]
    public async Task ResultManager_OpenFile_WhenMainContextIsNull_DoesNotThrowUnobservedNullReferenceExceptionAsync()
    {
        var previousMainContext = ExplorerMain.Context;
        var previousInvoker = ResultManager.OpenFileInvoker;
        var unobservedExceptions = new ConcurrentQueue<Exception>();

        void OnUnobserved(object sender, UnobservedTaskExceptionEventArgs e)
        {
            unobservedExceptions.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var api = CreateBasicApiMock();
            ResultManager.Init(new PluginInitContext { API = api.Object }, new ExplorerSettings());
            ExplorerMain.Context = null;

            var invokerEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ResultManager.OpenFileInvoker = (_, _, _) =>
            {
                invokerEntered.TrySetResult(true);
                throw new InvalidOperationException("simulated launch failure");
            };

            ResultManager.OpenFile(@"C:\Fake\broken_without_context.exe", @"C:\Fake", asAdmin: false);
            await invokerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Allow the background Task.Run catch block to settle before forcing finalization of any faulted task.
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.That(unobservedExceptions, Is.Empty,
                $"ResultManager.OpenFile must not throw an unobserved exception when ExplorerMain.Context is null: {string.Join(Environment.NewLine, unobservedExceptions)}");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            ResultManager.OpenFileInvoker = previousInvoker;
            ExplorerMain.Context = previousMainContext;
        }
    }

    [Test]
    public async Task Windows_DialogJump_SetupDialogJump_RapidDisableThenEnable_DoesNotWipeActiveHooksAsync()
    {
        var previousAppApi = App.API;
        var api = CreateBasicApiMock();
        typeof(App).GetProperty(nameof(App.API))!.SetValue(null, api.Object);
        try
        {
            var services = new Mock<System.IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API);
            services.Setup(p => p.GetService(typeof(AppSettings)))
                .Returns(() => new AppSettings());
            CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured by another test fixture in this process.
        }

        var enabledField = typeof(DialogJump).GetField("_enabled", BindingFlags.Static | BindingFlags.NonPublic)!;
        var fgHookField = typeof(DialogJump).GetField("_foregroundChangeHook", BindingFlags.Static | BindingFlags.NonPublic)!;
        var dialogEndHookField = typeof(DialogJump).GetField("_dialogEndChangeHook", BindingFlags.Static | BindingFlags.NonPublic)!;

        try
        {
            var app = await GetOrCreateWpfApplicationAsync();
            await app.Dispatcher.InvokeAsync(() => DialogJump.SetupDialogJump(true));

            var dispatcherBlocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseDispatcher = new ManualResetEventSlim(false);
            var blockOp = app.Dispatcher.BeginInvoke(() =>
            {
                dispatcherBlocked.TrySetResult(true);
                releaseDispatcher.Wait(TimeSpan.FromSeconds(5));
            });

            try
            {
                await dispatcherBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));

                // Disable from a background thread while the UI dispatcher is briefly busy,
                // so UnhookWinEvents is queued onto the UI dispatcher.
                var disableTask = Task.Run(() => DialogJump.SetupDialogJump(false));

                Assert.That(SpinWait.SpinUntil(() => !(bool)enabledField.GetValue(null)!, 1000), Is.True,
                    "SetupDialogJump(false) should transition _enabled to false.");

                // Re-enable before the queued UnhookWinEvents executes on the UI dispatcher.
                await Task.Run(() => DialogJump.SetupDialogJump(true));

                // Unblock the UI dispatcher so the stale UnhookWinEvents runs.
                releaseDispatcher.Set();
                await blockOp.Task.WaitAsync(TimeSpan.FromSeconds(2));
                await disableTask.WaitAsync(TimeSpan.FromSeconds(2));

                var isEnabled = (bool)enabledField.GetValue(null)!;
                var fgHook = fgHookField.GetValue(null)!;
                var dialogEndHook = dialogEndHookField.GetValue(null)!;
                var fgHookIsNull = (bool)fgHook.GetType().GetProperty("IsNull", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(fgHook)!;
                var dialogEndHookIsNull = (bool)dialogEndHook.GetType().GetProperty("IsNull", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialogEndHook)!;

                Assert.Multiple(() =>
                {
                    Assert.That(isEnabled, Is.True);
                    Assert.That(fgHookIsNull, Is.False,
                        "Stale UnhookWinEvents from a prior SetupDialogJump(false) must not unhook active foreground hook after re-enable.");
                    Assert.That(dialogEndHookIsNull, Is.False,
                        "Stale UnhookWinEvents from a prior SetupDialogJump(false) must not unhook active dialog-end hook after re-enable.");
                });
            }
            finally
            {
                releaseDispatcher.Set();
                await blockOp.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            DialogJump.SetupDialogJump(false);
            typeof(App).GetProperty(nameof(App.API))!.SetValue(null, previousAppApi);
        }
    }

    private sealed class TrackingSynchronizationContext : SynchronizationContext
    {
        private int _postCount;
        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object state)
        {
            Interlocked.Increment(ref _postCount);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    d(state);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            });
        }
    }

    private static Task<Application> GetOrCreateWpfApplicationAsync()
    {
        var current = Application.Current;
        if (current != null)
        {
            if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished ||
                !current.Dispatcher.Thread.IsAlive)
            {
                throw new InvalidOperationException("The existing WPF application dispatcher is unavailable.");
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
            catch (Exception ex)
            {
                ready.TrySetException(ex);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    private static Mock<IPublicAPI> CreateBasicApiMock()
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        api.Setup(a => a.FuzzySearch(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new MatchResult(true, SearchPrecisionScore.Regular, [0], 100));
        return api;
    }
}
