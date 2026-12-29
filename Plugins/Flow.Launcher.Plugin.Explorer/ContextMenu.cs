using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.VisualBasic.FileIO;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.QuickAccessLinks;
using Flow.Launcher.Plugin.Explorer.Helper;
using Flow.Launcher.Plugin.Explorer.ViewModels;

namespace Flow.Launcher.Plugin.Explorer
{
    internal class ContextMenu : IContextMenu
    {
        private static readonly string ClassName = nameof(ContextMenu);

        // Host actions appended after this list (top most, plugin settings, plugin info) use the default score.
        // Keep inlined shell items under that whole custom menu.
        private const int InlinedNativeContextMenuScore = -1;

        private PluginInitContext Context { get; set; }

        private Settings Settings { get; set; }

        private readonly Func<string, bool, bool> _deleteToRecycleBin;
        private readonly Func<string, bool, bool> _deletePermanently;
        private readonly Func<ProcessStartInfo, bool> _startProcess;

        public ContextMenu(PluginInitContext context, Settings settings)
            : this(context, settings, null, null, null)
        {
        }

        internal ContextMenu(
            PluginInitContext context,
            Settings settings,
            Func<string, bool, bool> deleteToRecycleBin = null,
            Func<string, bool, bool> deletePermanently = null,
            Func<ProcessStartInfo, bool> startProcess = null)
        {
            Context = context;
            Settings = settings;
            _deleteToRecycleBin = deleteToRecycleBin ?? DefaultDeleteToRecycleBin;
            _deletePermanently = deletePermanently ?? DefaultDeletePermanently;
            _startProcess = startProcess ?? StartAndDisposeProcess;
        }

        public List<Result> LoadContextMenus(Result selectedResult)
        {
            var contextMenus = new List<Result>();
            if (selectedResult.ContextData is SearchResult record)
            {
                if (record.Type == ResultType.File && !string.IsNullOrEmpty(Settings.EditorPath))
                    contextMenus.Add(CreateOpenWithEditorResult(record, Settings.EditorPath));

                if ((record.Type == ResultType.Folder || record.Type == ResultType.Volume) && !string.IsNullOrEmpty(Settings.FolderEditorPath))
                    contextMenus.Add(CreateOpenWithEditorResult(record, Settings.FolderEditorPath));

                if (record.Type == ResultType.Folder)
                {
                    contextMenus.Add(CreateOpenWithShellResult(record));
                    if (record.WindowsIndexed)
                    {
                        contextMenus.Add(CreateAddToIndexSearchExclusionListResult(record));
                    }
                }

                contextMenus.Add(CreateOpenContainingFolderResult(record));

                if (record.Type == ResultType.File)
                {
                    contextMenus.Add(CreateOpenResult(record));
                    contextMenus.Add(CreateOpenWithMenu(record));

                    if (CanRunAsAdministrator(record.FullPath))
                        contextMenus.Add(CreateRunAsAdministratorResult(record));
                }

                if (record.WindowsIndexed)
                {
                    contextMenus.Add(CreateOpenWindowsIndexingOptions());
                }

                var icoPath = (record.Type == ResultType.File) ? Constants.FileImagePath : Constants.FolderImagePath;
                bool isFile = record.Type == ResultType.File;

                if (Settings.QuickAccessLinks.All(x => !x.Path.Equals(record.FullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    contextMenus.Add(new Result
                    {
                        Title = Localize.plugin_explorer_add_to_quickaccess_title(),
                        SubTitle = Localize.plugin_explorer_add_to_quickaccess_subtitle(),
                        HistoryAction = new HistoryActionDescriptor
                        {
                            Id = "explorer.add-to-quick-access",
                            Label = Localize.plugin_explorer_add_to_quickaccess_title(),
                            Kind = HistoryActionKind.Execute,
                            ReplayMode = HistoryReplayMode.Execute
                        },
                        Action = (context) =>
                        {
                            Settings.QuickAccessLinks.Add(new AccessLink
                            {
                                Name = record.FullPath.GetPathName(),
                                Path = record.FullPath,
                                Type = record.Type
                            });

                            Context.API.ShowMsg(Localize.plugin_explorer_addfilefoldersuccess(),
                                Localize.plugin_explorer_addfilefoldersuccess_detail(),
                                Constants.ExplorerIconImageFullPath);

                            return true;
                        },
                        SubTitleToolTip = Localize.plugin_explorer_contextmenu_titletooltip(),
                        TitleToolTip = Localize.plugin_explorer_contextmenu_titletooltip(),
                        IcoPath = Constants.QuickAccessImagePath,
                        Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue718"),
                    });
                }
                else
                {
                    contextMenus.Add(new Result
                    {
                        Title = Localize.plugin_explorer_remove_from_quickaccess_title(),
                        SubTitle = Localize.plugin_explorer_remove_from_quickaccess_subtitle(),
                        HistoryAction = new HistoryActionDescriptor
                        {
                            Id = "explorer.remove-from-quick-access",
                            Label = Localize.plugin_explorer_remove_from_quickaccess_title(),
                            Kind = HistoryActionKind.Destructive,
                            ReplayMode = HistoryReplayMode.Execute
                        },
                        Action = (context) =>
                        {
                            Settings.QuickAccessLinks.Remove(Settings.QuickAccessLinks.FirstOrDefault(x => string.Equals(x.Path, record.FullPath, StringComparison.OrdinalIgnoreCase)));

                            Context.API.ShowMsg(Localize.plugin_explorer_removefilefoldersuccess(),
                                Localize.plugin_explorer_removefilefoldersuccess_detail(),
                                Constants.ExplorerIconImageFullPath);

                            return true;
                        },
                        SubTitleToolTip = Localize.plugin_explorer_contextmenu_remove_titletooltip(),
                        TitleToolTip = Localize.plugin_explorer_contextmenu_remove_titletooltip(),
                        IcoPath = Constants.RemoveQuickAccessImagePath,
                        Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\uecc9")
                    });
                }

                contextMenus.Add(new Result
                {
                    Title = Localize.plugin_explorer_copypath(),
                    SubTitle = Localize.plugin_explorer_copypath_subtitle(),
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.copy-path",
                        Label = Localize.plugin_explorer_copypath(),
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ =>
                    {
                        try
                        {
                            Context.API.CopyToClipboard(record.FullPath);
                            return true;
                        }
                        catch (Exception e)
                        {
                            LogException("Fail to set text in clipboard", e);
                            Context.API.ShowMsgError(Localize.plugin_explorer_fail_to_set_text());
                            return false;
                        }
                    },
                    IcoPath = Constants.CopyImagePath,
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue8c8")
                });

                contextMenus.Add(new Result
                {
                    Title = Localize.plugin_explorer_copyname(),
                    SubTitle = Localize.plugin_explorer_copyname_subtitle(),
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.copy-name",
                        Label = Localize.plugin_explorer_copyname(),
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ =>
                    {
                        try
                        {
                            Context.API.CopyToClipboard(Path.GetFileName(record.FullPath));
                            return true;
                        }
                        catch (Exception e)
                        {
                            LogException("Fail to set text in clipboard", e);
                            Context.API.ShowMsgError(Localize.plugin_explorer_fail_to_set_text());
                            return false;
                        }
                    },
                    IcoPath = Constants.CopyImagePath,
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue8c8")
                });

                contextMenus.Add(new Result
                {
                    Title = Localize.plugin_explorer_copyfilefolder(),
                    SubTitle = isFile ? Localize.plugin_explorer_copyfile_subtitle(): Localize.plugin_explorer_copyfolder_subtitle(),
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "explorer.copy-file",
                        Label = Localize.plugin_explorer_copyfilefolder(),
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = _ =>
                    {
                        try
                        {
                            Context.API.CopyToClipboard(record.FullPath, directCopy: true);
                            return true;
                        }
                        catch (Exception e)
                        {
                            LogException($"Fail to set file/folder in clipboard", e);
                            Context.API.ShowMsgError(Localize.plugin_explorer_fail_to_set_files());
                            return false;
                        }
                    },
                    IcoPath = icoPath,
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\uf12b")
                });

                if (record.Type is ResultType.File or ResultType.Folder)
                {
                    contextMenus.Add(new Result
                    {
                        Title = Localize.plugin_explorer_deletefilefolder(),
                        SubTitle = isFile ? Localize.plugin_explorer_deletefile_subtitle() : Localize.plugin_explorer_deletefolder_subtitle(),
                        HistoryAction = new HistoryActionDescriptor
                        {
                            Id = "explorer.delete",
                            Label = Localize.plugin_explorer_deletefilefolder(),
                            Kind = HistoryActionKind.Destructive,
                            ReplayMode = HistoryReplayMode.ShowQuery
                        },
                        Action = (context) =>
                        {
                            try
                            {
                                if (Context.API.ShowMsgBox(
                                        Localize.plugin_explorer_delete_to_recyclebin_confirm(record.FullPath),
                                        Localize.plugin_explorer_deletefilefolder(),
                                        MessageBoxButton.OKCancel,
                                        MessageBoxImage.Warning,
                                        MessageBoxResult.Cancel)
                                    != MessageBoxResult.OK)
                                    return false;

                                if (!_deleteToRecycleBin(record.FullPath, isFile))
                                    return false;

                                _ = Task.Run(() =>
                                {
                                    try
                                    {
                                        Context?.API?.ShowMsg(
                                            SafeLocalize(Localize.plugin_explorer_deletefilefoldersuccess, "Deleted successfully"),
                                            SafeLocalize(() => Localize.plugin_explorer_deletefilefoldersuccess_detail(record.FullPath), record.FullPath),
                                            Constants.ExplorerIconImageFullPath);
                                    }
                                    catch (Exception ex)
                                    {
                                        LogSafe($"Fail to show delete notification for {record.FullPath}", ex);
                                    }
                                });
                            }
                            catch (Exception e)
                            {
                                LogException($"Fail to delete {record.FullPath}", e);
                                Context.API.ShowMsgError(Localize.plugin_explorer_fail_to_delete(record.FullPath));
                                return false;
                            }

                            return true;
                        },
                        IcoPath = Constants.DeleteFileFolderImagePath,
                        Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue74d")
                    });

                    contextMenus.Add(new Result
                    {
                        Title = Localize.plugin_explorer_permanent_deletefilefolder(),
                        SubTitle = isFile ? Localize.plugin_explorer_permanent_deletefile_subtitle() : Localize.plugin_explorer_permanent_deletefolder_subtitle(),
                        HistoryAction = new HistoryActionDescriptor
                        {
                            Id = "explorer.permanent-delete",
                            Label = Localize.plugin_explorer_permanent_deletefilefolder(),
                            Kind = HistoryActionKind.Destructive,
                            ReplayMode = HistoryReplayMode.ShowQuery
                        },
                        Action = (context) =>
                        {
                            try
                            {
                                if (Context.API.ShowMsgBox(
                                        Localize.plugin_explorer_permanent_delete_confirm(record.FullPath),
                                        Localize.plugin_explorer_permanent_deletefilefolder(),
                                        MessageBoxButton.OKCancel,
                                        MessageBoxImage.Warning,
                                        MessageBoxResult.Cancel)
                                    != MessageBoxResult.OK)
                                    return false;

                                if (!_deletePermanently(record.FullPath, isFile))
                                    return false;

                                _ = Task.Run(() =>
                                {
                                    try
                                    {
                                        Context?.API?.ShowMsg(
                                            SafeLocalize(Localize.plugin_explorer_deletefilefoldersuccess, "Deleted successfully"),
                                            SafeLocalize(() => Localize.plugin_explorer_deletefilefoldersuccess_detail(record.FullPath), record.FullPath),
                                            Constants.ExplorerIconImageFullPath);
                                    }
                                    catch (Exception ex)
                                    {
                                        LogSafe($"Fail to show delete notification for {record.FullPath}", ex);
                                    }
                                });
                            }
                            catch (Exception e)
                            {
                                LogException($"Fail to permanently delete {record.FullPath}", e);
                                Context.API.ShowMsgError(Localize.plugin_explorer_fail_to_delete(record.FullPath));
                                return false;
                            }

                            return true;
                        },
                        IcoPath = Constants.DeleteFileFolderImagePath,
                        Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue74d")
                    });
                }

                if (record.Type is not ResultType.Volume)
                {
                    contextMenus.Add(new Result()
                    {
                        Title = Localize.plugin_explorer_show_contextmenu_title(),
                        IcoPath = Constants.ShowContextMenuImagePath,
                        Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue700"),
                        Action = _ =>
                        {
                            if (record.Type is ResultType.Volume)
                                return false;

                            ResultManager.ShowNativeContextMenu(record.FullPath, record.Type);

                            return false;
                        },
                    });
                }

                if (record.Type == ResultType.File && CanRunAsDifferentUser(record.FullPath))
                    contextMenus.Add(new Result
                    {
                        Title = Localize.plugin_explorer_runasdifferentuser(),
                        SubTitle = Localize.plugin_explorer_runasdifferentuser_subtitle(),
                        HistoryAction = new HistoryActionDescriptor
                        {
                            Id = "explorer.run-as-different-user",
                            Label = Localize.plugin_explorer_runasdifferentuser(),
                            Kind = HistoryActionKind.Execute,
                            ReplayMode = HistoryReplayMode.Execute
                        },
                        Action = (context) =>
                        {
                            _ = Task.Run(() =>
                            {
                                try
                                {
                                    using var process = ShellCommand.RunAsDifferentUser(record.FullPath.SetProcessStartInfo());
                                }
                                catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                                {
                                    // ERROR_CANCELLED: the user dismissed the credential prompt.
                                }
                                catch (FileNotFoundException e)
                                {
                                    ShowMsgErrorSafe(
                                        SafeLocalize(Localize.plugin_explorer_plugin_name, "Explorer"),
                                        SafeLocalize(() => Localize.plugin_explorer_file_not_found(e.Message), e.Message));
                                    LogSafe($"Fail to run {record.FullPath} as different user", e);
                                }
                                catch (Exception e)
                                {
                                    ShowMsgErrorSafe(
                                        SafeLocalize(() => Localize.plugin_explorer_fail_to_open(record.FullPath), $"Failed to open {record.FullPath}"));
                                    LogSafe($"Fail to run {record.FullPath} as different user", e);
                                }
                            });

                            return true;
                        },
                        IcoPath = Constants.DifferentUserIconImagePath,
                        Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue748"),
                    });

                if (record.Type is ResultType.File or ResultType.Folder && Settings.ShowInlinedWindowsContextMenu)
                {
                    var includedItems = Settings
                        .WindowsContextMenuIncludedItems
                        .Replace("\r", "")
                        .Split("\n")
                        .Where(v => !string.IsNullOrWhiteSpace(v))
                        .ToArray();
                    var excludedItems = Settings
                        .WindowsContextMenuExcludedItems
                        .Replace("\r", "")
                        .Split("\n")
                        .Where(v => !string.IsNullOrWhiteSpace(v))
                        .ToArray();
                    try
                    {
                        var menuItems = ShellContextMenuDisplayHelper
                            .GetContextMenuWithIcons(record.FullPath)
                            .Where(contextMenuItem =>
                                (includedItems.Length == 0 || includedItems.Any(filter =>
                                    contextMenuItem.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                )) &&
                                (excludedItems.Length == 0 || !excludedItems.Any(filter =>
                                    contextMenuItem.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                ))
                            )
                            // The plugin provides its own stable "Run as administrator" entry, so hide the shell's
                            // position-id based one to avoid duplicate menu items with inconsistent behaviour.
                            .Where(contextMenuItem => !ShellContextMenuDisplayHelper.IsRunAsAdministratorVerb(contextMenuItem.Verb));
                        foreach (var menuItem in menuItems)
                        {
                            contextMenus.Add(new Result
                            {
                                Title = menuItem.Label,
                                Icon = () => menuItem.Icon,
                                Score = InlinedNativeContextMenuScore,
                                HistoryAction = new HistoryActionDescriptor
                                {
                                    Id = $"explorer.native-context-menu:{(string.IsNullOrWhiteSpace(menuItem.Verb) ? menuItem.Label : menuItem.Verb)}",
                                    Label = menuItem.Label,
                                    Kind = HistoryActionKind.Execute,
                                    ReplayMode = HistoryReplayMode.ShowQuery
                                },
                                Action = context =>
                                {
                                    var fullPath = record.FullPath;
                                    var commandId = menuItem.CommandId;
                                    var verb = menuItem.Verb;
                                    var label = menuItem.Label;
                                    _ = StartSTATaskAsync(() =>
                                    {
                                        try
                                        {
                                            ShellContextMenuDisplayHelper.ExecuteContextMenuItem(fullPath, commandId, verb);
                                        }
                                        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                                        {
                                            // ERROR_CANCELLED: the user dismissed the UAC prompt.
                                        }
                                        catch (Exception e)
                                        {
                                            ShowMsgErrorSafe(
                                                SafeLocalize(() => Localize.plugin_explorer_fail_to_open(fullPath), $"Failed to open {fullPath}"));
                                            LogSafe($"Fail to execute context menu item '{label}' for {fullPath}", e);
                                        }
                                    });
                                    return true;
                                }
                            });
                        }
                    }
                    catch (Exception e)
                    {
                        LogException($"Fail to load Windows context menu for {record.FullPath}", e);
                    }
                }
            }

            return contextMenus;
        }

        private Result CreateRunAsAdministratorResult(SearchResult record)
        {
            return new Result
            {
                Title = Localize.plugin_explorer_runasadministrator(),
                SubTitle = Localize.plugin_explorer_runasadministrator_subtitle(),
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.run-as-administrator",
                    Label = Localize.plugin_explorer_runasadministrator(),
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = context =>
                {
                    var info = new ProcessStartInfo
                    {
                        FileName = record.FullPath,
                        UseShellExecute = true,
                        Verb = "runas"
                    };

                    // A shortcut keeps its own start directory. Setting WorkingDirectory would
                    // replace that with the folder that contains the .lnk.
                    if (!record.FullPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                        info.WorkingDirectory = Path.GetDirectoryName(record.FullPath);

                    _ = Task.Run(() =>
                    {
                        try
                        {
                            _startProcess(info);
                        }
                        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                        {
                            // ERROR_CANCELLED: the user dismissed the UAC prompt, so there is nothing to report.
                        }
                        catch (Exception e)
                        {
                            ShowMsgErrorSafe(
                                SafeLocalize(() => Localize.plugin_explorer_fail_to_run_as_administrator(record.FullPath), $"Failed to run {record.FullPath} as administrator"));
                            LogSafe($"Fail to run {record.FullPath} as administrator", e);
                        }
                    });

                    return true;
                },
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue7ef"),
            };
        }

        private Result CreateOpenContainingFolderResult(SearchResult record)
        {
            return new Result
            {
                Title = Localize.plugin_explorer_opencontainingfolder(),
                SubTitle = Localize.plugin_explorer_opencontainingfolder_subtitle(),
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.open-containing-folder",
                    Label = Localize.plugin_explorer_opencontainingfolder(),
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = _ =>
                {
                    try
                    {
                        Context.API.OpenDirectory(Path.GetDirectoryName(record.FullPath) ?? record.FullPath, record.FullPath);
                    }
                    catch (Exception e)
                    {
                        LogException($"Fail to open file at {record.FullPath}", e);
                        Context.API.ShowMsgError(Localize.plugin_explorer_fail_to_open(record.FullPath));
                        return false;
                    }

                    return true;
                },
                IcoPath = Constants.FolderImagePath,
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue838")
            };
        }

        private Result CreateOpenWithEditorResult(SearchResult record, string editorPath)
        {
            var name = $"{Localize.plugin_explorer_openwitheditor()} {Path.GetFileNameWithoutExtension(editorPath)}";

            return new Result
            {
                Title = name,
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.open-with-editor",
                    Label = name,
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = context =>
                {
                    var fullPath = record.FullPath;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            _startProcess(new ProcessStartInfo()
                            {
                                FileName = editorPath,
                                ArgumentList = { fullPath }
                            });
                        }
                        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                        {
                            // ERROR_CANCELLED: the user dismissed the UAC prompt.
                        }
                        catch (Exception e)
                        {
                            var message = SafeLocalize(
                                () => Localize.plugin_explorer_openwitheditor_error(fullPath, Path.GetFileNameWithoutExtension(editorPath), editorPath),
                                $"Failed to open {fullPath} with {editorPath}");
                            ShowMsgErrorSafe(message);
                            LogSafe(message, e);
                        }
                    });
                    return true;
                },
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue70f"),
                IcoPath = Constants.FileImagePath
            };
        }

        private Result CreateOpenWithShellResult(SearchResult record)
        {
            string shellPath = Settings.ShellPath;

            var name = $"{Localize.plugin_explorer_openwithshell()} {Path.GetFileNameWithoutExtension(shellPath)}";

            return new Result
            {
                Title = name,
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.open-with-shell",
                    Label = name,
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = context =>
                {
                    var fullPath = record.FullPath;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            _startProcess(new ProcessStartInfo()
                            {
                                FileName = shellPath, WorkingDirectory = fullPath
                            });
                        }
                        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                        {
                            // ERROR_CANCELLED: the user dismissed the UAC prompt.
                        }
                        catch (Exception e)
                        {
                            var message = SafeLocalize(
                                () => Localize.plugin_explorer_openwithshell_error(fullPath, Path.GetFileNameWithoutExtension(shellPath), shellPath),
                                $"Failed to open {fullPath} with {shellPath}");
                            ShowMsgErrorSafe(message);
                            LogSafe(message, e);
                        }
                    });
                    return true;
                },
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue756"),
                IcoPath = Constants.FolderImagePath
            };
        }

        private Result CreateAddToIndexSearchExclusionListResult(SearchResult record)
        {
            return new Result
            {
                Title = Localize.plugin_explorer_excludefromindexsearch(),
                SubTitle = Localize.plugin_explorer_path()+ " " + record.FullPath,
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.exclude-from-index",
                    Label = Localize.plugin_explorer_excludefromindexsearch(),
                    Kind = HistoryActionKind.Destructive,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = c_ =>
                {
                    if (!Settings.IndexSearchExcludedSubdirectoryPaths.Any(x => string.Equals(x.Path, record.FullPath, StringComparison.OrdinalIgnoreCase)))
                        Settings.IndexSearchExcludedSubdirectoryPaths.Add(new AccessLink
                        {
                            Path = record.FullPath
                        });

                    _ = Task.Run(() =>
                    {
                        try
                        {
                            Context?.API?.ShowMsg(
                                SafeLocalize(Localize.plugin_explorer_excludedfromindexsearch_msg, "Excluded from index search"),
                                $"{SafeLocalize(Localize.plugin_explorer_path, "Path:")} {record.FullPath}",
                                Constants.ExplorerIconImageFullPath);

                            // so the new path can be persisted to storage and not wait till next ViewModel save.
                            Context?.API?.SaveAppAllSettings();
                        }
                        catch (Exception e)
                        {
                            LogSafe($"Fail to save excluded index path {record.FullPath}", e);
                        }
                    });

                    return false;
                },
                IcoPath = Constants.ExcludeFromIndexImagePath,
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\uf140"),
            };
        }

        private Result CreateOpenWindowsIndexingOptions()
        {
            return new Result
            {
                Title = Localize.plugin_explorer_openindexingoptions(),
                SubTitle = Localize.plugin_explorer_openindexingoptions_subtitle(),
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.open-indexing-options",
                    Label = Localize.plugin_explorer_openindexingoptions(),
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = context =>
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var psi = new ProcessStartInfo
                            {
                                FileName = "control.exe",
                                UseShellExecute = true,
                                Arguments = "srchadmin.dll"
                            };

                            _startProcess(psi);
                        }
                        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                        {
                            // ERROR_CANCELLED: the user dismissed the UAC prompt.
                        }
                        catch (Exception e)
                        {
                            var message = SafeLocalize(
                                Localize.plugin_explorer_openindexingoptions_errormsg,
                                "Failed to open Windows Indexing Options");
                            ShowMsgErrorSafe(message);
                            LogSafe(message, e);
                        }
                    });
                    return true;
                },
                IcoPath = Constants.IndexingOptionsIconImagePath,
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue773"),
            };
        }

        private Result CreateOpenResult(SearchResult record)
        {
            return new Result
            {
                Title = Localize.plugin_explorer_open(),
                SubTitle = Localize.plugin_explorer_open_subtitle(),
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.open",
                    Label = Localize.plugin_explorer_open(),
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = _ =>
                {
                    try
                    {
                        var directory = Path.GetDirectoryName(record.FullPath) ?? string.Empty;
                        ResultManager.OpenFile(record.FullPath, Settings.UseLocationAsWorkingDir ? directory : string.Empty);
                        return true;
                    }
                    catch (Exception e)
                    {
                        LogException($"Fail to open {record.FullPath}", e);
                        Context.API.ShowMsgError(Localize.plugin_explorer_fail_to_open(record.FullPath));
                        return false;
                    }
                },
                IcoPath = Constants.FileImagePath,
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue8e5"),
            };
        }

        private Result CreateOpenWithMenu(SearchResult record)
        {
            return new Result
            {
                Title = Localize.plugin_explorer_openwith(),
                SubTitle = Localize.plugin_explorer_openwith_subtitle(),
                HistoryAction = new HistoryActionDescriptor
                {
                    Id = "explorer.open-with",
                    Label = Localize.plugin_explorer_openwith(),
                    Kind = HistoryActionKind.Execute,
                    ReplayMode = HistoryReplayMode.Execute
                },
                Action = context =>
                {
                    var fullPath = record.FullPath;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            using var process = Process.Start("rundll32.exe", $"{Path.Combine(Environment.SystemDirectory, "shell32.dll")},OpenAs_RunDLL \"{fullPath}\"");
                        }
                        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                        {
                            // ERROR_CANCELLED: the user dismissed the UAC prompt.
                        }
                        catch (Exception e)
                        {
                            ShowMsgErrorSafe(
                                SafeLocalize(() => Localize.plugin_explorer_fail_to_open(fullPath), $"Failed to open {fullPath}"));
                            LogSafe($"Fail to open {fullPath} with OpenAs_RunDLL", e);
                        }
                    });
                    return true;
                },
                IcoPath = Constants.ShowContextMenuImagePath,
                Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue7ac"),
            };
        }

        internal static bool DefaultDeleteToRecycleBin(string path, bool isFile)
        {
            if (isFile)
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            else
                FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            return true;
        }

        internal static bool DefaultDeletePermanently(string path, bool isFile)
        {
            if (isFile)
                File.Delete(path);
            else
                Directory.Delete(path, true);
            return true;
        }

        internal static bool StartAndDisposeProcess(ProcessStartInfo startInfo)
        {
            return StartAndDisposeProcess(startInfo, static psi => Process.Start(psi));
        }

        internal static bool StartAndDisposeProcess(ProcessStartInfo startInfo, Func<ProcessStartInfo, Process> processStarter)
        {
            ArgumentNullException.ThrowIfNull(startInfo);
            ArgumentNullException.ThrowIfNull(processStarter);

            using var process = processStarter(startInfo);
            return process != null;
        }

        [DllImport("ole32.dll")]
        private static extern int OleInitialize(IntPtr pvReserved);

        [DllImport("ole32.dll")]
        private static extern void OleUninitialize();

        private Task StartSTATaskAsync(Action action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var oleHr = OleInitialize(IntPtr.Zero);
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception e)
                {
                    LogSafe("Fail to execute background STA action", e);
                    tcs.TrySetException(e);
                }
                finally
                {
                    if (oleHr >= 0)
                    {
                        OleUninitialize();
                    }
                }
            })
            {
                IsBackground = true,
                Name = "Flow.Launcher.ExplorerContextMenuSTA",
                Priority = ThreadPriority.Normal
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            // Observe faults on the returned task so fire-and-forget STA execution never triggers UnobservedTaskException.
            _ = tcs.Task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return tcs.Task;
        }

        private static string SafeLocalize(Func<string> localize, string fallback)
        {
            try
            {
                return (Main.Context?.API != null ? localize() : null) ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }

        private void ShowMsgErrorSafe(string title, string subTitle = "")
        {
            try
            {
                Context?.API?.ShowMsgError(title, subTitle);
            }
            catch (Exception ex)
            {
                LogSafe($"Fail to display error notification '{title}'", ex);
            }
        }

        private void LogSafe(string message, Exception e)
        {
            try
            {
                Context?.API?.LogError(ClassName, $"{message}: {e}");
            }
            catch
            {
                // Ignore logging errors in background handlers.
            }
        }

        private void LogException(string message, Exception e)
        {
            Context.API.LogException(ClassName, message, e);
        }

        private static bool CanRunAsDifferentUser(string path)
        {
            return Path.GetExtension(path) switch
            {
                ".exe" or ".bat" or ".msi" => true,
                _ => false,
            };
        }

        private static bool CanRunAsAdministrator(string path)
        {
            var extension = Path.GetExtension(path);

            // These are the types whose Explorer menu contains "Run as administrator".
            // .lnk elevates the shortcut target. .msc and .cpl use their own runas commands.
            return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".msc", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".cpl", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
        }
    }
}
