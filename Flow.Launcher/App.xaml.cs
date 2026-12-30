using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Core;
using Flow.Launcher.Core.Configuration;
using Flow.Launcher.Core.ExternalPlugins.Environments;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Core.ImportExport;
using Flow.Launcher.Helper;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.Hotkey;
using Flow.Launcher.Infrastructure.Http;
using Flow.Launcher.Infrastructure.Image;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Infrastructure.DialogJump;
using Flow.Launcher.Infrastructure.Storage;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.SettingPages.ViewModels;
using Flow.Launcher.ShellFolderSearch;
using Flow.Launcher.ViewModel;
using iNKORE.UI.WPF.Modern.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.Threading;

namespace Flow.Launcher
{
    public partial class App : IDisposable, ISingleInstanceApp
    {
        #region Public Properties

        public static IPublicAPI API { get; private set; }
        public static bool LoadingOrExiting => _mainWindow == null || _mainWindow.CanClose;
        internal static bool StartHidden { get; private set; }

        #endregion

        #region Private Fields

        private static readonly string ClassName = nameof(App);

        private static bool _disposed;
        private static Settings _settings;
        private static MainWindow _mainWindow;
        private readonly MainViewModel _mainVM;
        private readonly Internationalization _internationalization;

        // To prevent two disposals running at the same time.
        private static readonly object _disposingLock = new();
        private static readonly object _autoUpdateInitLock = new();
        private static readonly CancellationTokenSource _backgroundUpdatesCts = new();
        private static AutoUpdateScheduler _autoUpdateScheduler;
        private static IdleRestartCoordinator _idleRestartCoordinator;
        private static Updater _autoUpdateTarget;
        private static int _isShuttingDownForRestart;

        #endregion

        #region Constructor

        public App()
        {
            // Do not use bitmap cache since it can cause WPF second window freezing issue
            ShadowAssist.UseBitmapCache = false;

            // Initialize settings
            _settings.WMPInstalled = WindowsMediaPlayerHelper.IsWindowsMediaPlayerInstalled();

            // Configure the dependency injection container
            try
            {
                var services = new ServiceCollection()
                    .AddSingleton(_ => _settings)
                    .AddSingleton(sp => new Updater(
                        sp.GetRequiredService<IPublicAPI>(),
                        Launcher.Properties.Settings.Default.GithubRepo,
                        ShutdownForRestartAsync))
                    .AddSingleton<Portable>()
                    .AddSingleton<IAlphabet, PinyinAlphabet>()
                    .AddSingleton<StringMatcher>()
                    .AddSingleton<Internationalization>()
                    .AddSingleton<IPublicAPI, PublicAPIInstance>()
                    .AddSingleton<Theme>()
                    // Use one instance for main window view model because we only have one main window
                    .AddSingleton<MainViewModel>()
                    // Use one instance for welcome window view model & setting window view model because
                    // pages in welcome window & setting window need to share the same instance and
                    // these two view models do not need to be reset when creating new windows
                    .AddSingleton<WelcomeViewModel>()
                    .AddSingleton<SettingWindowViewModel>()
                    // Use transient instance for setting window page view models because
                    // pages in setting window need to be recreated when setting window is closed
                    .AddTransient<SettingsPaneAboutViewModel>()
                    .AddTransient<SettingsPaneGeneralViewModel>()
                    .AddTransient<SettingsPaneHotkeyViewModel>()
                    .AddTransient<SettingsPanePluginsViewModel>()
                    .AddTransient<SettingsPanePluginStoreViewModel>()
                    .AddTransient<SettingsPaneProxyViewModel>()
                    .AddTransient<SettingsPaneImportExportViewModel>()
                    .AddTransient<SettingsPaneThemeViewModel>()
                    // Use transient instance for dialog view models because
                    // settings will change and we need to recreate them
                    .AddTransient<SelectBrowserViewModel>()
                    .AddTransient<SelectFileManagerViewModel>();
                var serviceProvider = services.BuildServiceProvider();
                Ioc.Default.ConfigureServices(serviceProvider);
            }
            catch (Exception e)
            {
                ShowErrorMsgBoxAndFailFast("Cannot configure dependency injection container, please open new issue in Flow.Launcher", e);
                return;
            }

            // Initialize the public API and Settings first
            try
            {
                API = Ioc.Default.GetRequiredService<IPublicAPI>();
                _settings.Initialize();
                _mainVM = Ioc.Default.GetRequiredService<MainViewModel>();
                _internationalization = Ioc.Default.GetRequiredService<Internationalization>();
            }
            catch (Exception e)
            {
                ShowErrorMsgBoxAndFailFast("Cannot initialize api and settings, please open new issue in Flow.Launcher", e);
                return;
            }
        }

        #endregion

        #region Main

        [STAThread]
        public static void Main()
        {
            if (ShellFolderSearchMenu.HandleLifecycleCommand(Environment.GetCommandLineArgs(), out var cleanupError))
            {
                if (cleanupError != null)
                    Log.Error(nameof(App), $"Failed to remove Windows Explorer folder search menu during uninstall: {cleanupError}");
                return;
            }

            // Start the application as a single instance BEFORE applying pending imports
            // or loading settings, so a second launch can never tear live files from a running instance.
            if (SingleInstance<App>.InitializeAsFirstInstance())
            {
                try
                {
                    try
                    {
                        ImportExportPendingApply.ApplyIfNeeded();
                    }
                    catch (Exception e)
                    {
                        Log.Error(nameof(App), $"Failed to apply pending import package: {e.Message}");
                    }

                    // Initialize settings so that we can get language code
                    try
                    {
                        var storage = new FlowLauncherJsonStorage<Settings>();
                        _settings = storage.Load();
                        _settings.SetStorage(storage);
                    }
                    catch (Exception e)
                    {
                        ShowErrorMsgBoxAndFailFast("Cannot load setting storage, please check local data directory", e);
                        return;
                    }

                    // Initialize system language before changing culture info
                    Internationalization.InitSystemLanguageCode();

                    // Change culture info before application creation to localize WinForm windows
                    if (_settings.Language != Constant.SystemLanguageCode)
                    {
                        Internationalization.ChangeCultureInfo(_settings.Language);
                    }

                    using var application = new App();
                    application.InitializeComponent();
                    application.Run();
                }
                finally
                {
                    SingleInstance<App>.Cleanup();
                }
            }
        }

        #endregion

        #region Fail Fast

        private static void ShowErrorMsgBoxAndFailFast(string message, Exception e)
        {
            // Firstly show users the message
            MessageBox.Show(e.ToString(), message, MessageBoxButton.OK, MessageBoxImage.Error);

            // Flow cannot construct its App instance, so ensure Flow crashes w/ the exception info.
            Environment.FailFast(message, e);
        }

        #endregion

        #region App Events

#pragma warning disable VSTHRD100 // Avoid async void methods

        private async void OnStartup(object sender, StartupEventArgs e)
        {
            await API.StopwatchLogInfoAsync(ClassName, "Startup cost", async () =>
            {
                // Because new message box api uses MessageBoxEx window,
                // if it is created and closed before main window is created, it will cause the application to exit.
                // So set to OnExplicitShutdown to prevent the application from shutting down before main window is created
                Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                // Setup log level before any logging is done
                Log.SetLogLevel(_settings.LogLevel);

                // Update dynamic resources base on settings
                Current.Resources["SettingWindowFont"] = new FontFamily(_settings.SettingWindowFont);
                Current.Resources["ContentControlThemeFontFamily"] = new FontFamily(_settings.SettingWindowFont);

                // Initialize notification system before any notification api is called
                Notification.Install();

                // Enable Win32 dark mode if the system is in dark mode before creating all windows
                Win32Helper.EnableWin32DarkMode(_settings.ColorScheme);
                ThemeColorSchemeHelper.Apply(_settings.ColorScheme);

                // Initialize language before portable clean up since it needs translations
                await _internationalization.InitializeLanguageAsync();
                _mainVM.QueryFilters.RefreshLabels();

                // Clean up after portability update
                Ioc.Default.GetRequiredService<Portable>().PreStartCleanUpAfterPortabilityUpdate();

                API.LogInfo(ClassName, "Begin Flow Launcher startup ----------------------------------------------------");
                API.LogInfo(ClassName, $"Runtime info:{ErrorReporting.RuntimeInfo()}");

                RegisterAppDomainExceptions();
                RegisterDispatcherUnhandledException();
                RegisterTaskSchedulerUnhandledException();

                var commandLineArgs = Environment.GetCommandLineArgs();
                StartHidden = HasStartHiddenArgument(commandLineArgs);
                FolderSearchInvoker.CaptureFromCommandLine(commandLineArgs);

                var imageLoaderTask = ImageLoader.InitializeAsync();

                Http.Proxy = _settings.Proxy;

                await imageLoaderTask;

                _mainWindow = new MainWindow();

                Current.MainWindow = _mainWindow;
                Current.MainWindow.Title = Constant.FlowLauncher;

                if (FolderSearchInvoker.HasPending)
                    FolderSearchInvoker.ShowPendingShell();

                // Initialize Dialog Jump before hotkey mapper since hotkey mapper will register its hotkey
                // Initialize Dialog Jump after main window is created so that it can access main window handle
                DialogJump.InitializeDialogJump();
                DialogJump.SetupDialogJump(_settings.EnableDialogJump);

                // Initialize hotkey mapper instantly after main window is created because
                // it will steal focus from main window which causes window hide
                HotKeyMapper.Initialize();

                // Initialize theme for main window
                Ioc.Default.GetRequiredService<Theme>().ChangeTheme();

                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

                RegisterExitEvents();

                var explorerMenuTitle = Localize.searchWithFlowLauncher();
                _ = Task.Run(() =>
                {
                    try
                    {
                        AutoStartup();
                    }
                    catch (Exception e)
                    {
                        API.LogException(ClassName, "Background AutoStartup check failed", e);
                    }

                    try
                    {
                        SyncExplorerFolderContextMenu(explorerMenuTitle);
                    }
                    catch (Exception e)
                    {
                        API.LogException(ClassName, "Background Explorer context menu sync failed", e);
                    }
                });
                AutoUpdates();

                API.LogInfo(ClassName, "End Flow Launcher startup ------------------------------------------------------");

                // Warm up plugin manifest in background so startup/first frame never waits on network I/O.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await API.UpdatePluginManifestAsync(token: _backgroundUpdatesCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (Exception ex)
                    {
                        API.LogException(ClassName, "Background plugin manifest update failed", ex);
                    }
                });

                _ = API.StopwatchLogInfoAsync(ClassName, "Startup cost", async () =>
                {
                    API.LogInfo(ClassName, "Begin plugin initialization ----------------------------------------------------");

                    AbstractPluginEnvironment.PreStartPluginExecutablePathUpdate(_settings);

                    PluginManager.LoadPlugins(_settings.PluginSettings);

                    await PluginManager.InitializePluginsAsync(_mainVM);

                    // Refresh the history results after plugins are initialized so that we can parse the absolute icon paths
                    _mainVM.RefreshLastOpenedHistoryResults();

                    // Refresh home page after plugins are initialized because users may open main window during plugin initialization
                    // And home page is created without full plugin list
                    if (_settings.ShowHomePage && _mainVM.QueryResultsSelected() && string.IsNullOrEmpty(_mainVM.QueryText))
                    {
                        _mainVM.QueryResults();
                    }

                    AutoPluginUpdates();

                    FolderSearchInvoker.NotifyPluginsReady();

                    // Save all settings since we possibly update the plugin environment paths
                    API.SaveAppAllSettings();

                    API.LogInfo(ClassName, "End plugin initialization ------------------------------------------------------");
                });
            });
        }

#pragma warning restore VSTHRD100 // Avoid async void methods

        /// <summary>
        /// Check startup only for Release
        /// </summary>
        [Conditional("RELEASE")]
        private static void AutoStartup()
        {
            // we try to enable auto-startup on first launch, or reenable if it was removed
            // but the user still has the setting set
            if (_settings.StartFlowLauncherOnSystemStartup)
            {
                try
                {
                    Helper.AutoStartup.CheckIsEnabled(_settings.UseLogonTaskForStartup);
                }
                catch (Exception e)
                {
                    // but if it fails (permissions, etc) then don't keep retrying
                    // this also gives the user a visual indication in the Settings widget
                    _settings.StartFlowLauncherOnSystemStartup = false;
                    _settings.Save();
                    if (!LoadingOrExiting)
                        API.ShowMsgError(Localize.setAutoStartFailed(), e.Message);
                }
            }
        }

        private static void SyncExplorerFolderContextMenu(string menuTitle)
        {
            try
            {
                ShellFolderSearchMenu.Sync(
                    _settings.EnableExplorerFolderContextMenu,
                    menuTitle);
            }
            catch (Exception e)
            {
                _settings.EnableExplorerFolderContextMenu = false;
                _settings.Save();
                API.LogException(ClassName, "Failed to update Windows Explorer folder search menu", e);
                if (!LoadingOrExiting)
                    API.ShowMsgError(Localize.explorerFolderContextMenuFailed(), e.Message);
            }
        }

        internal static bool HasStartHiddenArgument(string[] args)
        {
            if (args == null)
                return false;

            foreach (var arg in args)
            {
                if (string.Equals(arg, Updater.StartHiddenArgument, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        [Conditional("RELEASE")]
        private static void AutoUpdates()
        {
            CancellationToken token;
            try
            {
                token = _backgroundUpdatesCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            lock (_autoUpdateInitLock)
            {
                if (_autoUpdateScheduler == null)
                {
                    var updater = Ioc.Default.GetRequiredService<Updater>();
                    _autoUpdateTarget = updater;

                    _idleRestartCoordinator = new IdleRestartCoordinator(
                        isAutoUpdateEnabled: () => _settings != null && _settings.AutoUpdates,
                        isSafeToRestart: IsSafeForSilentUpdateRestart,
                        performRestart: version => PerformSilentUpdateRestart(updater, version),
                        shutdownToken: token,
                        logError: (msg, ex) => API?.LogException(ClassName, msg, ex));

                    _autoUpdateScheduler = new AutoUpdateScheduler(
                        checkAsync: ct => updater.CheckAndApplyUpdateAsync(silentUpdate: true, cancellationToken: ct),
                        shutdownToken: token,
                        logError: (msg, ex) => API?.LogException(ClassName, msg, ex));

                    updater.UpdateReadyForRestart += OnUpdateReadyForRestart;
                }
            }

            SyncAutoUpdates(runImmediately: false);
        }

        private static void OnUpdateReadyForRestart(object sender, string version)
        {
            if (_settings != null && _settings.AutoUpdates)
            {
                _idleRestartCoordinator?.Arm(version);
            }
        }

        internal static void SyncAutoUpdates(bool runImmediately = false)
        {
            if (_autoUpdateScheduler == null)
                return;

            if (_settings != null && _settings.AutoUpdates)
            {
                _autoUpdateScheduler.SetEnabled(true, runImmediatelyWhenEnabled: runImmediately);
                var pendingVersion = _autoUpdateTarget?.PendingRestartVersion;
                if (!string.IsNullOrEmpty(pendingVersion))
                {
                    _idleRestartCoordinator?.Arm(pendingVersion);
                }
            }
            else
            {
                _autoUpdateScheduler.SetEnabled(false);
                _idleRestartCoordinator?.Disarm();
            }
        }

        internal static bool IsSafeForSilentUpdateRestart()
        {
            var app = Current;
            var dispatcher = app?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return false;

            try
            {
                return dispatcher.CheckAccess()
                    ? EvaluateSafeRestartOnUiThread(app)
                    : dispatcher.Invoke(() => EvaluateSafeRestartOnUiThread(app));
            }
            catch (TaskCanceledException)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static bool EvaluateSafeRestartOnUiThread(Application app)
        {
            var mainVm = Ioc.Default.GetService<MainViewModel>();
            var mainWindow = _mainWindow;

            var hasOtherVisibleOrDisabledWpfWindows = false;
            var knownWpfHandles = new HashSet<nint>();
            var mainHwnd = mainWindow != null ? new WindowInteropHelper(mainWindow).Handle : nint.Zero;
            if (mainHwnd != nint.Zero)
            {
                knownWpfHandles.Add(mainHwnd);
            }

            if (app != null)
            {
                foreach (Window window in app.Windows)
                {
                    var hwnd = new WindowInteropHelper(window).Handle;
                    if (hwnd != nint.Zero)
                    {
                        knownWpfHandles.Add(hwnd);
                    }

                    if (!ReferenceEquals(window, mainWindow) && (window.IsVisible || !window.IsEnabled))
                    {
                        hasOtherVisibleOrDisabledWpfWindows = true;
                        break;
                    }
                }
            }

            var hasOpenWinForms = System.Windows.Forms.Application.OpenForms.Count > 0;
            var hasVisibleThreadModalWindow = mainHwnd != nint.Zero &&
                Win32Helper.HasVisibleThreadModalWindow(mainHwnd, knownWpfHandles);

            return EvaluateSafeRestartState(
                loadingOrExiting: LoadingOrExiting,
                hasMainWindow: mainWindow != null,
                autoUpdatesEnabled: _settings != null && _settings.AutoUpdates,
                isHoldingFolderSearchOpen: FolderSearchInvoker.IsHoldingWindowOpen,
                hasProgressOperations: ProgressBoxEx.HasActiveOperations,
                hasPluginInstallerOperations: PluginInstaller.HasActiveOperations,
                hasImportExportOperations: ImportExportService.HasActiveOperations,
                hasActiveTrackerOperations: ActiveOperationTracker.HasActiveOperations,
                isUpdateInProgress: _autoUpdateTarget?.IsUpdateInProgress ?? false,
                isTrayContextMenuOpen: mainWindow?.IsTrayContextMenuOpen ?? false,
                isHideOnLostFocusSuspended: mainWindow?.IsHideOnLostFocusSuspended ?? false,
                isMainWindowEnabled: mainWindow?.IsEnabled ?? false,
                isMainWindowVisible: mainWindow?.Visibility == Visibility.Visible,
                mainWindowVisibilityStatus: mainVm?.MainWindowVisibilityStatus ?? true,
                externalPreviewVisible: mainVm?.ExternalPreviewVisible ?? false,
                hasMainViewModel: mainVm != null,
                hasOtherVisibleOrDisabledWpfWindows: hasOtherVisibleOrDisabledWpfWindows,
                hasOpenWinForms: hasOpenWinForms,
                hasVisibleThreadModalWindow: hasVisibleThreadModalWindow);
        }

        internal static bool EvaluateSafeRestartState(
            bool loadingOrExiting,
            bool hasMainWindow,
            bool autoUpdatesEnabled,
            bool isHoldingFolderSearchOpen,
            bool hasProgressOperations,
            bool hasPluginInstallerOperations,
            bool hasImportExportOperations,
            bool hasActiveTrackerOperations,
            bool isUpdateInProgress,
            bool isTrayContextMenuOpen,
            bool isHideOnLostFocusSuspended,
            bool isMainWindowEnabled,
            bool isMainWindowVisible,
            bool mainWindowVisibilityStatus,
            bool externalPreviewVisible,
            bool hasMainViewModel,
            bool hasOtherVisibleOrDisabledWpfWindows,
            bool hasOpenWinForms,
            bool hasVisibleThreadModalWindow)
        {
            if (loadingOrExiting || !hasMainWindow || !autoUpdatesEnabled)
                return false;

            if (isHoldingFolderSearchOpen
                || hasProgressOperations
                || hasPluginInstallerOperations
                || hasImportExportOperations
                || hasActiveTrackerOperations
                || isUpdateInProgress)
            {
                return false;
            }

            if (isTrayContextMenuOpen || isHideOnLostFocusSuspended || !isMainWindowEnabled)
                return false;

            if (!hasMainViewModel
                || mainWindowVisibilityStatus
                || externalPreviewVisible
                || isMainWindowVisible)
            {
                return false;
            }

            if (hasOtherVisibleOrDisabledWpfWindows || hasOpenWinForms || hasVisibleThreadModalWindow)
                return false;

            return true;
        }

        internal static async Task ShutdownForRestartAsync()
        {
            if (Interlocked.Exchange(ref _isShuttingDownForRestart, 1) != 0)
                return;

            var app = Current;
            var dispatcher = app?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess() && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                await dispatcher.InvokeAsync(ShutdownForRestartCoreAsync).Task.Unwrap().ConfigureAwait(false);
                return;
            }

            await ShutdownForRestartCoreAsync().ConfigureAwait(false);
        }

        private static async Task ShutdownForRestartCoreAsync()
        {
            API?.LogInfo(ClassName, "Shutting down Flow Launcher gracefully for restart");
            _mainWindow?.PrepareForRestart();
            API?.SaveAppAllSettings();
            _autoUpdateTarget?.SyncPortableDataForPendingRestart(silentMode: true);
            await PluginManager.DisposePluginsAsync().ConfigureAwait(false);
            Notification.Uninstall();

            var app = Current;
            var dispatcher = app?.Dispatcher;
            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                await dispatcher.InvokeAsync(() => app.Shutdown());
            }
            else
            {
                app?.Shutdown();
            }
        }

        private static bool PerformSilentUpdateRestart(Updater updater, string version)
        {
            if (!updater.CanSquirrelRestart())
            {
                API?.LogInfo(ClassName, $"Skipping silent restart for update {version}: Squirrel Update.exe is not present.");
                return true;
            }

            var app = Current;
            var dispatcher = app?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return true;

            try
            {
                return dispatcher.Invoke(() =>
                {
                    if (!EvaluateSafeRestartOnUiThread(app))
                        return false;

                    var restarted = updater.TrySilentRestartForPendingUpdate();
                    if (restarted)
                    {
                        API?.LogInfo(ClassName, $"Silently restarting Flow Launcher to apply update {version}...");
                        return true;
                    }

                    if (!updater.CanSquirrelRestart())
                    {
                        API?.LogInfo(ClassName, $"Skipping silent restart for update {version}: Squirrel Update.exe is not present.");
                        return true;
                    }

                    API?.LogInfo(ClassName, $"Deferring silent restart for update {version}: pending update state changed.");
                    return false;
                });
            }
            catch (TaskCanceledException)
            {
                return true;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        [Conditional("RELEASE")]
        private static void AutoPluginUpdates()
        {
            _ = Task.Run(async () =>
            {
                if (_settings.AutoUpdatePlugins)
                {
                    CancellationToken token;
                    try
                    {
                        token = _backgroundUpdatesCts.Token;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }

                    // check plugin updates every 5 hour
                    using var timer = new PeriodicTimer(TimeSpan.FromHours(5));
                    try
                    {
                        await PluginInstaller.CheckForPluginUpdatesAsync(async (plugins) =>
                        {
                            token.ThrowIfCancellationRequested();
                            var eligiblePlugins = plugins?
                                .Where(p => p != null &&
                                            !PluginManager.IsBundledOrPreinstalledPlugin(p.PluginExistingMetadata) &&
                                            !PluginManager.IsBundledPluginId(p.ID))
                                .ToList();
                            if (eligiblePlugins is not { Count: > 0 })
                                return;

                            await Current.Dispatcher.InvokeAsync(async () =>
                            {
                                var pluginUpdateWindow = new PluginUpdateWindow(eligiblePlugins);
                                if (pluginUpdateWindow.ShowDialog() is true)
                                {
                                    await pluginUpdateWindow.UpdatePluginsAsync();
                                }
                            }).Task.Unwrap();
                        }, token: token);

                        while (await timer.WaitForNextTickAsync(token))
                            await PluginInstaller.CheckForPluginUpdatesAsync(async (plugins) =>
                            {
                                token.ThrowIfCancellationRequested();
                                var eligiblePlugins = plugins?
                                    .Where(p => p != null &&
                                                !PluginManager.IsBundledOrPreinstalledPlugin(p.PluginExistingMetadata) &&
                                                !PluginManager.IsBundledPluginId(p.ID))
                                    .ToList();
                                if (eligiblePlugins is not { Count: > 0 })
                                    return;

                                await Current.Dispatcher.InvokeAsync(async () =>
                                {
                                    var pluginUpdateWindow = new PluginUpdateWindow(eligiblePlugins);
                                    if (pluginUpdateWindow.ShowDialog() is true)
                                    {
                                        await pluginUpdateWindow.UpdatePluginsAsync();
                                    }
                                }).Task.Unwrap();
                            }, token: token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when application is shutting down
                    }
                    catch (ObjectDisposedException)
                    {
                        // Expected when application is shutting down
                    }
                }
            });
        }

        #endregion

        #region Register Events

        private void RegisterExitEvents()
        {
            AppDomain.CurrentDomain.ProcessExit += (s, e) =>
            {
                API.LogInfo(ClassName, "Process Exit");
                Dispose();
            };

            Current.Exit += (s, e) =>
            {
                API.LogInfo(ClassName, "Application Exit");
                Dispose();
            };

            Current.SessionEnding += (s, e) =>
            {
                API.LogInfo(ClassName, "Session Ending");
                Dispose();
            };
        }

        private void RegisterDispatcherUnhandledException()
        {
            DispatcherUnhandledException += ErrorReporting.DispatcherUnhandledException;
        }

        /// <summary>
        /// Let exception throw as normal is better for Debug
        /// </summary>
        [Conditional("RELEASE")]
        private static void RegisterAppDomainExceptions()
        {
            AppDomain.CurrentDomain.UnhandledException += ErrorReporting.UnhandledException;
        }

        /// <summary>
        /// Let exception throw as normal is better for Debug
        /// </summary>
        private static void RegisterTaskSchedulerUnhandledException()
        {
            TaskScheduler.UnobservedTaskException += ErrorReporting.TaskSchedulerUnobservedTaskException;
        }

        #endregion

        #region IDisposable

        protected virtual void Dispose(bool disposing)
        {
            // Prevent two disposes at the same time.
            lock (_disposingLock)
            {
                if (!disposing)
                {
                    return;
                }

                if (_disposed)
                {
                    return;
                }

                // If we call Environment.Exit(0), the application dispose will be called before _mainWindow.Close()
                // Accessing _mainWindow?.Dispatcher will cause the application stuck
                // So here we need to check it and just return so that we will not acees _mainWindow?.Dispatcher
                if (_mainWindow != null && !_mainWindow.CanClose)
                {
                    return;
                }

                _disposed = true;
            }

            API.StopwatchLogInfo(ClassName, "Dispose cost", () =>
            {
                API.LogInfo(ClassName, "Begin Flow Launcher dispose ----------------------------------------------------");

                if (disposing)
                {
                    SingleInstance<App>.Cleanup();

                    if (_autoUpdateTarget != null &&
                        !string.IsNullOrEmpty(_autoUpdateTarget.PendingRestartVersion) &&
                        !_autoUpdateTarget.IsPortableDataSyncedForPendingRestart)
                    {
                        API?.SaveAppAllSettings();
                        _autoUpdateTarget.SyncPortableDataForPendingRestart(silentMode: true);
                    }

                    if (_autoUpdateTarget != null)
                        _autoUpdateTarget.UpdateReadyForRestart -= OnUpdateReadyForRestart;
                    _idleRestartCoordinator?.Dispose();
                    _autoUpdateScheduler?.Dispose();
                    _backgroundUpdatesCts.Cancel();
                    _backgroundUpdatesCts.Dispose();
                    // Dispose needs to be called on the main Windows thread,
                    // since some resources owned by the thread need to be disposed.
                    _mainWindow?.Dispatcher.Invoke(_mainWindow.Dispose);
                    _mainVM?.Dispose();
                    DialogJump.Dispose();
                    GlobalHotkey.DisposeHook();
                    _internationalization.Dispose();
                }

                API.LogInfo(ClassName, "End Flow Launcher dispose ----------------------------------------------------");
            });
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        #endregion

        #region ISingleInstanceApp

        public void OnSecondAppStarted(string[] args)
        {
            if (HasStartHiddenArgument(args))
                return;

            if (FolderSearchCommand.TryGetFolder(args, out var folderPath))
            {
                FolderSearchInvoker.Request(folderPath);
                return;
            }

            API.ShowMainWindow();
        }

        #endregion
    }
}
