using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Core;
using Flow.Launcher.Core.ExternalPlugins;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Core.Storage;
using Flow.Launcher.Helper;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.Hotkey;
using Flow.Launcher.Infrastructure.Http;
using Flow.Launcher.Infrastructure.Image;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Infrastructure.Storage;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedCommands;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.ViewModel;
using iNKORE.UI.WPF.Modern;
using JetBrains.Annotations;
using Squirrel;
using Stopwatch = Flow.Launcher.Infrastructure.Stopwatch;

namespace Flow.Launcher
{
    public class PublicAPIInstance : IPublicAPI, IRemovable
    {
        private static readonly string ClassName = nameof(PublicAPIInstance);

        private readonly Settings _settings;
        private readonly MainViewModel _mainVM;

        // Must use getter to avoid accessing Application.Current.Resources.MergedDictionaries so earlier in theme constructor
        private Theme _theme;
        private Theme Theme => _theme ??= Ioc.Default.GetRequiredService<Theme>();

        // Must use getter to avoid circular dependency
        private Updater _updater;
        private Updater Updater => _updater ??= Ioc.Default.GetRequiredService<Updater>();

        private readonly object _saveSettingsLock = new();

        #region Constructor

        public PublicAPIInstance(Settings settings, MainViewModel mainVM)
        {
            _settings = settings;
            _mainVM = mainVM;
            WebRequest.RegisterPrefix("data", new DataWebRequestFactory());
        }

        #endregion

        #region Public API

        public void ChangeQuery(string query, bool requery = false)
        {
            _mainVM.ChangeQueryText(query, requery);
        }

        public void RestartApp()
        {
            _mainVM.Hide();
            SaveAppAllSettings();

            // Restart requires Squirrel's Update.exe to be present in the parent folder,
            // it is only published from the project's release pipeline. When debugging without it,
            // RestartAppWhenExited logs and does not restart.
            _ = RestartAppCoreAsync();
        }

        internal async Task RestartAppCoreAsync(
            Func<string, string, Task> restartAppWhenExitedAsync = null,
            Func<Task> shutdownForRestartAsync = null,
            TimeSpan? waitTimeout = null)
        {
            var restartAsync = restartAppWhenExitedAsync ?? ((exe, args) => UpdateManager.RestartAppWhenExited(exe, args));
            var shutdownAsync = shutdownForRestartAsync ?? App.ShutdownForRestartAsync;
            var timeout = waitTimeout ?? TimeSpan.FromSeconds(10);

            try
            {
                await Task.Run(async () =>
                {
                    await restartAsync(Constant.ApplicationFileName, null)
                        .WaitAsync(timeout)
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogBackgroundException("Failed to schedule Squirrel RestartAppWhenExited", ex);
                return;
            }

            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess() && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    await dispatcher.InvokeAsync(shutdownAsync).Task.Unwrap().ConfigureAwait(false);
                }
                else
                {
                    await shutdownAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                LogBackgroundException("Failed to shut down application for restart", ex);
            }
        }

        public void ShowMainWindow() => _mainVM.Show();

        public void FocusQueryTextBox() => _mainVM.FocusQueryTextBox();

        public void HideMainWindow() => _mainVM.Hide();

        public bool IsMainWindowVisible() => _mainVM.MainWindowVisibilityStatus;

        public event VisibilityChangedEventHandler VisibilityChanged
        {
            add => _mainVM.VisibilityChanged += value;
            remove => _mainVM.VisibilityChanged -= value;
        }

        public void CheckForNewUpdate() => _ = Updater.UpdateAppAsync(false);

        public void SaveAppAllSettings()
        {
            lock (_saveSettingsLock)
            {
                _settings.Save();
                PluginManager.Save();
                _mainVM.Save();
                ImageLoader.Save();
            }
        }

        public Task ReloadAllPluginData() => PluginManager.ReloadDataAsync();

        public void ShowMsgError(string title, string subTitle = "") =>
            ShowMsg(title, subTitle, Constant.ErrorIcon, true);

        public void ShowMsgErrorWithButton(string title, string buttonText, Action buttonAction, string subTitle = "") =>
            ShowMsgWithButton(title, buttonText, buttonAction, subTitle, Constant.ErrorIcon, true);

        public void ShowMsg(string title, string subTitle = "", string iconPath = "") =>
            ShowMsg(title, subTitle, iconPath, true);

        public void ShowMsg(string title, string subTitle, string iconPath, bool useMainWindowAsOwner = true)
        {
            Notification.Show(title, subTitle, iconPath);
        }

        public void ShowMsgWithButton(string title, string buttonText, Action buttonAction, string subTitle = "", string iconPath = "") =>
            ShowMsgWithButton(title, buttonText, buttonAction, subTitle, iconPath, true);

        public void ShowMsgWithButton(string title, string buttonText, Action buttonAction, string subTitle, string iconPath, bool useMainWindowAsOwner = true)
        {
            Notification.ShowWithButton(title, buttonText, buttonAction, subTitle, iconPath);
        }

        public void OpenSettingDialog()
        {
            Application.Current?.Dispatcher?.Invoke(() =>
            {
                SettingWindow sw = SingletonWindowOpener.Open<SettingWindow>();
            });
        }

        public bool OpenPluginSettingsWindow(string pluginId)
        {
            return Application.Current?.Dispatcher?.Invoke(() =>
            {
                try
                {
                    // get existing settings window for this plugin, or else create a new one
                    var window = Application.Current.Windows
                        .OfType<PluginSettingsWindow>()
                        .FirstOrDefault(existing => existing.PluginId == pluginId)
                        ?? new PluginSettingsWindow(pluginId);

                    WindowVisibilityHelper.ShowOrActivate(window);
                    return true;
                }
                catch (Exception e)
                {
                    LogException(ClassName, $"Failed to open plugin settings window for plugin id '{pluginId}'", e);
                    ShowMsgError(Localize.pluginSettingsWindowOpenFailed());
                    return false;
                }
            }) ?? false;
        }

        public void ShellRun(string cmd, string filename = "cmd.exe")
        {
            var args = filename == "cmd.exe" ? $"/C {cmd}" : $"{cmd}";

            var startInfo = ShellCommand.SetProcessStartInfo(filename, arguments: args, createNoWindow: true);
            _ = Task.Run(() =>
            {
                try
                {
                    ShellCommand.Execute(startInfo);
                }
                catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                {
                    // ERROR_CANCELLED: the user dismissed the UAC prompt.
                }
                catch (Exception e)
                {
                    ShowMsgError(
                        Localize.errorTitle(),
                        string.IsNullOrWhiteSpace(e.Message) ? $"Failed to run shell command: {filename}" : e.Message);
                    LogBackgroundException($"Failed to run shell command: {filename}", e);
                }
            });
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD100:Avoid async void methods", Justification = "<Pending>")]
        public async void CopyToClipboard(string stringToCopy, bool directCopy = false, bool showDefaultNotification = true)
        {
            if (string.IsNullOrEmpty(stringToCopy))
            {
                return;
            }

            var isFile = File.Exists(stringToCopy);
            if (directCopy && (isFile || Directory.Exists(stringToCopy)))
            {
                // Sometimes the clipboard is locked and cannot be accessed,
                // we need to retry a few times before giving up
                var exception = await RetryActionOnSTAThreadAsync(() =>
                    ClipboardWriter.SetFileDrop(stringToCopy));

                if (exception == null)
                {
                    if (showDefaultNotification)
                    {
                        ShowMsg(
                            $"{Localize.copy()} {(isFile ? Localize.fileTitle(): Localize.folderTitle())}",
                            Localize.completedSuccessfully());
                    }
                }
                else
                {
                    LogException(nameof(PublicAPIInstance), "Failed to copy file/folder to clipboard", exception);
                    ShowMsgError(Localize.failedToCopy());
                }
            }
            else
            {
                // Sometimes the clipboard is locked and cannot be accessed,
                // we need to retry a few times before giving up
                var exception = await RetryActionOnSTAThreadAsync(() =>
                    ClipboardWriter.SetText(stringToCopy));

                if (exception == null)
                {
                    if (showDefaultNotification)
                    {
                        ShowMsg(
                            $"{Localize.copy()} {Localize.textTitle()}",
                            Localize.completedSuccessfully());
                    }
                }
                else
                {
                    LogException(nameof(PublicAPIInstance), "Failed to copy text to clipboard", exception);
                    ShowMsgError(Localize.failedToCopy());
                }
            }
        }

        private static async Task<Exception> RetryActionOnSTAThreadAsync(Action action, int retryCount = 6, int retryDelay = 150)
        {
            for (var i = 0; i < retryCount; i++)
            {
                try
                {
                    await Win32Helper.StartSTATaskAsync(action).ConfigureAwait(false);
                    break;
                }
                catch (Exception e)
                {
                    if (i == retryCount - 1)
                    {
                        return e;
                    }
                    await Task.Delay(retryDelay);
                }
            }
            return null;
        }

        public void StartLoadingBar() => _mainVM.ProgressBarVisibility = Visibility.Visible;

        public void StopLoadingBar() => _mainVM.ProgressBarVisibility = Visibility.Collapsed;

        public string GetTranslation(string key) => Internationalization.GetTranslation(key);

        public List<PluginPair> GetAllPlugins() => PluginManager.GetAllLoadedPlugins();

        public List<PluginPair> GetAllInitializedPlugins(bool includeFailed) =>
            PluginManager.GetAllInitializedPlugins(includeFailed);

        public MatchResult FuzzySearch(string query, string stringToCompare) =>
            StringMatcher.FuzzySearch(query, stringToCompare);

        public Task<string> HttpGetStringAsync(string url, CancellationToken token = default) =>
            Http.GetAsync(url, token);

        public Task<Stream> HttpGetStreamAsync(string url, CancellationToken token = default) =>
            Http.GetStreamAsync(url, token);

        public Task HttpDownloadAsync([NotNull] string url, [NotNull] string filePath, Action<double> reportProgress = null,
            CancellationToken token = default) => Http.DownloadAsync(url, filePath, reportProgress, token);

        public void AddActionKeyword(string pluginId, string newActionKeyword) =>
            PluginManager.AddActionKeyword(pluginId, newActionKeyword);

#pragma warning disable CS0618 // Type or member is obsolete
        public bool ActionKeywordAssigned(string actionKeyword) => PluginManager.ActionKeywordRegistered(actionKeyword);
#pragma warning restore CS0618 // Type or member is obsolete

        public void RemoveActionKeyword(string pluginId, string oldActionKeyword) =>
            PluginManager.RemoveActionKeyword(pluginId, oldActionKeyword);

        public void LogDebug(string className, string message, [CallerMemberName] string methodName = "") =>
            Log.Debug(className, message, methodName);

        public void LogInfo(string className, string message, [CallerMemberName] string methodName = "") =>
            Log.Info(className, message, methodName);

        public void LogWarn(string className, string message, [CallerMemberName] string methodName = "") =>
            Log.Warn(className, message, methodName);

        public void LogError(string className, string message, [CallerMemberName] string methodName = "") =>
            Log.Error(className, message, methodName);

        public void LogException(string className, string message, Exception e, [CallerMemberName] string methodName = "") =>
            Log.Exception(className, message, e, methodName);

        private readonly ConcurrentDictionary<Type, ISavable> _pluginJsonStorages = new();

        public void RemovePluginSettings(string assemblyName)
        {
            foreach (var keyValuePair in _pluginJsonStorages)
            {
                var key = keyValuePair.Key;
                var value = keyValuePair.Value;
                var name = value.GetType().GetField("AssemblyName")?.GetValue(value)?.ToString();
                if (name == assemblyName)
                {
                    _pluginJsonStorages.TryRemove(key, out var _);
                }
            }
        }

        public void SavePluginSettings()
        {
            foreach (var savable in _pluginJsonStorages.Values)
            {
                savable.Save();
            }
        }

        public T LoadSettingJsonStorage<T>() where T : new()
        {
            var storage = (PluginJsonStorage<T>)_pluginJsonStorages.GetOrAdd(typeof(T), static _ => new PluginJsonStorage<T>());
            return storage.Load();
        }

        public void SaveSettingJsonStorage<T>() where T : new()
        {
            var storage = (PluginJsonStorage<T>)_pluginJsonStorages.GetOrAdd(typeof(T), static _ => new PluginJsonStorage<T>());
            storage.Save();
        }

        public void OpenDirectory(string directoryPath, string fileNameOrFilePath = null)
        {
            var explorerInfo = _settings?.CustomExplorer;
            var rawExplorerPath = explorerInfo?.Path;
            var directoryArgument = explorerInfo?.DirectoryArgument ?? "\"%d\"";
            var fileArgument = explorerInfo?.FileArgument ?? "\"%d\"";
            var explorerPath = rawExplorerPath?.Trim().ToLowerInvariant() ?? string.Empty;
            var targetPath = fileNameOrFilePath is null
                ? directoryPath
                : Path.IsPathRooted(fileNameOrFilePath)
                    ? fileNameOrFilePath
                    : Path.Combine(directoryPath, fileNameOrFilePath);

            var useWindowsExplorer = string.IsNullOrWhiteSpace(explorerPath)
                || Path.GetFileNameWithoutExtension(explorerPath) == "explorer";

            void OpenDirectoryCore()
            {
                try
                {
                    if (useWindowsExplorer)
                    {
                        // Windows File Manager
                        if (fileNameOrFilePath is null)
                        {
                            // Only Open the directory
                            using var explorer = new Process();
                            explorer.StartInfo = new ProcessStartInfo
                            {
                                FileName = directoryPath,
                                UseShellExecute = true
                            };
                            explorer.Start();
                        }
                        else
                        {
                            // Open the directory and select the file
                            Win32Helper.OpenFolderAndSelectFile(targetPath);
                        }
                    }
                    else
                    {
                        // Custom File Manager
                        using var explorer = new Process();
                        explorer.StartInfo = new ProcessStartInfo
                        {
                            FileName = rawExplorerPath!.Replace("%d", directoryPath),
                            UseShellExecute = true,
                            Arguments = fileNameOrFilePath is null
                                ? directoryArgument.Replace("%d", directoryPath)
                                : fileArgument
                                    .Replace("%d", directoryPath)
                                    .Replace("%f", targetPath)
                        };
                        explorer.Start();
                    }
                }
                catch (COMException ex) when (ex.ErrorCode == unchecked((int)0x80004004))
                {
                    /*
                     * The COMException with HResult 0x80004004 is E_ABORT (operation aborted).
                     * Shell APIs often return this when the operation is canceled or the shell cannot complete it cleanly.
                     * It most likely comes from Win32Helper.OpenFolderAndSelectFile(targetPath).
                     * Typical triggers:
                     * The target file/folder was deleted/moved between computing targetPath and the shell call.
                     * The folder is on an offline network/removable drive.
                     * Explorer is restarting/busy and aborts the request.
                     * A selection request to a new/closing Explorer window is canceled.
                     * Because it is commonly user- or environment-driven and not actionable,
                     * we should treat it as expected noise and ignore it to avoid bothering users.
                     */
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    // ERROR_CANCELLED: the user dismissed the UAC prompt.
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
                {
                    ShowMsgError(
                        Localize.fileManagerNotFoundTitle(),
                        Localize.fileManagerNotFound()
                    );
                    LogBackgroundException("File Manager not found", ex);
                }
                catch (Exception ex)
                {
                    ShowMsgError(
                        Localize.errorTitle(),
                        Localize.folderOpenError()
                    );
                    LogBackgroundException("Failed to open folder", ex);
                }
            }

            if (useWindowsExplorer && fileNameOrFilePath is not null)
            {
                _ = Win32Helper.StartSTATaskAsync(OpenDirectoryCore);
            }
            else
            {
                _ = Task.Run(OpenDirectoryCore);
            }
        }

        private void OpenUri(Uri uri, bool? inPrivate = null, bool forceBrowser = false)
        {
            var browserInfo = _settings?.CustomBrowser;
            var rawBrowserPath = browserInfo?.Path;
            var path = rawBrowserPath == "*" || string.IsNullOrEmpty(rawBrowserPath) ? "" : rawBrowserPath;
            var openInTab = browserInfo?.OpenInTab ?? true;
            var enablePrivate = inPrivate ?? browserInfo?.EnablePrivate ?? false;
            var privateArg = browserInfo?.PrivateArg ?? string.Empty;
            var extraArgs = browserInfo?.ExtraArgs ?? string.Empty;

            _ = Task.Run(() =>
            {
                if (uri.IsFile && !FilesFolders.FileOrLocationExists(uri.LocalPath))
                {
                    ShowMsgError(Localize.errorTitle(), Localize.fileNotFoundError(uri.LocalPath));
                    return;
                }

                if (forceBrowser || uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                {
                    try
                    {
                        if (openInTab)
                        {
                            uri.AbsoluteUri.OpenInBrowserTab(path, enablePrivate, privateArg, extraArgs);
                        }
                        else
                        {
                            uri.AbsoluteUri.OpenInBrowserWindow(path, enablePrivate, privateArg, extraArgs);
                        }
                    }
                    catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                    {
                        // ERROR_CANCELLED: the user dismissed the UAC prompt.
                    }
                    catch (Exception e)
                    {
                        var tabOrWindow = openInTab ? "tab" : "window";
                        var includesExtraArgs = string.IsNullOrWhiteSpace(extraArgs)
                            ? ""
                            : ", [including omitted Extra Args]";
                        ShowMsgError(
                            Localize.errorTitle(),
                            Localize.browserOpenError()
                        );
                        LogBackgroundException($"Failed to open URL in browser {tabOrWindow}: {path}, {enablePrivate}, {privateArg}{includesExtraArgs}", e);
                    }
                }
                else
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo()
                        {
                            FileName = uri.AbsoluteUri,
                            UseShellExecute = true
                        })?.Dispose();
                    }
                    catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                    {
                        // ERROR_CANCELLED: the user dismissed the UAC prompt.
                    }
                    catch (Exception e)
                    {
                        ShowMsgError(Localize.errorTitle(), e.Message);
                        LogBackgroundException($"Failed to open: {uri.AbsoluteUri}", e);
                    }
                }
            });
        }

        public void OpenWebUrl(string url, bool? inPrivate = null)
        {
            OpenUri(new Uri(url), inPrivate, true);
        }

        public void OpenWebUrl(Uri url, bool? inPrivate = null)
        {
            OpenUri(url, inPrivate, true);
        }

        public void OpenUrl(string url, bool? inPrivate = null)
        {
            OpenUri(new Uri(url), inPrivate);
        }

        public void OpenUrl(Uri url, bool? inPrivate = null)
        {
            OpenUri(url, inPrivate);
        }

        public void OpenAppUri(string appUri)
        {
            OpenUri(new Uri(appUri));
        }

        public void OpenAppUri(Uri appUri)
        {
            OpenUri(appUri);
        }

        public void ToggleGameMode()
        {
            _mainVM.ToggleGameMode();
        }

        public void SetGameMode(bool value)
        {
            _mainVM.GameModeStatus = value;
        }

        public bool IsGameModeOn()
        {
            return _mainVM.GameModeStatus;
        }

        private readonly List<Func<int, int, SpecialKeyState, bool>> _globalKeyboardHandlers = new();
        private readonly Lock _globalKeyboardHandlersLock = new();
        private volatile Func<int, int, SpecialKeyState, bool>[] _globalKeyboardHandlersSnapshot = [];

        public void RegisterGlobalKeyboardCallback(Func<int, int, SpecialKeyState, bool> callback)
        {
            if (callback == null)
                return;

            lock (_globalKeyboardHandlersLock)
            {
                _globalKeyboardHandlers.Add(callback);
                _globalKeyboardHandlersSnapshot = [.. _globalKeyboardHandlers];
                if (_globalKeyboardHandlers.Count == 1)
                {
                    GlobalHotkey.hookedKeyboardCallback = KListener_hookedKeyboardCallback;
                    GlobalHotkey.InstallHook();
                }
            }
        }

        public void RemoveGlobalKeyboardCallback(Func<int, int, SpecialKeyState, bool> callback)
        {
            if (callback == null)
                return;

            lock (_globalKeyboardHandlersLock)
            {
                if (_globalKeyboardHandlers.Remove(callback))
                {
                    _globalKeyboardHandlersSnapshot = [.. _globalKeyboardHandlers];
                    if (_globalKeyboardHandlers.Count == 0)
                    {
                        GlobalHotkey.hookedKeyboardCallback = null;
                        GlobalHotkey.UninstallHook();
                    }
                }
            }
        }

        public void ReQuery(bool reselect = true) => _mainVM.ReQuery(reselect);

        public void BackToQueryResults() => _mainVM.BackToQueryResults();

        public MessageBoxResult ShowMsgBox(string messageBoxText, string caption = "",
            MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None) =>
            MessageBoxEx.Show(messageBoxText, caption, button, icon, defaultResult);

        public Task ShowProgressBoxAsync(string caption, Func<Action<double>, Task> reportProgressAsync,
            Action cancelProgress = null) => ProgressBoxEx.ShowAsync(caption, reportProgressAsync, cancelProgress);

        public List<ThemeData> GetAvailableThemes() => Theme.GetAvailableThemes();

        public ThemeData GetCurrentTheme() => Theme.GetCurrentTheme();

        public bool SetCurrentTheme(ThemeData theme) =>
            Theme.ChangeTheme(theme.FileNameWithoutExtension);

        private readonly ConcurrentDictionary<(string, string, Type), ISavable> _pluginBinaryStorages = new();

        public void RemovePluginCaches(string cacheDirectory)
        {
            foreach (var keyValuePair in _pluginBinaryStorages)
            {
                var key = keyValuePair.Key;
                var currentCacheDirectory = key.Item2;
                if (cacheDirectory == currentCacheDirectory)
                {
                    _pluginBinaryStorages.TryRemove(key, out var _);
                }
            }
        }

        public void SavePluginCaches()
        {
            foreach (var savable in _pluginBinaryStorages.Values)
            {
                savable.Save();
            }
        }

        public async Task<T> LoadCacheBinaryStorageAsync<T>(string cacheName, string cacheDirectory, T defaultData) where T : new()
        {
            var storage = (PluginBinaryStorage<T>)_pluginBinaryStorages.GetOrAdd(
                (cacheName, cacheDirectory, typeof(T)),
                static key => new PluginBinaryStorage<T>(key.Item1, key.Item2));

            return await storage.TryLoadAsync(defaultData);
        }

        public async Task SaveCacheBinaryStorageAsync<T>(string cacheName, string cacheDirectory) where T : new()
        {
            var storage = (PluginBinaryStorage<T>)_pluginBinaryStorages.GetOrAdd(
                (cacheName, cacheDirectory, typeof(T)),
                static key => new PluginBinaryStorage<T>(key.Item1, key.Item2));

            await storage.SaveAsync();
        }

        public ValueTask<ImageSource> LoadImageAsync(string path, bool loadFullImage = false, bool cacheImage = true) =>
            ImageLoader.LoadAsync(path, loadFullImage, cacheImage);

        public ValueTask<ImageSource> LoadImageAsync(string path, bool loadFullImage, bool cacheImage, CancellationToken cancellationToken) =>
            ImageLoader.LoadAsync(path, loadFullImage, cacheImage, cancellationToken);

        public Task<bool> UpdatePluginManifestAsync(bool usePrimaryUrlOnly = false, CancellationToken token = default) =>
            PluginsManifest.UpdateManifestAsync(usePrimaryUrlOnly, token);

        public IReadOnlyList<UserPlugin> GetPluginManifest() => PluginsManifest.UserPlugins ?? [];

        public bool PluginModified(string id) => PluginManager.PluginModified(id);

        public Task<bool> UpdatePluginAsync(PluginMetadata pluginMetadata, UserPlugin plugin, string zipFilePath) =>
            PluginManager.UpdatePluginAsync(pluginMetadata, plugin, zipFilePath);

        public bool InstallPlugin(UserPlugin plugin, string zipFilePath) =>
            PluginManager.InstallPlugin(plugin, zipFilePath);

        public Task<bool> UninstallPluginAsync(PluginMetadata pluginMetadata, bool removePluginSettings = false) =>
            PluginManager.UninstallPluginAsync(pluginMetadata, removePluginSettings);

        public long StopwatchLogDebug(string className, string message, Action action, [CallerMemberName] string methodName = "") =>
            Stopwatch.Debug(className, message, action, methodName);

        public Task<long> StopwatchLogDebugAsync(string className, string message, Func<Task> action, [CallerMemberName] string methodName = "") =>
            Stopwatch.DebugAsync(className, message, action, methodName);

        public long StopwatchLogInfo(string className, string message, Action action, [CallerMemberName] string methodName = "") =>
            Stopwatch.Info(className, message, action, methodName);

        public Task<long> StopwatchLogInfoAsync(string className, string message, Func<Task> action, [CallerMemberName] string methodName = "") =>
            Stopwatch.InfoAsync(className, message, action, methodName);

        public bool IsApplicationDarkTheme()
        {
            return ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Dark;
        }

        public event ActualApplicationThemeChangedEventHandler ActualApplicationThemeChanged
        {
            add => _mainVM.ActualApplicationThemeChanged += value;
            remove => _mainVM.ActualApplicationThemeChanged -= value;
        }

        public string GetDataDirectory() => DataLocation.DataDirectory();

        public string GetLogDirectory() => DataLocation.VersionLogDirectory;

        public event EventHandler StringMatcherBehaviorChanged
        {
            add => _settings.StringMatcherBehaviorChanged += value;
            remove => _settings.StringMatcherBehaviorChanged -= value;
        }

        #endregion

        #region Private Methods

        private bool KListener_hookedKeyboardCallback(KeyEvent keyevent, int vkcode, SpecialKeyState state)
        {
            var continueHook = true;
            var handlers = _globalKeyboardHandlersSnapshot;
            for (var i = 0; i < handlers.Length; i++)
            {
                continueHook &= handlers[i]((int)keyevent, vkcode, state);
            }

            return continueHook;
        }

        private void LogBackgroundException(string message, Exception e, [CallerMemberName] string methodName = "")
        {
#if DEBUG
            LogError(ClassName, $"{message}: {e.Demystify()}", methodName);
#else
            LogException(ClassName, message, e, methodName);
#endif
        }

        #endregion
    }
}
