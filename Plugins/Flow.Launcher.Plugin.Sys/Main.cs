using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Shutdown;
using Application = System.Windows.Application;
using Control = System.Windows.Controls.Control;

namespace Flow.Launcher.Plugin.Sys
{
    public class Main : IPlugin, ISettingProvider, IPluginI18n
    {
        private static readonly string ClassName = nameof(Main);

        private readonly Dictionary<string, string> KeywordTitleMappings = new()
        {
            {"Shutdown", "flowlauncher_plugin_sys_shutdown_computer_cmd"},
            {"Restart", "flowlauncher_plugin_sys_restart_computer_cmd"},
            {"Restart With Advanced Boot Options", "flowlauncher_plugin_sys_restart_advanced_cmd"},
            {"Log Off/Sign Out", "flowlauncher_plugin_sys_log_off_cmd"},
            {"Lock", "flowlauncher_plugin_sys_lock_cmd"},
            {"Sleep", "flowlauncher_plugin_sys_sleep_cmd"},
            {"Hibernate", "flowlauncher_plugin_sys_hibernate_cmd"},
            {"Index Option", "flowlauncher_plugin_sys_indexoption_cmd"},
            {"Empty Recycle Bin", "flowlauncher_plugin_sys_emptyrecyclebin_cmd"},
            {"Open Recycle Bin", "flowlauncher_plugin_sys_openrecyclebin_cmd"},
            {"Exit", "flowlauncher_plugin_sys_exit_cmd"},
            {"Save Settings", "flowlauncher_plugin_sys_save_all_settings_cmd"},
            {"Restart Flow Launcher", "flowlauncher_plugin_sys_restart_cmd"},
            {"Settings", "flowlauncher_plugin_sys_setting_cmd"},
            {"Reload Plugin Data", "flowlauncher_plugin_sys_reload_plugin_data_cmd"},
            {"Check For Update", "flowlauncher_plugin_sys_check_for_update_cmd"},
            {"Open Log Location", "flowlauncher_plugin_sys_open_log_location_cmd"},
            {"Flow Launcher Tips", "flowlauncher_plugin_sys_open_docs_tips_cmd"},
            {"Flow Launcher UserData Folder", "flowlauncher_plugin_sys_open_userdata_location_cmd"},
            {"Toggle Game Mode", "flowlauncher_plugin_sys_toggle_game_mode_cmd"},
            {"Set Flow Launcher Theme", "flowlauncher_plugin_sys_theme_selector_cmd"}
        };
        private readonly Dictionary<string, string> KeywordDescriptionMappings = [];

        // SHTDN_REASON_MAJOR_OTHER indicates a generic shutdown reason that isn't categorized under hardware failure,
        // software updates, or other predefined reasons.
        // SHTDN_REASON_FLAG_PLANNED marks the shutdown as planned rather than an unexpected shutdown or failure
        private const SHUTDOWN_REASON REASON = SHUTDOWN_REASON.SHTDN_REASON_MAJOR_OTHER |
            SHUTDOWN_REASON.SHTDN_REASON_FLAG_PLANNED;

        private const string Documentation = "https://flowlauncher.com/docs/#/usage-tips";

        private const uint WmSysCommand = 0x0112;
        private const int ScMonitorPower = 0xF170;
        private static readonly IntPtr HwndBroadcast = new(0xFFFF);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SendNotifyMessage(
            IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("ole32.dll")]
        private static extern int OleInitialize(IntPtr pvReserved);

        [DllImport("ole32.dll")]
        private static extern void OleUninitialize();

        private static Task StartSTATaskAsync(Action action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var oleInitHr = OleInitialize(IntPtr.Zero);
                try
                {
                    action();
                    tcs.SetResult();
                }
                catch (Exception e)
                {
                    tcs.SetException(e);
                }
                finally
                {
                    if (oleInitHr >= 0)
                    {
                        OleUninitialize();
                    }
                }
            })
            {
                IsBackground = true,
                Name = "Flow.Launcher.SysEmptyRecycleBinSTA"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }

        private sealed class CommandTemplate
        {
            public string Key { get; init; }
            public GlyphInfo Glyph { get; init; }
            public string IcoPath { get; init; }
            public string HistoryActionId { get; init; }
            public Func<string> HistoryLabelGetter { get; init; }
            public HistoryActionKind HistoryKind { get; init; }
            public HistoryReplayMode HistoryReplay { get; init; }
            public string CopyText { get; init; }
            public string AutoCompleteText { get; init; }
            public Func<Query, ActionContext, bool> Action { get; init; }
            public string CachedHistoryLabel { get; set; }
        }

        internal static PluginInitContext Context { get; private set; }
        private Settings _settings;
        private SettingsViewModel _viewModel;
        private CommandTemplate[] _commandTemplates;
        private readonly Dictionary<string, Command> _commandLookup = new(StringComparer.Ordinal);

        public Control CreateSettingPanel()
        {
            UpdateLocalizedNameDescription(false);
            return new SysSettings(_viewModel);
        }

        public List<Result> Query(Query query)
        {
            if (query.Search.StartsWith(ThemeSelector.Keyword))
            {
                return ThemeSelector.Query(query);
            }

            var templates = _commandTemplates ??= BuildCommandTemplates();
            var isEmptyQuery = string.IsNullOrWhiteSpace(query.Search);
            var results = new List<Result>(isEmptyQuery ? templates.Length : 4);

            for (var i = 0; i < templates.Length; i++)
            {
                var template = templates[i];
                var command = GetOrCreateCommand(template.Key);

                int finalScore = 0;
                List<int> titleHighlightData = null;

                if (!isEmptyQuery)
                {
                    // Match from localized title & localized subtitle & keyword BEFORE constructing Result
                    var titleMatch = Context.API.FuzzySearch(query.Search, command.Name);
                    var subTitleMatch = Context.API.FuzzySearch(query.Search, command.Description);
                    var keywordMatch = Context.API.FuzzySearch(query.Search, command.Keyword ?? string.Empty);

                    var score = Math.Max(titleMatch.Score, subTitleMatch.Score);
                    finalScore = Math.Max(score, keywordMatch.Score);
                    if (finalScore <= 0)
                        continue;

                    if (finalScore == titleMatch.Score)
                    {
                        titleHighlightData = titleMatch.MatchData;
                    }
                }

                template.CachedHistoryLabel ??= template.HistoryLabelGetter();
                results.Add(new Result
                {
                    Title = command.Name,
                    SubTitle = command.Description,
                    Glyph = template.Glyph,
                    IcoPath = template.IcoPath,
                    CopyText = template.CopyText,
                    AutoCompleteText = template.AutoCompleteText,
                    Score = finalScore,
                    TitleHighlightData = titleHighlightData,
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = template.HistoryActionId,
                        Label = template.CachedHistoryLabel,
                        Kind = template.HistoryKind,
                        ReplayMode = template.HistoryReplay
                    },
                    Action = c => template.Action(query, c)
                });
            }

            return results;
        }

        private Command GetOrCreateCommand(string key)
        {
            if (!_commandLookup.TryGetValue(key, out var command))
            {
                command = _settings.Commands.FirstOrDefault(x => x.Key == key);
                if (command is null)
                {
                    command = new Command
                    {
                        Key = key,
                        Keyword = key,
                        Name = GetTitle(key),
                        Description = GetDescription(key)
                    };
                    _settings.Commands.Add(command);
                }
                _commandLookup[key] = command;
            }

            if (string.IsNullOrEmpty(command.Name) || string.IsNullOrEmpty(command.Description))
            {
                command.Name = GetTitle(command.Key);
                command.Description = GetDescription(command.Key);
            }

            return command;
        }

        private string GetTitle(string key)
        {
            if (!KeywordTitleMappings.TryGetValue(key, out var translationKey))
            {
                Context.API.LogError(ClassName, $"Title not found for: {key}");
                return "Title Not Found";
            }

            return Context.API.GetTranslation(translationKey);
        }

        private string GetDescription(string key)
        {
            if (!KeywordDescriptionMappings.TryGetValue(key, out var translationKey))
            {
                Context.API.LogError(ClassName, $"Description not found for: {key}");
                return "Description Not Found";
            }

            return Context.API.GetTranslation(translationKey);
        }

        public void Init(PluginInitContext context)
        {
            Context = context;
            _settings = context.API.LoadSettingJsonStorage<Settings>();
            _viewModel = new SettingsViewModel(_settings);
            foreach (string key in KeywordTitleMappings.Keys)
            {
                // Remove _cmd in the last of the strings
                KeywordDescriptionMappings[key] = KeywordTitleMappings[key][..^4];
            }
            _commandLookup.Clear();
            foreach (var c in _settings.Commands)
            {
                _commandLookup[c.Key] = c;
            }
            _commandTemplates = BuildCommandTemplates();
        }

        private void UpdateLocalizedNameDescription(bool force)
        {
            if (_settings.Commands.Count > 0 && (string.IsNullOrEmpty(_settings.Commands[0].Name) || force))
            {
                foreach (var c in _settings.Commands)
                {
                    c.Name = GetTitle(c.Key);
                    c.Description = GetDescription(c.Key);
                }
            }
            if (force && _commandTemplates != null)
            {
                foreach (var t in _commandTemplates)
                {
                    t.CachedHistoryLabel = null;
                }
            }
        }

        private static bool EnableShutdownPrivilege() => EnableShutdownPrivilege(out _);

        /// <param name="previousState">What to pass to <see cref="RestorePrivileges"/> to undo the change.</param>
        private static unsafe bool EnableShutdownPrivilege(out TOKEN_PRIVILEGES previousState)
        {
            previousState = default;
            try
            {
                var tokenOpened = PInvoke.OpenProcessToken(Process.GetCurrentProcess().SafeHandle, TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES | TOKEN_ACCESS_MASK.TOKEN_QUERY, out var tokenHandle);
                using var token = tokenHandle;
                if (!tokenOpened)
                {
                    return false;
                }

                Marshal.SetLastPInvokeError(0);
                if (!PInvoke.LookupPrivilegeValue(null, PInvoke.SE_SHUTDOWN_NAME, out var luid))
                {
                    return false;
                }

                var privileges = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Privileges = new() { e0 = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED } }
                };

                Span<byte> previous = stackalloc byte[sizeof(TOKEN_PRIVILEGES)];
                Marshal.SetLastPInvokeError(0);
                if (!PInvoke.AdjustTokenPrivileges(token, false, &privileges, previous, out var _))
                {
                    return false;
                }

                if (Marshal.GetLastPInvokeError() != (int)WIN32_ERROR.NO_ERROR)
                {
                    return false;
                }

                previousState = MemoryMarshal.Read<TOKEN_PRIVILEGES>(previous);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Puts back the privileges <see cref="EnableShutdownPrivilege(out TOKEN_PRIVILEGES)"/> changed.
        /// An empty state (the privilege was already enabled) changes nothing.
        /// </summary>
        private static unsafe void RestorePrivileges(TOKEN_PRIVILEGES previousState)
        {
            if (previousState.PrivilegeCount == 0)
            {
                return;
            }

            try
            {
                var tokenOpened = PInvoke.OpenProcessToken(Process.GetCurrentProcess().SafeHandle, TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES | TOKEN_ACCESS_MASK.TOKEN_QUERY, out var tokenHandle);
                using var token = tokenHandle;
                if (!tokenOpened)
                {
                    Context.API.LogWarn(ClassName, "Failed to reopen the process token while restoring the shutdown privilege");
                    return;
                }

                Marshal.SetLastPInvokeError((int)WIN32_ERROR.NO_ERROR);
                if (!PInvoke.AdjustTokenPrivileges(token, false, &previousState, null, out var _) ||
                    Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_NOT_ALL_ASSIGNED)
                {
                    Context.API.LogWarn(ClassName, "Failed to restore the shutdown privilege");
                }
            }
            catch (Exception)
            {
                Context.API.LogWarn(ClassName, "Failed to restore the shutdown privilege");
            }
        }

        private static void Suspend(bool hibernate)
        {
            if (!hibernate)
            {
                if (!PInvoke.GetPwrCapabilities(out var capabilities))
                {
                    Context.API.LogWarn(ClassName, $"Failed to read system power capabilities: {Marshal.GetLastPInvokeError()}");
                    ShowSuspendFailed();
                    return;
                }

                if (capabilities.AoAc)
                {
                    // On S0 systems SetSuspendState may hibernate instead of entering Modern Standby.
                    // Turning off the display can start a Modern Standby session, but Windows controls
                    // whether and when the system reaches the low-power sleep phase.
                    // SendNotifyMessage does not wait for other windows to process the broadcast.
                    Marshal.SetLastPInvokeError(0);
                    if (SendNotifyMessage(HwndBroadcast, WmSysCommand, new IntPtr(ScMonitorPower),
                        new IntPtr(2)))
                    {
                        return;
                    }

                    Context.API.LogWarn(ClassName, $"Failed to request display off for Modern Standby: {Marshal.GetLastPInvokeError()}");
                    ShowSuspendFailed();
                    return;
                }
            }

            // SetSuspendState requires the SE_SHUTDOWN_NAME privilege. Flow keeps running
            // afterwards, so the privilege is disabled again once the call returns.
            if (!EnableShutdownPrivilege(out var previousState))
            {
                Context.API.LogWarn(ClassName, "Failed to enable the shutdown privilege");
            }
            else
            {
                bool suspended;
                try
                {
                    suspended = PInvoke.SetSuspendState(hibernate, false, false);
                }
                finally
                {
                    RestorePrivileges(previousState);
                }

                if (suspended)
                {
                    return;
                }
            }

            ShowSuspendFailed();
        }

        private static void ShowSuspendFailed()
        {
            Context.API.ShowMsgBox(
                Localize.flowlauncher_plugin_sys_dlgtext_suspend_failed(),
                Localize.flowlauncher_plugin_sys_dlgtitle_error(),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }

        internal static Func<string, string, Process> ProcessStarter { get; set; } = DefaultStartProcess;

        private static Process DefaultStartProcess(string fileName, string arguments)
        {
            if (string.IsNullOrEmpty(arguments))
            {
                return Process.Start(fileName);
            }

            return Process.Start(fileName, arguments);
        }

        private static string SafeLocalize(Func<string> localize, string fallback)
        {
            try
            {
                return (Context?.API != null ? localize() : null) ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }

        private static void ShowMsgErrorSafe(string title, string subTitle = "")
        {
            try
            {
                Context?.API?.ShowMsgError(title, subTitle);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"Failed to display error notification '{title}': {subTitle}", ex);
            }
        }

        private static void LogErrorSafe(string message, Exception ex = null)
        {
            try
            {
                var detail = ex is null ? message : $"{message}: {ex}";
                Context?.API?.LogError(ClassName, detail);
            }
            catch
            {
                // Ignore logging failures in fire-and-forget background tasks.
            }
        }

        private static bool TryStartProcess(string fileName, string arguments = null)
        {
            var starter = ProcessStarter;
            _ = Task.Run(() =>
            {
                try
                {
                    using var _ = starter(fileName, arguments);
                }
                catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                {
                    // ERROR_CANCELLED: the user dismissed the UAC prompt.
                }
                catch (Exception e)
                {
                    ShowMsgErrorSafe(
                        SafeLocalize(Localize.flowlauncher_plugin_sys_dlgtitle_error, "Error"),
                        e.Message);
                    LogErrorSafe($"Failed to start process: {fileName} {arguments}. {e}");
                }
            });
            return true;
        }

        private static bool ExecuteExitWindows(EXIT_WINDOWS_FLAGS flags, string shutdownFallbackArgs, bool requirePrivilege)
        {
            var canCallExitWindows = !requirePrivilege || EnableShutdownPrivilege();
            if (canCallExitWindows)
            {
                Marshal.SetLastPInvokeError(0);
                if (PInvoke.ExitWindowsEx(flags, REASON))
                {
                    return true;
                }

                Context.API.LogWarn(ClassName, $"ExitWindowsEx({flags}) failed with error {Marshal.GetLastPInvokeError()}, falling back to shutdown.exe");
            }

            return TryStartProcess("shutdown", shutdownFallbackArgs);
        }

        private CommandTemplate[] BuildCommandTemplates()
        {
            const string recycleBinFolder = "shell:RecycleBinFolder";
            var logDirectory = Context.API.GetLogDirectory();
            var dataDirectory = Context.API.GetDataDirectory();
            return
            [
                new CommandTemplate
                {
                    Key = "Shutdown",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe7e8"),
                    IcoPath = "Images\\shutdown.png",
                    HistoryActionId = "sys.shutdown",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_shutdown_computer_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        var result = _settings.SkipPowerActionConfirmation
                            ? MessageBoxResult.Yes
                            : Context.API.ShowMsgBox(
                                Localize.flowlauncher_plugin_sys_dlgtext_shutdown_computer(),
                                Localize.flowlauncher_plugin_sys_shutdown_computer(),
                                MessageBoxButton.YesNo, MessageBoxImage.Warning);

                        if (result == MessageBoxResult.Yes)
                        {
                            Context.API.SaveAppAllSettings();
                            return ExecuteExitWindows(
                                EXIT_WINDOWS_FLAGS.EWX_SHUTDOWN | EXIT_WINDOWS_FLAGS.EWX_POWEROFF,
                                "/s /t 0",
                                requirePrivilege: true);
                        }
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Restart",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe777"),
                    IcoPath = "Images\\restart.png",
                    HistoryActionId = "sys.restart",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_restart_computer_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        var result = _settings.SkipPowerActionConfirmation
                            ? MessageBoxResult.Yes
                            : Context.API.ShowMsgBox(
                                Localize.flowlauncher_plugin_sys_dlgtext_restart_computer(),
                                Localize.flowlauncher_plugin_sys_restart_computer(),
                                MessageBoxButton.YesNo, MessageBoxImage.Warning);

                        if (result == MessageBoxResult.Yes)
                        {
                            Context.API.SaveAppAllSettings();
                            return ExecuteExitWindows(
                                EXIT_WINDOWS_FLAGS.EWX_REBOOT,
                                "/r /t 0",
                                requirePrivilege: true);
                        }
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Restart With Advanced Boot Options",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xecc5"),
                    IcoPath = "Images\\restart_advanced.png",
                    HistoryActionId = "sys.restart-advanced",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_restart_advanced_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        var result = _settings.SkipPowerActionConfirmation
                            ? MessageBoxResult.Yes
                            : Context.API.ShowMsgBox(
                                Localize.flowlauncher_plugin_sys_dlgtext_restart_computer_advanced(),
                                Localize.flowlauncher_plugin_sys_restart_computer(),
                                MessageBoxButton.YesNo, MessageBoxImage.Warning);

                        if (result == MessageBoxResult.Yes)
                        {
                            // Save settings before advanced restart to avoid data loss
                            Context.API.SaveAppAllSettings();

                            return ExecuteExitWindows(
                                EXIT_WINDOWS_FLAGS.EWX_REBOOT | EXIT_WINDOWS_FLAGS.EWX_BOOTOPTIONS,
                                "/r /o /t 0",
                                requirePrivilege: true);
                        }
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Log Off/Sign Out",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe77b"),
                    IcoPath = "Images\\logoff.png",
                    HistoryActionId = "sys.logoff",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_log_off_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        var result = _settings.SkipPowerActionConfirmation
                            ? MessageBoxResult.Yes
                            : Context.API.ShowMsgBox(
                                Localize.flowlauncher_plugin_sys_dlgtext_logoff_computer(),
                                Localize.flowlauncher_plugin_sys_log_off(),
                                MessageBoxButton.YesNo, MessageBoxImage.Warning);

                        if (result == MessageBoxResult.Yes)
                        {
                            return ExecuteExitWindows(
                                EXIT_WINDOWS_FLAGS.EWX_LOGOFF,
                                "/l",
                                requirePrivilege: false);
                        }
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Lock",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe72e"),
                    IcoPath = "Images\\lock.png",
                    HistoryActionId = "sys.lock",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_lock_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        if (!PInvoke.LockWorkStation())
                        {
                            var error = Marshal.GetLastPInvokeError();
                            Context.API.LogError(ClassName, $"LockWorkStation failed with Win32 error {error}");
                            Context.API.ShowMsgError(Localize.flowlauncher_plugin_sys_dlgtitle_error());
                            return false;
                        }
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Sleep",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xec46"),
                    IcoPath = "Images\\sleep.png",
                    HistoryActionId = "sys.sleep",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_sleep_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        Suspend(hibernate: false);
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Hibernate",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe8be"),
                    IcoPath = "Images\\hibernate.png",
                    HistoryActionId = "sys.hibernate",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_hibernate_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        Suspend(hibernate: true);
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Index Option",
                    IcoPath = "Images\\indexoption.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe773"),
                    HistoryActionId = "sys.index-option",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_indexoption_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) => TryStartProcess("control.exe", "srchadmin.dll")
                },
                new CommandTemplate
                {
                    Key = "Empty Recycle Bin",
                    IcoPath = "Images\\recyclebin.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xea99"),
                    HistoryActionId = "sys.empty-recycle-bin",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_emptyrecyclebin_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        var task = StartSTATaskAsync(() =>
                        {
                            // http://www.pinvoke.net/default.aspx/shell32/SHEmptyRecycleBin.html
                            // FYI, couldn't find documentation for this but if the recycle bin is already empty, it will return -2147418113 (0x8000FFFF (E_UNEXPECTED))
                            // 0 for nothing
                            var result = PInvoke.SHEmptyRecycleBin(new(), string.Empty, 0);
                            if (result != HRESULT.S_OK && result != HRESULT.E_UNEXPECTED)
                            {
                                ShowMsgErrorSafe(
                                    SafeLocalize(Localize.flowlauncher_plugin_sys_dlgtitle_error, "Error"),
                                    SafeLocalize(
                                        () => Localize.flowlauncher_plugin_sys_dlgtext_empty_recycle_bin_failed(Environment.NewLine),
                                        "Failed to empty recycle bin"));
                            }
                        });

                        _ = task.ContinueWith(
                            t =>
                            {
                                var ex = t.Exception?.GetBaseException();
                                if (ex != null)
                                {
                                    ShowMsgErrorSafe(
                                        SafeLocalize(Localize.flowlauncher_plugin_sys_dlgtitle_error, "Error"),
                                        ex.Message);
                                    LogErrorSafe($"Failed to empty recycle bin: {ex}");
                                }
                            },
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);

                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Open Recycle Bin",
                    IcoPath = "Images\\openrecyclebin.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe74d"),
                    CopyText = recycleBinFolder,
                    HistoryActionId = "sys.open-recycle-bin",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_openrecyclebin_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) => TryStartProcess("explorer", recycleBinFolder)
                },
                new CommandTemplate
                {
                    Key = "Exit",
                    IcoPath = "Images\\app.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe89f"),
                    HistoryActionId = "sys.exit",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_exit_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        Context.API.HideMainWindow();
                        Application.Current.MainWindow.Close();
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Save Settings",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xea35"),
                    IcoPath = "Images\\app.png",
                    HistoryActionId = "sys.save-settings",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_save_all_settings_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        Context.API.SaveAppAllSettings();
                        Context.API.ShowMsg(Localize.flowlauncher_plugin_sys_dlgtitle_success(),
                            Localize.flowlauncher_plugin_sys_dlgtext_all_settings_saved());
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Restart Flow Launcher",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe72c"),
                    IcoPath = "Images\\app.png",
                    HistoryActionId = "sys.restart-flow",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_restart_cmd,
                    HistoryKind = HistoryActionKind.Destructive,
                    HistoryReplay = HistoryReplayMode.ShowQuery,
                    Action = (_, _) =>
                    {
                        Context.API.RestartApp();
                        return false;
                    }
                },
                new CommandTemplate
                {
                    Key = "Settings",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xf210"),
                    IcoPath = "Images\\app.png",
                    HistoryActionId = "sys.settings",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_setting_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        // Hide the window first then open setting dialog because main window can be topmost window which will still display on top of the setting dialog for a while
                        Context.API.HideMainWindow();
                        Context.API.OpenSettingDialog();
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Reload Plugin Data",
                    IcoPath = "Images\\app.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe72c"),
                    HistoryActionId = "sys.reload-plugin-data",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_reload_plugin_data_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        // Hide the window first then show msg after done because sometimes the reload could take a while, so not to make user think it's frozen. 
                        Context.API.HideMainWindow();
                        _ = Context.API.ReloadAllPluginData().ContinueWith(t =>
                        {
                            if (t.IsFaulted)
                            {
                                var ex = t.Exception?.GetBaseException();
                                LogErrorSafe($"Failed to reload plugin data: {ex}");
                                return;
                            }

                            try
                            {
                                Context?.API?.ShowMsg(
                                    SafeLocalize(Localize.flowlauncher_plugin_sys_dlgtitle_success, "Success"),
                                    SafeLocalize(Localize.flowlauncher_plugin_sys_dlgtext_all_applicableplugins_reloaded, "Reloaded plugin data"));
                            }
                            catch (Exception ex)
                            {
                                LogErrorSafe($"Failed to show reload plugin data notification: {ex}");
                            }
                        }, TaskScheduler.Current);
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Check For Update",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xede4"),
                    IcoPath = "Images\\checkupdate.png",
                    HistoryActionId = "sys.check-for-update",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_check_for_update_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        Context.API.HideMainWindow();
                        Context.API.CheckForNewUpdate();
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Open Log Location",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xf12b"),
                    IcoPath = "Images\\app.png",
                    CopyText = logDirectory,
                    AutoCompleteText = logDirectory,
                    HistoryActionId = "sys.open-log-location",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_open_log_location_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        Context.API.OpenDirectory(Context.API.GetLogDirectory());
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Flow Launcher Tips",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe897"),
                    IcoPath = "Images\\app.png",
                    CopyText = Documentation,
                    AutoCompleteText = Documentation,
                    HistoryActionId = "sys.tips",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_open_docs_tips_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        Context.API.OpenUrl(Documentation);
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Flow Launcher UserData Folder",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xf12b"),
                    IcoPath = "Images\\app.png",
                    CopyText = dataDirectory,
                    AutoCompleteText = dataDirectory,
                    HistoryActionId = "sys.open-userdata-folder",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_open_userdata_location_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        Context.API.OpenDirectory(Context.API.GetDataDirectory());
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Toggle Game Mode",
                    IcoPath = "Images\\app.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue7fc"),
                    HistoryActionId = "sys.toggle-game-mode",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_toggle_game_mode_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (_, _) =>
                    {
                        Context.API.ToggleGameMode();
                        return true;
                    }
                },
                new CommandTemplate
                {
                    Key = "Set Flow Launcher Theme",
                    IcoPath = "Images\\app.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\ue790"),
                    HistoryActionId = "sys.set-theme",
                    HistoryLabelGetter = Localize.flowlauncher_plugin_sys_theme_selector_cmd,
                    HistoryKind = HistoryActionKind.Execute,
                    HistoryReplay = HistoryReplayMode.Execute,
                    Action = (q, _) =>
                    {
                        if (string.IsNullOrEmpty(q.ActionKeyword))
                        {
                            Context.API.ChangeQuery($"{ThemeSelector.Keyword}{Plugin.Query.ActionKeywordSeparator}");
                        }
                        else
                        {
                            Context.API.ChangeQuery($"{q.ActionKeyword}{Plugin.Query.ActionKeywordSeparator}{ThemeSelector.Keyword}{Plugin.Query.ActionKeywordSeparator}");
                        }
                        return false;
                    }
                }
            ];
        }

        public string GetTranslatedPluginTitle()
        {
            return SafeLocalize(Localize.flowlauncher_plugin_sys_plugin_name, "System Commands");
        }

        public string GetTranslatedPluginDescription()
        {
            return SafeLocalize(Localize.flowlauncher_plugin_sys_plugin_description, "Provide system related commands");
        }

        public void OnCultureInfoChanged(CultureInfo _)
        {
            UpdateLocalizedNameDescription(true);
        }
    }
}
