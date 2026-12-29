using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.Plugin.Shell.Views;
using WindowsInput;
using WindowsInput.Native;
using Control = System.Windows.Controls.Control;
using Keys = System.Windows.Forms.Keys;

namespace Flow.Launcher.Plugin.Shell
{
    public class Main : IAsyncPlugin, ISettingProvider, IPluginI18n, IContextMenu, IDisposable
    {
        private static readonly string ClassName = nameof(Main);
        private static readonly TimeSpan FilesystemAutocompleteTimeout = TimeSpan.FromMilliseconds(250);
        private static readonly SemaphoreSlim AutocompleteProbeGate = new(2, 2);
        private const int MaxAutocompleteResults = 200;

        internal Func<string, HashSet<string>, CancellationToken, List<string>> AutocompleteCollector { get; set; } = CollectFilesystemAutocomplete;
        internal TimeSpan AutocompleteTimeout { get; set; } = FilesystemAutocompleteTimeout;
        internal Func<ProcessStartInfo, Process> DefaultProcessStarter { get; set; } = Process.Start;

        internal static PluginInitContext Context { get; private set; }

        private const string Image = "Images/shell.png";
        private static readonly string[] FallbackPathExtensions = [".exe", ".cmd", ".bat", ".com"];
        private bool _winRStroked;
        private readonly KeyboardSimulator _keyboardSimulator = new(new InputSimulator());
        private readonly Lock _keyboardHookSync = new();
        private bool _isKeyboardCallbackRegistered;
        private PluginInitContext _context;

        private Settings _settings;

        public Task InitAsync(PluginInitContext context)
        {
            Init(context);
            return Task.CompletedTask;
        }

        public async Task<List<Result>> QueryAsync(Query query, CancellationToken token)
        {
            var results = new List<Result>();
            var cmd = query.Search;
            if (string.IsNullOrEmpty(cmd))
            {
                return ResultsFromHistory();
            }

            var queryCmd = GetCurrentCmd(cmd);
            results.Add(queryCmd);
            var history = GetHistoryCmds(cmd, queryCmd);
            results.AddRange(history);

            if (IsIncompleteUncPrefix(cmd))
            {
                return results;
            }

            var seen = new HashSet<string>(results.Select(r => r.Title), StringComparer.OrdinalIgnoreCase);

            try
            {
                // Link caller token BEFORE acquiring the gate so ObjectDisposedException cannot leak a slot.
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(AutocompleteTimeout);
                var lookupToken = timeoutCts.Token;

                if (!AutocompleteProbeGate.Wait(0))
                {
                    return results;
                }

                var collector = AutocompleteCollector;
                var gateReleasedByTask = false;
                Task<List<string>> probeTask;
                try
                {
                    // Do not pass lookupToken into Task.Run so the finally block always releases AutocompleteProbeGate.
                    probeTask = Task.Run(() =>
                    {
                        try
                        {
                            lookupToken.ThrowIfCancellationRequested();
                            return collector(cmd, seen, lookupToken);
                        }
                        finally
                        {
                            AutocompleteProbeGate.Release();
                        }
                    });
                    gateReleasedByTask = true;
                }
                finally
                {
                    if (!gateReleasedByTask)
                    {
                        AutocompleteProbeGate.Release();
                    }
                }

                List<string> autocomplete;
                try
                {
                    autocomplete = await probeTask.WaitAsync(lookupToken).ConfigureAwait(false);
                }
                catch
                {
                    // Prevent unobserved task exceptions if a hung SMB probe faults after caller timeout.
                    if (!probeTask.IsCompleted)
                    {
                        _ = probeTask.ContinueWith(
                            static t => _ = t.Exception,
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                    }
                    throw;
                }

                foreach (var entry in autocomplete)
                {
                    results.Add(CreateCommandResult(entry));
                }
            }
            catch (OperationCanceledException)
            {
                // Keep immediate command & history results when cancelled or slow drive/UNC times out.
            }
            catch (Exception e)
            {
                Context?.API?.LogException(ClassName, $"Exception when query for <{query}>", e);
            }

            return results;
        }

        public List<Result> Query(Query query)
        {
            List<Result> results = [];
            string cmd = query.Search;
            if (string.IsNullOrEmpty(cmd))
            {
                return ResultsFromHistory();
            }
            else
            {
                var queryCmd = GetCurrentCmd(cmd);
                results.Add(queryCmd);
                var history = GetHistoryCmds(cmd, queryCmd);
                results.AddRange(history);

                if (IsIncompleteUncPrefix(cmd))
                {
                    return results;
                }

                try
                {
                    var seen = new HashSet<string>(results.Select(r => r.Title), StringComparer.OrdinalIgnoreCase);
                    var autocomplete = CollectFilesystemAutocomplete(cmd, seen, CancellationToken.None);
                    foreach (var entry in autocomplete)
                    {
                        results.Add(CreateCommandResult(entry));
                    }
                }
                catch (Exception e)
                {
                    Context?.API?.LogException(ClassName, $"Exception when query for <{query}>", e);
                }
                return results;
            }
        }

        internal static bool IsIncompleteUncPrefix(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            if (path is "\\" or "/" or "\\\\" or "//" or "\\/" or "/\\")
                return true;

            if (path.Length >= 2 && (path[0] is '\\' or '/') && (path[1] is '\\' or '/'))
            {
                // "\\server", "//server", "\\\server", or "\\server\" without a share name stalls SMB discovery.
                var remainder = path.AsSpan(2).Trim(['\\', '/']);
                return remainder.IsEmpty || remainder.IndexOfAny(['\\', '/']) < 0;
            }

            return false;
        }

        private Result CreateCommandResult(string command) => new()
        {
            Title = command,
            IcoPath = Image,
            RecordKey = command,
            HistoryAction = CreateHistoryAction(),
            Action = c =>
            {
                var runAsAdministrator =
                    c.SpecialKeyState.CtrlPressed &&
                    c.SpecialKeyState.ShiftPressed &&
                    !c.SpecialKeyState.AltPressed &&
                    !c.SpecialKeyState.WinPressed;

                return ExecuteCommand(DefaultProcessStarter ?? Process.Start, command, runAsAdministrator);
            },
            CopyText = command
        };

        private static List<string> CollectFilesystemAutocomplete(
            string cmd,
            HashSet<string> seen,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            string basedir = null;
            string dir = null;
            string excmd = Environment.ExpandEnvironmentVariables(cmd);
            if (IsIncompleteUncPrefix(excmd))
            {
                return [];
            }

            if (Directory.Exists(excmd) && (cmd.EndsWith('/') || cmd.EndsWith('\\')))
            {
                basedir = excmd;
                dir = cmd;
            }
            else
            {
                var parent = Path.GetDirectoryName(excmd);
                if (!string.IsNullOrEmpty(parent) && !IsIncompleteUncPrefix(parent) && Directory.Exists(parent))
                {
                    basedir = parent;
                    var lastSep = cmd.LastIndexOfAny(['\\', '/']);
                    dir = lastSep >= 0 ? cmd[..(lastSep + 1)] : string.Empty;
                }
            }

            if (basedir == null)
            {
                return [];
            }

            var prefix = cmd.Length > dir.Length ? cmd[dir.Length..] : string.Empty;
            var searchPattern = !string.IsNullOrEmpty(prefix) && prefix.IndexOfAny(['*', '?', '\\', '/']) < 0
                ? $"{prefix}*"
                : "*";
            var enumerationOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                MatchCasing = MatchCasing.CaseInsensitive
            };

            var matches = new List<string>();
            foreach (var entry in Directory.EnumerateFileSystemEntries(basedir, searchPattern, enumerationOptions))
            {
                token.ThrowIfCancellationRequested();
                var candidate = dir + Path.GetFileName(entry);
                if (candidate.StartsWith(cmd, StringComparison.OrdinalIgnoreCase) && seen.Add(candidate))
                {
                    matches.Add(candidate);
                    if (matches.Count >= MaxAutocompleteResults)
                        break;
                }
            }

            matches.Sort(StringComparer.OrdinalIgnoreCase);
            return matches;
        }

        private List<Result> GetHistoryCmds(string cmd, Result result)
        {
            IEnumerable<Result> history = _settings.CommandHistory.Where(o => o.Key.Contains(cmd))
                .OrderByDescending(o => o.Value)
                .Select(m =>
                {
                    if (m.Key == cmd)
                    {
                        result.SubTitle = Localize.flowlauncher_plugin_cmd_cmd_has_been_executed_times(m.Value);
                        return null;
                    }

                    var ret = new Result
                    {
                        Title = m.Key,
                        SubTitle = Localize.flowlauncher_plugin_cmd_cmd_has_been_executed_times(m.Value),
                        IcoPath = Image,
                        RecordKey = m.Key,
                        HistoryAction = CreateHistoryAction(),
                        Action = c =>
                        {
                            var runAsAdministrator =
                                c.SpecialKeyState.CtrlPressed &&
                                c.SpecialKeyState.ShiftPressed &&
                                !c.SpecialKeyState.AltPressed &&
                                !c.SpecialKeyState.WinPressed;

                            return ExecuteCommand(DefaultProcessStarter ?? Process.Start, m.Key, runAsAdministrator);
                        },
                        CopyText = m.Key
                    };
                    return ret;
                }).Where(o => o != null);

            if (_settings.ShowOnlyMostUsedCMDs)
                return [.. history.Take(_settings.ShowOnlyMostUsedCMDsNumber)];

            return [.. history];
        }

        private Result GetCurrentCmd(string cmd)
        {
            Result result = new Result
            {
                Title = cmd,
                Score = 5000,
                SubTitle = Localize.flowlauncher_plugin_cmd_execute_through_shell(),
                IcoPath = Image,
                RecordKey = cmd,
                HistoryAction = CreateHistoryAction(),
                Action = c =>
                {
                    var runAsAdministrator =
                        c.SpecialKeyState.CtrlPressed &&
                        c.SpecialKeyState.ShiftPressed &&
                        !c.SpecialKeyState.AltPressed &&
                        !c.SpecialKeyState.WinPressed;

                    return ExecuteCommand(DefaultProcessStarter ?? Process.Start, cmd, runAsAdministrator);
                },
                CopyText = cmd
            };

            return result;
        }

        private List<Result> ResultsFromHistory()
        {
            IEnumerable<Result> history = _settings.CommandHistory.OrderByDescending(o => o.Value)
                .Select(m => new Result
                {
                    Title = m.Key,
                    SubTitle = Localize.flowlauncher_plugin_cmd_cmd_has_been_executed_times(m.Value),
                    IcoPath = Image,
                    RecordKey = m.Key,
                    HistoryAction = CreateHistoryAction(),
                    Action = c =>
                    {
                        var runAsAdministrator =
                            c.SpecialKeyState.CtrlPressed &&
                            c.SpecialKeyState.ShiftPressed &&
                            !c.SpecialKeyState.AltPressed &&
                            !c.SpecialKeyState.WinPressed;

                        return ExecuteCommand(DefaultProcessStarter ?? Process.Start, m.Key, runAsAdministrator);
                    },
                    CopyText = m.Key
                });

            if (_settings.ShowOnlyMostUsedCMDs)
                return [.. history.Take(_settings.ShowOnlyMostUsedCMDsNumber)];

            return [.. history];
        }

        private static HistoryActionDescriptor CreateHistoryAction()
        {
            return new HistoryActionDescriptor
            {
                Id = "shell.execute",
                Label = Localize.flowlauncher_plugin_cmd_execute_through_shell(),
                Kind = HistoryActionKind.Execute,
                ReplayMode = HistoryReplayMode.ShowQuery
            };
        }

        private bool ExecuteCommand(Func<ProcessStartInfo, Process> startProcess, string command, bool runAsAdministrator = false)
        {
            if (_settings.Shell == Shell.RunCommand && string.IsNullOrWhiteSpace(command))
            {
                ShowMsgErrorSafe(
                    GetTranslatedPluginTitleSafe(),
                    SafeLocalize(Localize.flowlauncher_plugin_cmd_error_no_exe_path_set, "No executable path set"));
                return false;
            }

            if (_settings.Shell == Shell.CustomTemplate &&
                string.IsNullOrWhiteSpace(_settings.CustomTemplateShellConfig?.ExecutablePath))
            {
                ShowMsgErrorSafe(
                    GetTranslatedPluginTitleSafe(),
                    SafeLocalize(Localize.flowlauncher_plugin_cmd_error_no_exe_path_set, "No executable path set"));
                return false;
            }

            _settings.AddCmdHistory(command);

            var shell = _settings.Shell;
            var leaveShellOpen = _settings.LeaveShellOpen;
            var closeShellAfterPress = _settings.CloseShellAfterPress;
            var useWindowsTerminal = _settings.UseWindowsTerminal;
            var runAsAdmin = runAsAdministrator || _settings.RunAsAdministrator;
            var closePrompt = SafeLocalize(Localize.flowlauncher_plugin_cmd_press_any_key_to_close, "Press any key to close...");
            var customTemplateConfig = _settings.CustomTemplateShellConfig;

            _ = Task.Run(() => ExecuteCore(
                startProcess,
                () => CreateProcessStartInfo(
                    command,
                    shell,
                    leaveShellOpen,
                    closeShellAfterPress,
                    useWindowsTerminal,
                    runAsAdmin,
                    closePrompt,
                    customTemplateConfig),
                command));

            return true;
        }

        internal static ProcessStartInfo CreateProcessStartInfo(
            string command,
            Shell shell,
            bool leaveShellOpen,
            bool closeShellAfterPress,
            bool useWindowsTerminal,
            bool runAsAdmin,
            string closePrompt,
            CustomTemplateShellConfig customTemplateShellConfig = null)
        {
            command = command.Trim();
            command = Environment.ExpandEnvironmentVariables(command);

            var workingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var runAsAdministratorArg = runAsAdmin ? "runas" : "";

            var info = new ProcessStartInfo()
            {
                Verb = runAsAdministratorArg,
                WorkingDirectory = workingDirectory,
                UseShellExecute = true,
            };

            switch (shell)
            {
                case Shell.Cmd:
                    ConfigureCmdProcessStartInfo(
                        info,
                        command,
                        leaveShellOpen,
                        closeShellAfterPress,
                        useWindowsTerminal,
                        closePrompt);
                    break;

                case Shell.Powershell:
                    ConfigurePowershellProcessStartInfo(
                        info,
                        command,
                        leaveShellOpen,
                        closeShellAfterPress,
                        useWindowsTerminal,
                        closePrompt);
                    break;

                case Shell.Pwsh:
                    ConfigurePwshProcessStartInfo(
                        info,
                        command,
                        leaveShellOpen,
                        closeShellAfterPress,
                        useWindowsTerminal,
                        closePrompt);
                    break;

                case Shell.RunCommand:
                    ConfigureRunCommandStartInfo(
                        info,
                        command);
                    break;

                case Shell.CustomTemplate:
                    ConfigureCustomTemplateShellStartInfo(
                        info,
                        command,
                        customTemplateShellConfig);
                    break;

                default:
                    throw new NotImplementedException();
            }

            return info;
        }

        private static void ConfigureCmdProcessStartInfo(
            ProcessStartInfo info,
            string command,
            bool leaveShellOpen,
            bool closeShellAfterPress,
            bool useWindowsTerminal,
            string closePrompt)
        {
            var shellSwitch = leaveShellOpen ? "/k" : "/c";
            var commandToRun = $"{command}{(closeShellAfterPress ? $" && echo {closePrompt} && pause > nul" : "")}";

            if (useWindowsTerminal)
            {
                // Windows Terminal takes individual arguments via ArgumentList.
                info.FileName = "wt.exe";
                info.ArgumentList.Add("cmd");
                info.ArgumentList.Add(shellSwitch);
                info.ArgumentList.Add(commandToRun);
            }
            else
            {
                // Must use Arguments (not ArgumentList) 
                // so that quoted commands are passed to cmd.exe /c without backslash-escaping
                info.FileName = "cmd.exe";
                info.Arguments = $"{shellSwitch} {commandToRun}";
            }
        }

        private static void ConfigurePowershellProcessStartInfo(
            ProcessStartInfo info,
            string command,
            bool leaveShellOpen,
            bool closeShellAfterPress,
            bool useWindowsTerminal,
            string closePrompt)
        {
            ConfigurePowerShellCommon(
                info,
                shellName: "powershell",
                executableName: "powershell.exe",
                command,
                leaveShellOpen,
                closeShellAfterPress,
                useWindowsTerminal,
                closePrompt);
        }

        private static void ConfigurePwshProcessStartInfo(
            ProcessStartInfo info,
            string command,
            bool leaveShellOpen,
            bool closeShellAfterPress,
            bool useWindowsTerminal,
            string closePrompt)
        {
            ConfigurePowerShellCommon(
                info,
                shellName: "pwsh",
                executableName: "pwsh.exe",
                command,
                leaveShellOpen,
                closeShellAfterPress,
                useWindowsTerminal,
                closePrompt);
        }

        private static void ConfigurePowerShellCommon(
            ProcessStartInfo info,
            string shellName,
            string executableName,
            string command,
            bool leaveShellOpen,
            bool closeShellAfterPress,
            bool useWindowsTerminal,
            string closePrompt)
        {
            // Using just a ; doesn't work with wt, as it's used to create a new tab for the terminal window.
            // \\ must be escaped for it to work properly, or breaking it into multiple arguments.
            var escape = useWindowsTerminal ? "\\" : "";
            var escapedCommand = useWindowsTerminal ? command.Replace(";", "\\;") : command;

            if (useWindowsTerminal)
            {
                info.FileName = "wt.exe";
                info.ArgumentList.Add(shellName);
            }
            else
            {
                info.FileName = executableName;
            }

            if (leaveShellOpen)
            {
                info.ArgumentList.Add("-NoExit");
            }

            info.ArgumentList.Add("-Command");
            var commandStr = $"{escapedCommand}{escape};";
            if (closeShellAfterPress)
            {
                commandStr += $" Write-Host '{closePrompt}'{escape}; [System.Console]::ReadKey(){escape}; exit";
            }
            info.ArgumentList.Add(commandStr);
        }

        private static void ConfigureRunCommandStartInfo(
            ProcessStartInfo info,
            string command)
        {
            string filename = null;
            string arguments = null;

            bool isQuotedPath = command.StartsWith("\"");

            if (isQuotedPath)
            {
                // Quoted paths ("C:\Program Files\app.exe") can have spaces in the path. 
                
                // We know the command starts with a quote,
                // So strip it off and split to see if theres a second one
                var parts = command[1..].Split("\"", 2);
                bool hasMatchingQuotes = parts.Length > 1;

                if (hasMatchingQuotes)
                {
                    filename = parts[0];
                    arguments = parts[1];
                }
                // If there is no closing quote then we leave both as null
            }
            else
            {
                // Without a quoted path,
                // we split on the first space to get the filename and args
                var parts = command.Split(' ', 2);
                filename = parts[0];
                arguments = parts.Length > 1 ? parts[1] : null;
            }

            if (filename != null && ExistInPath(filename))
            {
                info.FileName = filename;
                
                // catch unnecessary space or arguments that are just whitespace
                var trimmedArgs = arguments?.TrimStart();
                if (!string.IsNullOrEmpty(trimmedArgs))
                    info.Arguments = trimmedArgs;
            }
            else
            {
                // Could not parse a valid filename or it was not found.
                // Pass the whole command anyways so the OS produces a meaningful error.
                info.FileName = command;
            }
        }

        private static void ConfigureCustomTemplateShellStartInfo(
            ProcessStartInfo info,
            string command,
            CustomTemplateShellConfig config)
        {
            if (config == null)
                return;

            if (!string.IsNullOrWhiteSpace(config.ExecutablePath))
                info.FileName = Environment.ExpandEnvironmentVariables(config.ExecutablePath).Trim().Trim('"');

            if (!string.IsNullOrWhiteSpace(config.ArgumentsTemplate))
            {
                var template = Environment.ExpandEnvironmentVariables(config.ArgumentsTemplate).Trim();
                info.Arguments = template.Replace("{command}", command);
            }
        }

        private bool Execute(Func<ProcessStartInfo, Process> startProcess, ProcessStartInfo info)
        {
            if (string.IsNullOrEmpty(info.FileName))
            {
                ShowMsgErrorSafe(
                    GetTranslatedPluginTitleSafe(),
                    SafeLocalize(Localize.flowlauncher_plugin_cmd_error_no_exe_path_set, "No executable path set"));
                return false;
            }

            _ = Task.Run(() => ExecuteCore(startProcess, () => info, info.FileName));
            return true;
        }

        private void ExecuteCore(
            Func<ProcessStartInfo, Process> startProcess,
            Func<ProcessStartInfo> createStartInfo,
            string commandLabel)
        {
            ProcessStartInfo info = null;
            try
            {
                info = createStartInfo();
                if (string.IsNullOrEmpty(info.FileName))
                {
                    ShowMsgErrorSafe(
                        GetTranslatedPluginTitleSafe(),
                        SafeLocalize(Localize.flowlauncher_plugin_cmd_error_no_exe_path_set, "No executable path set"));
                    return;
                }

                using var _ = startProcess(info);
            }
            catch (FileNotFoundException e)
            {
                ShowMsgErrorSafe(
                    GetTranslatedPluginTitleSafe(),
                    SafeLocalize(() => Localize.flowlauncher_plugin_cmd_command_not_found(e.Message), $"Command not found: {e.Message}"));
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                // UAC prompt was cancelled by the user (ERROR_CANCELLED).
            }
            catch (Win32Exception e)
            {
                ShowMsgErrorSafe(
                    GetTranslatedPluginTitleSafe(),
                    SafeLocalize(() => Localize.flowlauncher_plugin_cmd_error_running_command(e.Message), $"Error running command: {e.Message}"));
            }
            catch (Exception e)
            {
                // ArgumentList and Arguments are mutually exclusive (https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.processstartinfo.argumentlist?view=net-10.0#remarks).
                var fileName = info?.FileName ?? commandLabel;
                var arguments = info == null
                    ? string.Empty
                    : info.ArgumentList.Count > 0
                        ? string.Join(" ", info.ArgumentList)
                        : info.Arguments;
                ShowMsgErrorSafe(
                    GetTranslatedPluginTitleSafe(),
                    SafeLocalize(() => Localize.flowlauncher_plugin_cmd_error_running_command(e.Message), $"Error running command: {e.Message}"));
                LogErrorSafe($"Error executing command: {fileName} {arguments}. {e}");
            }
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

        private string GetTranslatedPluginTitleSafe() =>
            SafeLocalize(GetTranslatedPluginTitle, "Shell");

        private void ShowMsgErrorSafe(string title, string subTitle = "")
        {
            try
            {
                (_context?.API ?? Context?.API)?.ShowMsgError(title, subTitle);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"Failed to display error notification '{title}': {subTitle}", ex);
            }
        }

        private void LogErrorSafe(string message, Exception ex = null)
        {
            try
            {
                var detail = ex is null ? message : $"{message}: {ex}";
                (_context?.API ?? Context?.API)?.LogError(ClassName, detail);
            }
            catch
            {
                // Ignore logging failures in fire-and-forget background tasks.
            }
        }

        private static bool ExistInPath(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename))
            {
                return false;
            }

            if (File.Exists(filename))
            {
                return true;
            }

            var values = Environment.GetEnvironmentVariable("PATH");
            if (values == null)
            {
                return false;
            }

            var envPathExt = Environment.GetEnvironmentVariable("PATHEXT");
            var pathExts = string.IsNullOrWhiteSpace(envPathExt)
                ? FallbackPathExtensions
                : envPathExt
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Concat(FallbackPathExtensions)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

            foreach (var path in values.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var basePath = Path.Combine(path, filename);
                if (File.Exists(basePath))
                {
                    return true;
                }

                foreach (var ext in pathExts)
                {
                    if (File.Exists(basePath + ext))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public void Init(PluginInitContext context)
        {
            _context = context;
            Context = context;

            if (_settings != null)
            {
                _settings.PropertyChanged -= OnSettingsPropertyChanged;
            }

            _settings = context.API.LoadSettingJsonStorage<Settings>();
            if (_settings != null)
            {
                _settings.PropertyChanged += OnSettingsPropertyChanged;
                // Since the old Settings class set default value of ShowOnlyMostUsedCMDsNumber to 0 which is a wrong value,
                // we need to fix it here to make sure the default value is 5
                // todo: remove this code block after release v2.2.0
                if (_settings.ShowOnlyMostUsedCMDsNumber == 0)
                {
                    _settings.ShowOnlyMostUsedCMDsNumber = 5;
                }
            }

            SyncKeyboardCallbackRegistration();
        }

        private void OnSettingsPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Settings.ReplaceWinR))
            {
                SyncKeyboardCallbackRegistration();
            }
        }

        private void SyncKeyboardCallbackRegistration()
        {
            var api = _context?.API ?? Context?.API;
            if (api == null || _settings == null)
                return;

            lock (_keyboardHookSync)
            {
                if (_settings.ReplaceWinR && !_isKeyboardCallbackRegistered)
                {
                    api.RegisterGlobalKeyboardCallback(API_GlobalKeyboardEvent);
                    _isKeyboardCallbackRegistered = true;
                }
                else if (!_settings.ReplaceWinR && _isKeyboardCallbackRegistered)
                {
                    api.RemoveGlobalKeyboardCallback(API_GlobalKeyboardEvent);
                    _isKeyboardCallbackRegistered = false;
                }
            }
        }

        private bool API_GlobalKeyboardEvent(int keyevent, int vkcode, SpecialKeyState state)
        {
            if (!Context.CurrentPluginMetadata.Disabled && _settings.ReplaceWinR)
            {
                if (keyevent == (int)KeyEvent.WM_KEYDOWN && vkcode == (int)Keys.R && state.WinPressed)
                {
                    _winRStroked = true;
                    OnWinRPressed();
                    return false;
                }
                if (keyevent == (int)KeyEvent.WM_KEYUP && _winRStroked &&
                    (vkcode == (int)Keys.LWin || vkcode == (int)Keys.RWin))
                {
                    _winRStroked = false;
                    _keyboardSimulator.ModifiedKeyStroke(VirtualKeyCode.LWIN, VirtualKeyCode.CONTROL);
                    return false;
                }
            }
            return true;
        }

        private static void OnWinRPressed()
        {
            Context?.API?.ShowMainWindow();
            // show the main window and set focus to the query box
            _ = Task.Run(async () =>
            {
                try
                {
                    var context = Context;
                    var api = context?.API;
                    if (api == null)
                        return;

                    var actionKeyword = context.CurrentPluginMetadata?.ActionKeywords?.FirstOrDefault();
                    if (!string.IsNullOrEmpty(actionKeyword) && actionKeyword != Plugin.Query.GlobalPluginWildcardSign)
                    {
                        api.ChangeQuery($"{actionKeyword}{Plugin.Query.TermSeparator}");
                    }
                    else
                    {
                        api.ChangeQuery(string.Empty);
                    }

                    // Win+R is a system-reserved shortcut, and though the plugin intercepts the keyboard event and
                    // shows the main window, Windows continues to process the Win key and briefly reclaims focus.
                    // So we need to wait until the keyboard event processing is completed and then set focus
                    await Task.Delay(50).ConfigureAwait(false);
                    Context?.API?.FocusQueryTextBox();
                }
                catch (Exception ex)
                {
                    try
                    {
                        Context?.API?.LogError(ClassName, $"Failed to handle Win+R focus: {ex}");
                    }
                    catch
                    {
                        // Ignore logging failures in fire-and-forget background tasks.
                    }
                }
            });
        }

        public Control CreateSettingPanel()
        {
            return new CMDSetting(_settings);
        }

        public string GetTranslatedPluginTitle()
        {
            return SafeLocalize(Localize.flowlauncher_plugin_cmd_plugin_name, "Shell");
        }

        public string GetTranslatedPluginDescription()
        {
            return SafeLocalize(Localize.flowlauncher_plugin_cmd_plugin_description, "Execute system commands");
        }

        public List<Result> LoadContextMenus(Result selectedResult)
        {
            var results = new List<Result>
            {
                new()
                {
                    Title = Localize.flowlauncher_plugin_cmd_run_as_different_user(),
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "shell.run-as-different-user",
                        Label = Localize.flowlauncher_plugin_cmd_run_as_different_user(),
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.ShowQuery
                    },
                    Action = c =>
                    {
                        return ExecuteCommand(ShellCommand.RunAsDifferentUser, selectedResult.Title);
                    },
                    IcoPath = "Images/user.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe7ee")
                },
                new()
                {
                    Title = Localize.flowlauncher_plugin_cmd_run_as_administrator(),
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "shell.run-as-administrator",
                        Label = Localize.flowlauncher_plugin_cmd_run_as_administrator(),
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.ShowQuery
                    },
                    Action = c =>
                    {
                        return ExecuteCommand(DefaultProcessStarter ?? Process.Start, selectedResult.Title, true);
                    },
                    IcoPath = "Images/admin.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe7ef")
                },
                new()
                {
                    Title = Localize.flowlauncher_plugin_cmd_copy(),
                    HistoryAction = new HistoryActionDescriptor
                    {
                        Id = "shell.copy",
                        Label = Localize.flowlauncher_plugin_cmd_copy(),
                        Kind = HistoryActionKind.Execute,
                        ReplayMode = HistoryReplayMode.Execute
                    },
                    Action = c =>
                    {
                        Context.API.CopyToClipboard(selectedResult.Title);
                        return true;
                    },
                    IcoPath = "Images/copy.png",
                    Glyph = new GlyphInfo(FontFamily: "/Resources/#Segoe Fluent Icons", Glyph: "\xe8c8")
                }
            };

            return results;
        }

        public void Dispose()
        {
            if (_settings != null)
            {
                _settings.PropertyChanged -= OnSettingsPropertyChanged;
            }

            lock (_keyboardHookSync)
            {
                if (_isKeyboardCallbackRegistered)
                {
                    (_context?.API ?? Context?.API)?.RemoveGlobalKeyboardCallback(API_GlobalKeyboardEvent);
                    _isKeyboardCallbackRegistered = false;
                }
            }
        }
    }
}
