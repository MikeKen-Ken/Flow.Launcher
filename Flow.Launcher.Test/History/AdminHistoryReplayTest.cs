#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Helper;
using Flow.Launcher.History;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Storage;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test.History;

[TestFixture]
public class AdminHistoryReplayTest
{
    private const string ExplorerPluginId = "572be03c74c642baae319fc283e561a8";
    private const string ShellPluginId = "D409510CD0D2481F853690A07E6DC426";
    private const string ProgramPluginId = "791FC278BA414111B8D1886DFE447410";

    private IPublicAPI? _previousApi;

    [OneTimeSetUp]
    public void ConfigureServices()
    {
        try
        {
            var services = new Mock<IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API);
            Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured by another test fixture in this process.
        }
    }

    [SetUp]
    public void SetUp()
    {
        _previousApi = App.API;
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key switch
        {
            "RunAsAdminHotkey" => "Run As Admin",
            "executeQuery" => "Execute {0}",
            "lastExecuteTime" => "Last executed {0}",
            _ => key
        });
        SetApi(api.Object);
    }

    [TearDown]
    public void TearDown()
    {
        SetApi(_previousApi);
    }

    [Test]
    public void FindMenuItem_MatchesLegacyRunAsAdministrator_WhenUiLanguageChangedToChinese()
    {
        var menus = new[]
        {
            new Result { Title = "打开文件所在文件夹" },
            new Result
            {
                Title = "以管理员身份运行",
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.run-as-administrator",
                    Label = "以管理员身份运行",
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                }
            }
        };

        var provenance = new HistoryProvenance
        {
            ActionId = ContextMenuHistory.ActionIdPrefix + "Run as administrator",
            ActionLabel = "Run as administrator",
            FromContextMenu = true
        };

        var found = ContextMenuHistory.FindMenuItem(menus, provenance);

        Assert.That(found, Is.Not.Null);
        Assert.That(found!.HistoryAction?.Id, Is.EqualTo("explorer.run-as-administrator"));
    }

    [Test]
    public async Task TryExecuteContextMenuAsync_ReplaysExplorerAdmin_WhenBroadQueryMissesButDirectPathExistsAsync()
    {
        const string fullPath = @"C:\Program Files\RocketX\rocketx.exe";
        var item = new LastOpenedHistoryResult
        {
            Title = "rocketx.exe",
            SubTitle = @"C:\Program Files\RocketX",
            PluginID = ExplorerPluginId,
            Query = "rocket",
            RecordKey = null,
            Provenance = new HistoryProvenance
            {
                PluginName = "文件管理器",
                ActionKeyword = string.Empty,
                SearchText = "rocket",
                ActionId = "explorer.run-as-administrator",
                ActionLabel = "以管理员身份运行",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        var executedAdmin = false;
        var queriedSearches = new List<string>();
        var metadata = CreateExplorerMetadata();

        var replayed = await ResultHelper.TryExecuteContextMenuAsync(
            item,
            new ActionContext(),
            _ => metadata,
            (query, _) =>
            {
                queriedSearches.Add(query.Search);
                if (string.Equals(query.Search, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult<List<Result>?>(
                    [
                        new Result
                        {
                            Title = "rocketx.exe",
                            SubTitle = @"C:\Program Files\RocketX",
                            PluginID = ExplorerPluginId
                        }
                    ]);
                }

                return Task.FromResult<List<Result>?>([
                    new Result
                    {
                        Title = "unrelated.txt",
                        SubTitle = @"C:\Other",
                        PluginID = ExplorerPluginId
                    }
                ]);
            },
            _ => Task.FromResult(new List<Result>
            {
                new()
                {
                    Title = "以管理员身份运行",
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.run-as-administrator",
                        Label = "以管理员身份运行",
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ =>
                    {
                        executedAdmin = true;
                        return true;
                    }
                }
            }),
            path => string.Equals(path, fullPath, StringComparison.OrdinalIgnoreCase));

        Assert.Multiple(() =>
        {
            Assert.That(replayed, Is.True);
            Assert.That(executedAdmin, Is.True);
            Assert.That(queriedSearches, Does.Contain(fullPath));
        });
    }

    [Test]
    public async Task TryExecuteContextMenuAsync_MatchesSourceCaseInsensitivelyAsync()
    {
        var item = new LastOpenedHistoryResult
        {
            Title = "rocketx.exe",
            SubTitle = @"C:\Program Files\RocketX",
            PluginID = ExplorerPluginId,
            Query = "rocket",
            Provenance = new HistoryProvenance
            {
                SearchText = "rocket",
                ActionId = "explorer.run-as-administrator",
                ActionLabel = "以管理员身份运行",
                FromContextMenu = true
            }
        };

        var executedAdmin = false;
        var metadata = CreateExplorerMetadata();

        var replayed = await ResultHelper.TryExecuteContextMenuAsync(
            item,
            new ActionContext(),
            _ => metadata,
            (_, _) => Task.FromResult<List<Result>?>(
            [
                new Result
                {
                    Title = "RocketX.exe",
                    SubTitle = @"c:\program files\rocketx",
                    PluginID = ExplorerPluginId
                }
            ]),
            _ => Task.FromResult(new List<Result>
            {
                new()
                {
                    Title = "以管理员身份运行",
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.run-as-administrator",
                        Label = "以管理员身份运行",
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ =>
                    {
                        executedAdmin = true;
                        return true;
                    }
                }
            }));

        Assert.Multiple(() =>
        {
            Assert.That(replayed, Is.True);
            Assert.That(executedAdmin, Is.True);
        });
    }

    [Test]
    public async Task TryExecuteContextMenuAsync_ReplaysLegacyRunAsAdminEndToEndAsync()
    {
        var item = new LastOpenedHistoryResult
        {
            Title = "clash-verge.exe",
            SubTitle = @"C:\Apps\Clash Verge",
            PluginID = ExplorerPluginId,
            Query = "clash file:",
            Provenance = new HistoryProvenance
            {
                PluginName = "Explorer",
                SearchText = "clash file:",
                ActionId = ContextMenuHistory.ActionIdPrefix + "Run as administrator",
                ActionLabel = "Run as administrator",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        var executedAdmin = false;
        var metadata = CreateExplorerMetadata();

        var replayed = await ResultHelper.TryExecuteContextMenuAsync(
            item,
            new ActionContext(),
            _ => metadata,
            (_, _) => Task.FromResult<List<Result>?>(
            [
                new Result
                {
                    Title = "clash-verge.exe",
                    SubTitle = @"C:\Apps\Clash Verge",
                    PluginID = ExplorerPluginId
                }
            ]),
            _ => Task.FromResult(new List<Result>
            {
                new()
                {
                    Title = "以管理员身份运行",
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.run-as-administrator",
                        Label = "以管理员身份运行",
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ =>
                    {
                        executedAdmin = true;
                        return true;
                    }
                }
            }));

        Assert.Multiple(() =>
        {
            Assert.That(replayed, Is.True);
            Assert.That(executedAdmin, Is.True);
        });
    }

    [Test]
    public void ElevatedShortcutHistory_StaysSeparateSurvivesJsonAndReplaysWithCtrlShift()
    {
        var history = new Storage.History();
        var shellResult = new Result
        {
            Title = "ipconfig /flushdns",
            SubTitle = "已执行 1 次",
            PluginID = ShellPluginId,
            RecordKey = "ipconfig /flushdns",
            OriginQuery = new Query
            {
                OriginalQuery = "> ipconfig /flushdns",
                TrimmedQuery = "> ipconfig /flushdns",
                ActionKeyword = ">",
                Search = "ipconfig /flushdns",
                SearchTerms = ["ipconfig", "/flushdns"]
            },
            HistoryAction = new HistoryActionDescriptor
            {
                Id = "shell.execute",
                Label = "通过命令行运行",
                Kind = HistoryActionKind.Execute
            }
        };

        Assert.Multiple(() =>
        {
            Assert.That(history.Add(shellResult), Is.True);
            Assert.That(history.Add(shellResult, runAsAdministrator: true), Is.True);
            Assert.That(history.LastOpenedHistoryItems, Has.Count.EqualTo(2));
        });

        var prepared = HistoryResultSorter.Prepare(
            history.LastOpenedHistoryItems,
            HistoryStyle.LastOpened,
            HistorySortOrder.NewestFirst);
        Assert.That(prepared, Has.Exactly(2).Items);

        var elevatedEntry = history.LastOpenedHistoryItems[1];
        var restored = JsonSerializer.Deserialize<LastOpenedHistoryResult>(JsonSerializer.Serialize(elevatedEntry));
        var copied = restored!.DeepCopyForHistoryStyle(isHistoryStyleLastOpened: true);
        var presentation = HistoryPresentation.From(copied);
        var replayContext = HistoryReplay.CreateActionContext(restored, new ActionContext());

        Assert.Multiple(() =>
        {
            Assert.That(restored.Provenance.RunAsAdministrator, Is.True);
            Assert.That(copied.Provenance.RunAsAdministrator, Is.True);
            Assert.That(presentation.ActionLabel, Is.EqualTo("Run As Admin"));
            Assert.That(presentation.ActionKind, Is.EqualTo(HistoryActionKind.Execute));
            Assert.That(replayContext.SpecialKeyState.CtrlPressed, Is.True);
            Assert.That(replayContext.SpecialKeyState.ShiftPressed, Is.True);
        });

        var originalNormalContext = new ActionContext { SpecialKeyState = SpecialKeyState.Default };
        var normalContext = HistoryReplay.CreateActionContext(history.LastOpenedHistoryItems[0], originalNormalContext);
        Assert.Multiple(() =>
        {
            Assert.That(normalContext, Is.SameAs(originalNormalContext));
            Assert.That(normalContext.SpecialKeyState.CtrlPressed, Is.False);
            Assert.That(normalContext.SpecialKeyState.ShiftPressed, Is.False);
        });
    }

    [Test]
    public void IsElevatedShortcut_OnlyMatchesAdminCapableResults()
    {
        var ctrlShift = new SpecialKeyState { CtrlPressed = true, ShiftPressed = true };
        var shellResult = new Result { PluginID = ShellPluginId, Title = "whoami" };
        var programResult = new Result { PluginID = ProgramPluginId, Title = "cmd.exe" };
        var explorerFileResult = new Result
        {
            PluginID = ExplorerPluginId,
            Title = "rocketx.exe",
            SubTitle = @"C:\Program Files\RocketX",
            CopyText = @"C:\Program Files\RocketX\rocketx.exe"
        };
        var explorerFolderResult = new Result
        {
            PluginID = ExplorerPluginId,
            Title = "RocketX",
            SubTitle = @"C:\Program Files",
            CopyText = @"C:\Program Files\RocketX"
        };

        Assert.Multiple(() =>
        {
            Assert.That(HistoryReplay.IsElevatedShortcut(shellResult, ctrlShift), Is.True);
            Assert.That(HistoryReplay.IsElevatedShortcut(programResult, ctrlShift), Is.True);
            Assert.That(HistoryReplay.IsElevatedShortcut(explorerFileResult, ctrlShift, p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)), Is.True);
            Assert.That(HistoryReplay.IsElevatedShortcut(explorerFolderResult, ctrlShift, p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)), Is.False);
            Assert.That(HistoryReplay.IsElevatedShortcut(shellResult, SpecialKeyState.Default), Is.False);
        });
    }

    [Test]
    public async Task TryExecuteContextMenuAsync_BlocksDestructiveMenusAndProvenanceAsync()
    {
        var metadata = CreateExplorerMetadata();
        var executed = false;

        var destructiveMenuItem = new LastOpenedHistoryResult
        {
            Title = "target.txt",
            SubTitle = @"C:\Docs",
            PluginID = ExplorerPluginId,
            Query = "target",
            Provenance = new HistoryProvenance
            {
                ActionId = "explorer.delete",
                ActionLabel = "Delete",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        var resultMenuBlocked = await ResultHelper.TryExecuteContextMenuAsync(
            destructiveMenuItem,
            new ActionContext(),
            _ => metadata,
            (_, _) => Task.FromResult<List<Result>?>([new Result { Title = "target.txt", SubTitle = @"C:\Docs", PluginID = ExplorerPluginId }]),
            _ => Task.FromResult(new List<Result>
            {
                new()
                {
                    Title = "Delete",
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.delete",
                        Label = "Delete",
                        Kind = HistoryActionKind.Destructive,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ => { executed = true; return true; }
                }
            }));

        destructiveMenuItem.Provenance.ActionKind = HistoryActionKind.Destructive;
        var resultProvenanceBlocked = await ResultHelper.TryExecuteContextMenuAsync(
            destructiveMenuItem,
            new ActionContext(),
            _ => metadata,
            (_, _) => Task.FromResult<List<Result>?>([new Result { Title = "target.txt", SubTitle = @"C:\Docs", PluginID = ExplorerPluginId }]),
            _ => Task.FromResult(new List<Result>
            {
                new()
                {
                    Title = "Delete",
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.delete",
                        Label = "Delete",
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ => { executed = true; return true; }
                }
            }));

        Assert.Multiple(() =>
        {
            Assert.That(resultMenuBlocked, Is.Null);
            Assert.That(resultProvenanceBlocked, Is.Null);
            Assert.That(executed, Is.False);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(new LastOpenedHistoryResult
            {
                Provenance = new HistoryProvenance { ActionKind = HistoryActionKind.Destructive, ReplayMode = HistoryReplayMode.Execute }
            }), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(new LastOpenedHistoryResult
            {
                Provenance = new HistoryProvenance { ActionKind = HistoryActionKind.Execute, ReplayMode = HistoryReplayMode.ShowQuery }
            }), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(new LastOpenedHistoryResult
            {
                Provenance = new HistoryProvenance { ActionKind = HistoryActionKind.Execute, ReplayMode = HistoryReplayMode.Execute }
            }), Is.False);
        });
    }

    [Test]
    public void ShellPlugin_CommandAndElevatedMenus_DowngradeToShowQuery()
    {
        var contextProp = typeof(Flow.Launcher.Plugin.Shell.Main).GetProperty(
            "Context",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var previousContext = contextProp?.GetValue(null);
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        contextProp?.SetValue(null, new PluginInitContext(new PluginMetadata(), api.Object));

        try
        {
            var shellPlugin = new Flow.Launcher.Plugin.Shell.Main();
            var contextMenus = shellPlugin.LoadContextMenus(new Result
            {
                Title = "ipconfig /flushdns",
                PluginID = ShellPluginId
            });

            var runAsDiffUser = contextMenus.Find(r => r.HistoryAction?.Id == "shell.run-as-different-user");
            var runAsAdmin = contextMenus.Find(r => r.HistoryAction?.Id == "shell.run-as-administrator");
            var copy = contextMenus.Find(r => r.HistoryAction?.Id == "shell.copy");

            var createHistoryAction = typeof(Flow.Launcher.Plugin.Shell.Main).GetMethod(
                "CreateHistoryAction",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var executeDescriptor = (HistoryActionDescriptor?)createHistoryAction?.Invoke(null, null);

            Assert.Multiple(() =>
            {
                Assert.That(executeDescriptor, Is.Not.Null);
                Assert.That(executeDescriptor!.Id, Is.EqualTo("shell.execute"));
                Assert.That(executeDescriptor.ReplayMode, Is.EqualTo(HistoryReplayMode.ShowQuery));

                Assert.That(runAsDiffUser?.HistoryAction?.ReplayMode, Is.EqualTo(HistoryReplayMode.ShowQuery));
                Assert.That(runAsAdmin?.HistoryAction?.ReplayMode, Is.EqualTo(HistoryReplayMode.ShowQuery));
                Assert.That(copy?.HistoryAction?.ReplayMode, Is.EqualTo(HistoryReplayMode.Execute));
            });
        }
        finally
        {
            contextProp?.SetValue(null, previousContext);
        }
    }

    [Test]
    public void ShouldBlockDirectHistoryReplay_BlocksShellCommandsIncludingCtrlShiftAndLegacyEntries()
    {
        var legacyNoProvenance = new LastOpenedHistoryResult
        {
            Title = "whoami",
            PluginID = ShellPluginId,
            Query = "> whoami",
            Provenance = null
        };

        var legacyExecuteProvenance = new LastOpenedHistoryResult
        {
            Title = "ipconfig /flushdns",
            PluginID = ShellPluginId,
            Query = "> ipconfig /flushdns",
            Provenance = new HistoryProvenance
            {
                ActionId = "shell.execute",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                RunAsAdministrator = true
            }
        };

        var ctrlShiftElevatedShell = new LastOpenedHistoryResult
        {
            Title = "netsh winsock reset",
            PluginID = ShellPluginId,
            Query = "> netsh winsock reset",
            Provenance = new HistoryProvenance
            {
                ActionId = "shell.run-as-administrator",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.ShowQuery,
                RunAsAdministrator = true,
                FromContextMenu = true
            }
        };

        var shellCopy = new LastOpenedHistoryResult
        {
            Title = "whoami",
            PluginID = ShellPluginId,
            Query = "> whoami",
            Provenance = new HistoryProvenance
            {
                ActionId = "shell.copy",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        string? changedQuery = null;
        var apiMock = new Mock<IPublicAPI>();
        apiMock.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        apiMock.Setup(a => a.ChangeQuery(It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<string, bool>((q, _) => changedQuery = q);
        SetApi(apiMock.Object);
        ResultHelper.NavigateToHistoryQuery(ctrlShiftElevatedShell);

        Assert.Multiple(() =>
        {
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(legacyNoProvenance), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(legacyExecuteProvenance), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(ctrlShiftElevatedShell), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(shellCopy), Is.False);
            Assert.That(changedQuery, Is.EqualTo("> netsh winsock reset"));
        });
    }

    [Test]
    public void ShouldBlockDirectHistoryReplay_BlocksExplorerNativeContextMenuAndAllowsExplicitExplorerAdmin()
    {
        var nativeContextMenuShowQuery = new LastOpenedHistoryResult
        {
            Title = "secret.exe",
            SubTitle = @"C:\Tools",
            PluginID = ExplorerPluginId,
            Query = "secret",
            Provenance = new HistoryProvenance
            {
                ActionId = "explorer.native-context-menu:open",
                ActionLabel = "Open",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.ShowQuery,
                FromContextMenu = true
            }
        };

        var legacyNativeContextMenuExecute = new LastOpenedHistoryResult
        {
            Title = "secret.exe",
            SubTitle = @"C:\Tools",
            PluginID = ExplorerPluginId,
            Query = "secret",
            Provenance = new HistoryProvenance
            {
                ActionId = "explorer.native-context-menu:delete",
                ActionLabel = "Delete",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        var legacyUnannotatedContextMenu = new LastOpenedHistoryResult
        {
            Title = "secret.exe",
            SubTitle = @"C:\Tools",
            PluginID = ExplorerPluginId,
            Query = "secret",
            Provenance = new HistoryProvenance
            {
                ActionId = ContextMenuHistory.ActionIdPrefix + "Custom Shell Verb",
                ActionLabel = "Custom Shell Verb",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        var explicitExplorerAdmin = new LastOpenedHistoryResult
        {
            Title = "rocketx.exe",
            SubTitle = @"C:\Program Files\RocketX",
            PluginID = ExplorerPluginId,
            Query = "rocket",
            Provenance = new HistoryProvenance
            {
                ActionId = "explorer.run-as-administrator",
                ActionLabel = "Run as administrator",
                ActionKind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.Execute,
                FromContextMenu = true
            }
        };

        Assert.Multiple(() =>
        {
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(nativeContextMenuShowQuery), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(legacyNativeContextMenuExecute), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(legacyUnannotatedContextMenu), Is.True);
            Assert.That(Flow.Launcher.ViewModel.MainViewModel.ShouldBlockDirectHistoryReplay(explicitExplorerAdmin), Is.False);
        });
    }

    private static PluginMetadata CreateExplorerMetadata() => new()
    {
        ID = ExplorerPluginId,
        Name = "文件管理器",
        ActionKeyword = Query.GlobalPluginWildcardSign,
        ActionKeywords = [Query.GlobalPluginWildcardSign]
    };

    private static void SetApi(IPublicAPI? api)
    {
        typeof(App)
            .GetProperty(nameof(App.API), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!
            .SetValue(null, api);
    }
}
