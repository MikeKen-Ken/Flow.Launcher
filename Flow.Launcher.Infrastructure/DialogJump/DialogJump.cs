using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Infrastructure.DialogJump.Models;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using NHotkey;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using System.Collections.Concurrent;

namespace Flow.Launcher.Infrastructure.DialogJump
{
    public static class DialogJump
    {
        #region Public Properties

        public static Func<nint, Task> ShowDialogJumpWindowAsync { get; set; } = null;

        public static Action UpdateDialogJumpWindow { get; set; } = null;

        public static Action ResetDialogJumpWindow { get; set; } = null;

        public static Action HideDialogJumpWindow { get; set; } = null;

        public static DialogJumpWindowPositions DialogJumpWindowPosition { get; private set; }

        public static DialogJumpExplorerPair WindowsDialogJumpExplorer { get; } = new()
        {
            Metadata = new()
            {
                ID = "298b197c08a24e90ab66ac060ee2b6b8", // ID is for calculating the hash id of the Dialog Jump pairs
                Disabled = false // Disabled is for enabling the Windows DialogJump explorers & dialogs
            },
            Plugin = new WindowsExplorer()
        };

        public static DialogJumpDialogPair WindowsDialogJumpDialog { get; } = new()
        {
            Metadata = new()
            {
                ID = "a4a113dc51094077ab4abb391e866c7b", // ID is for calculating the hash id of the Dialog Jump pairs
                Disabled = false // Disabled is for enabling the Windows DialogJump explorers & dialogs
            },
            Plugin = new WindowsDialog()
        };

        #endregion

        #region Private Fields

        private static readonly string ClassName = nameof(DialogJump);

        private static readonly Settings _settings = Ioc.Default.GetRequiredService<Settings>();

        private static HWND _mainWindowHandle = HWND.Null;

        private static readonly ConcurrentDictionary<DialogJumpExplorerPair, IDialogJumpExplorerWindow> _dialogJumpExplorers = new();

        private static DialogJumpExplorerPair _lastExplorer = null;
        private static readonly Lock _lastExplorerLock = new();

        private static readonly ConcurrentDictionary<DialogJumpDialogPair, IDialogJumpDialogWindow> _dialogJumpDialogs = new();

        private static IDialogJumpDialogWindow _dialogWindow = null;
        private static readonly Lock _dialogWindowLock = new();

        private static HWINEVENTHOOK _foregroundChangeHook = HWINEVENTHOOK.Null;
        private static HWINEVENTHOOK _locationChangeHook = HWINEVENTHOOK.Null;
        private static HWINEVENTHOOK _destroyChangeHook = HWINEVENTHOOK.Null;
        private static HWINEVENTHOOK _hideChangeHook = HWINEVENTHOOK.Null;
        private static HWINEVENTHOOK _dialogEndChangeHook = HWINEVENTHOOK.Null;

        private static readonly WINEVENTPROC _fgProc = ForegroundChangeCallback;
        private static readonly WINEVENTPROC _locProc = LocationChangeCallback;
        private static readonly WINEVENTPROC _desProc = DestroyChangeCallback;
        private static readonly WINEVENTPROC _hideProc = HideChangeCallback;
        private static readonly WINEVENTPROC _dialogEndProc = DialogEndChangeCallback;

        private static DispatcherTimer _dragMoveTimer = null;

        // A list of all file dialog windows that are auto switched already
        private static readonly List<HWND> _autoSwitchedDialogs = [];
        private static readonly Lock _autoSwitchedDialogsLock = new();

        private static HWINEVENTHOOK _moveSizeHook = HWINEVENTHOOK.Null;
        private static readonly Lock _moveSizeHookLock = new();
        private static readonly Lock _winEventHookLock = new();
        private static readonly WINEVENTPROC _moveProc = MoveSizeCallBack;

        private static readonly SemaphoreSlim _foregroundChangeLock = new(1, 1);
        private static readonly SemaphoreSlim _navigationLock = new(1, 1);
        private static readonly TimeSpan DispatcherHookTimeout = TimeSpan.FromSeconds(1);
        private static CancellationTokenSource _disposeCts = new();
        private static long _foregroundEventVersion;
        private static long _hookStateVersion;

        private static bool _initialized = false;
        private static volatile bool _enabled = false;

        #endregion

        #region Initialize & Setup

        public static void InitializeDialogJump()
        {
            if (_initialized) return;

            if (_disposeCts.IsCancellationRequested)
            {
                _disposeCts.Dispose();
                _disposeCts = new CancellationTokenSource();
            }

            // Initialize preinstalled Dialog Jump explorers & dialogs
            _dialogJumpExplorers.TryAdd(WindowsDialogJumpExplorer, null);
            _dialogJumpDialogs.TryAdd(WindowsDialogJumpDialog, null);

            // Initialize main window handle
            _mainWindowHandle = Win32Helper.GetMainWindowHandle();

            // Initialize timer
            _dragMoveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            _dragMoveTimer.Tick += (s, e) => InvokeUpdateDialogJumpWindow();

            // Initialize Dialog Jump window position
            DialogJumpWindowPosition = _settings.DialogJumpWindowPosition;

            _initialized = true;
        }

        public static void InitializeDialogJumpPlugin(PluginPair pair)
        {
            // Add Dialog Jump explorers & dialogs
            if (pair.Plugin is IDialogJumpExplorer explorer)
            {
                var dialogJumpExplorer = new DialogJumpExplorerPair
                {
                    Plugin = explorer,
                    Metadata = pair.Metadata
                };
                _dialogJumpExplorers.TryAdd(dialogJumpExplorer, null);
            }
            if (pair.Plugin is IDialogJumpDialog dialog)
            {
                var dialogJumpDialog = new DialogJumpDialogPair
                {
                    Plugin = dialog,
                    Metadata = pair.Metadata
                };
                _dialogJumpDialogs.TryAdd(dialogJumpDialog, null);
            }
        }

        public static void SetupDialogJump(bool enabled)
        {
            if (enabled)
            {
                var version = Interlocked.Increment(ref _hookStateVersion);
                RunOnHookDispatcherSync(() => EnableWinEvents(version), DispatcherHookTimeout);

                if (_enabled)
                {
                    // Check if there are explorer windows and get the topmost one off the UI thread
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            if (_enabled && RefreshLastExplorer(requireEnabled: true))
                            {
                                Log.Debug(ClassName, $"Explorer window found");
                            }
                        }
                        catch (System.Exception)
                        {
                            // Ignored
                        }
                    });
                }
            }
            else
            {
                _enabled = false;
                var version = Interlocked.Increment(ref _hookStateVersion);
                RunOnHookDispatcherSync(() => UnhookWinEvents(version), DispatcherHookTimeout);
                UnhookMoveSizeHook();

                // Remove explorer windows
                lock (_lastExplorerLock)
                {
                    foreach (var explorer in _dialogJumpExplorers.Keys)
                    {
                        if (_dialogJumpExplorers.TryGetValue(explorer, out var oldExplorerWindow))
                        {
                            _dialogJumpExplorers[explorer] = null;
                            oldExplorerWindow?.Dispose();
                        }
                    }
                    _lastExplorer = null;
                }

                // Remove dialog window handle
                var dialogWindowExists = false;
                lock (_dialogWindowLock)
                {
                    if (_dialogWindow != null)
                    {
                        _dialogWindow = null;
                        dialogWindowExists = true;
                    }
                }

                // Remove dialog windows
                foreach (var dialog in _dialogJumpDialogs.Keys)
                {
                    if (_dialogJumpDialogs.TryGetValue(dialog, out var oldDialogWindow))
                    {
                        _dialogJumpDialogs[dialog] = null;
                        oldDialogWindow?.Dispose();
                    }
                }

                // Remove auto switched dialogs
                lock (_autoSwitchedDialogsLock)
                {
                    _autoSwitchedDialogs.Clear();
                }

                // Stop drag move timer
                StopDragMoveTimer();

                // Reset Dialog Jump window
                if (dialogWindowExists)
                {
                    InvokeResetDialogJumpWindow();
                }
            }
        }

        private static bool RefreshLastExplorer(bool requireEnabled = false)
        {
            var found = false;

            lock (_lastExplorerLock)
            {
                if (requireEnabled && !_enabled)
                    return false;

                // Enum windows from the top to the bottom
                PInvoke.EnumWindows((hWnd, _) =>
                {
                    if (requireEnabled && !_enabled)
                        return false;

                    foreach (var explorer in _dialogJumpExplorers.Keys)
                    {
                        if (PublicApi.Instance.PluginModified(explorer.Metadata.ID) || // Plugin is modified
                            explorer.Metadata.Disabled) continue; // Plugin is disabled

                        var explorerWindow = explorer.Plugin.CheckExplorerWindow(hWnd);
                        if (explorerWindow != null)
                        {
                            if (requireEnabled && !_enabled)
                            {
                                explorerWindow.Dispose();
                                return false;
                            }

                            if (_dialogJumpExplorers.TryGetValue(explorer, out var oldExplorerWindow) &&
                                !ReferenceEquals(oldExplorerWindow, explorerWindow))
                            {
                                oldExplorerWindow?.Dispose();
                            }
                            _dialogJumpExplorers[explorer] = explorerWindow;
                            _lastExplorer = explorer;
                            found = true;
                            return false;
                        }
                    }

                    // If we reach here, it means that the window is not a file explorer
                    return true;
                }, IntPtr.Zero);
            }

            return found;
        }

        #endregion

        #region Active Explorer

        public static string GetActiveExplorerPath()
        {
            lock (_lastExplorerLock)
            {
                if (!RefreshLastExplorer() ||
                    _lastExplorer == null ||
                    !_dialogJumpExplorers.TryGetValue(_lastExplorer, out var explorer) ||
                    explorer == null)
                {
                    return string.Empty;
                }

                return explorer.GetExplorerPath() ?? string.Empty;
            }
        }

        #endregion

        #region Events

        #region Invoke Property Events

        private static async Task InvokeShowDialogJumpWindowAsync(bool dialogWindowChanged)
        {
            // Show Dialog Jump window
            if (_settings.ShowDialogJumpWindow)
            {
                // Save Dialog Jump window position for one file dialog
                if (dialogWindowChanged)
                {
                    DialogJumpWindowPosition = _settings.DialogJumpWindowPosition;
                }

                // Call show Dialog Jump window
                IDialogJumpDialogWindow dialogWindow;
                lock (_dialogWindowLock)
                {
                    dialogWindow = _dialogWindow;
                }
                if (dialogWindow != null && ShowDialogJumpWindowAsync != null)
                {
                    await ShowDialogJumpWindowAsync.Invoke(dialogWindow.Handle).ConfigureAwait(false);
                }

                // Hook move size event if Dialog Jump window is under dialog & dialog window changed
                if (DialogJumpWindowPosition == DialogJumpWindowPositions.UnderDialog)
                {
                    if (dialogWindowChanged)
                    {
                        HWND dialogWindowHandle = HWND.Null;
                        lock (_dialogWindowLock)
                        {
                            if (_dialogWindow != null)
                            {
                                dialogWindowHandle = new(_dialogWindow.Handle);
                            }
                        }

                        if (dialogWindowHandle == HWND.Null) return;

                        // Call _moveProc when the window is moved or resized (marshals to UI thread & locks internally)
                        await SetMoveProcAsync(dialogWindowHandle).ConfigureAwait(false);
                    }
                }
            }

            static unsafe Task SetMoveProcAsync(HWND handle)
            {
                void InstallHook()
                {
                    lock (_moveSizeHookLock)
                    {
                        bool isActiveDialog;
                        lock (_dialogWindowLock)
                        {
                            isActiveDialog = _dialogWindow != null && _dialogWindow.Handle == handle;
                        }

                        if (!_enabled || !isActiveDialog)
                            return;

                        if (!_moveSizeHook.IsNull)
                        {
                            PInvoke.UnhookWinEvent(_moveSizeHook);
                            _moveSizeHook = HWINEVENTHOOK.Null;
                        }

                        uint processId;
                        var threadId = PInvoke.GetWindowThreadProcessId(handle, &processId);
                        _moveSizeHook = PInvoke.SetWinEventHook(
                            PInvoke.EVENT_SYSTEM_MOVESIZESTART,
                            PInvoke.EVENT_SYSTEM_MOVESIZEEND,
                            PInvoke.GetModuleHandle((PCWSTR)null),
                            _moveProc,
                            processId,
                            threadId,
                            PInvoke.WINEVENT_OUTOFCONTEXT);
                    }
                }

                return RunOnUiDispatcherAsync(InstallHook, DispatcherHookTimeout);
            }
        }

        private static void InvokeUpdateDialogJumpWindow()
        {
            var dispatcher = _dragMoveTimer?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                _ = dispatcher.BeginInvoke(() => UpdateDialogJumpWindow?.Invoke());
                return;
            }

            UpdateDialogJumpWindow?.Invoke();
        }

        private static void InvokeResetDialogJumpWindow()
        {
            lock (_dialogWindowLock)
            {
                _dialogWindow = null;
            }

            // Detach per-dialog tracking hooks when no file dialog is active
            UnhookDialogTrackingHooks();

            // Unhook move size event
            UnhookMoveSizeHook();

            var dispatcher = _dragMoveTimer?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                _ = dispatcher.BeginInvoke(() =>
                {
                    ResetDialogJumpWindow?.Invoke();
                    _dragMoveTimer?.Stop();
                });
                return;
            }

            // Reset Dialog Jump window
            ResetDialogJumpWindow?.Invoke();

            // Stop drag move timer
            _dragMoveTimer?.Stop();
        }

        private static async Task EnsureDialogTrackingHooksAsync()
        {
            if (!_enabled)
                return;

            await RunOnUiDispatcherAsync(EnsureDialogTrackingHooksCore, DispatcherHookTimeout).ConfigureAwait(false);
        }

        private static void EnsureDialogTrackingHooksCore()
        {
            lock (_winEventHookLock)
            {
                bool hasActiveDialog;
                lock (_dialogWindowLock)
                {
                    hasActiveDialog = _dialogWindow != null;
                }

                if (!_enabled || !hasActiveDialog)
                    return;

                if (_locationChangeHook.IsNull)
                {
                    _locationChangeHook = PInvoke.SetWinEventHook(
                        PInvoke.EVENT_OBJECT_LOCATIONCHANGE,
                        PInvoke.EVENT_OBJECT_LOCATIONCHANGE,
                        PInvoke.GetModuleHandle((PCWSTR)null),
                        _locProc,
                        0,
                        0,
                        PInvoke.WINEVENT_OUTOFCONTEXT);
                }

                if (_destroyChangeHook.IsNull)
                {
                    _destroyChangeHook = PInvoke.SetWinEventHook(
                        PInvoke.EVENT_OBJECT_DESTROY,
                        PInvoke.EVENT_OBJECT_DESTROY,
                        PInvoke.GetModuleHandle((PCWSTR)null),
                        _desProc,
                        0,
                        0,
                        PInvoke.WINEVENT_OUTOFCONTEXT);
                }

                if (_hideChangeHook.IsNull)
                {
                    _hideChangeHook = PInvoke.SetWinEventHook(
                        PInvoke.EVENT_OBJECT_HIDE,
                        PInvoke.EVENT_OBJECT_HIDE,
                        PInvoke.GetModuleHandle((PCWSTR)null),
                        _hideProc,
                        0,
                        0,
                        PInvoke.WINEVENT_OUTOFCONTEXT);
                }
            }
        }

        private static Task UnhookDialogTrackingHooksAsync()
        {
            return RunOnUiDispatcherAsync(UnhookDialogTrackingHooksCore, DispatcherHookTimeout);
        }

        private static void UnhookDialogTrackingHooks()
        {
            RunOnHookDispatcherSync(UnhookDialogTrackingHooksCore, DispatcherHookTimeout);
        }

        private static void UnhookDialogTrackingHooksCore()
        {
            lock (_winEventHookLock)
            {
                UnhookDialogTrackingHooksLocked();
            }
        }

        private static void UnhookDialogTrackingHooksLocked()
        {
            if (!_locationChangeHook.IsNull)
            {
                PInvoke.UnhookWinEvent(_locationChangeHook);
                _locationChangeHook = HWINEVENTHOOK.Null;
            }
            if (!_destroyChangeHook.IsNull)
            {
                PInvoke.UnhookWinEvent(_destroyChangeHook);
                _destroyChangeHook = HWINEVENTHOOK.Null;
            }
            if (!_hideChangeHook.IsNull)
            {
                PInvoke.UnhookWinEvent(_hideChangeHook);
                _hideChangeHook = HWINEVENTHOOK.Null;
            }
        }

        private static void EnableWinEvents(long expectedVersion)
        {
            lock (_winEventHookLock)
            {
                if (_enabled || Volatile.Read(ref _hookStateVersion) != expectedVersion)
                    return;

                // Unhook any leftover events before installing global hooks
                UnhookWinEventsLocked();

                // Only keep foreground + dialog-end hooks active globally;
                // location/destroy/hide hooks are attached on-demand when a file dialog is active.
                _foregroundChangeHook = PInvoke.SetWinEventHook(
                    PInvoke.EVENT_SYSTEM_FOREGROUND,
                    PInvoke.EVENT_SYSTEM_FOREGROUND,
                    PInvoke.GetModuleHandle((PCWSTR)null),
                    _fgProc,
                    0,
                    0,
                    PInvoke.WINEVENT_OUTOFCONTEXT);
                _dialogEndChangeHook = PInvoke.SetWinEventHook(
                    PInvoke.EVENT_SYSTEM_DIALOGEND,
                    PInvoke.EVENT_SYSTEM_DIALOGEND,
                    PInvoke.GetModuleHandle((PCWSTR)null),
                    _dialogEndProc,
                    0,
                    0,
                    PInvoke.WINEVENT_OUTOFCONTEXT);

                if (_foregroundChangeHook.IsNull || _dialogEndChangeHook.IsNull)
                {
                    UnhookWinEventsLocked();
                    Log.Error(ClassName, "Failed to enable DialogJump");
                    return;
                }

                _enabled = true;
            }
        }

        private static void UnhookWinEvents()
        {
            lock (_winEventHookLock)
            {
                if (_enabled)
                    return;

                UnhookWinEventsLocked();
            }
        }

        private static void UnhookWinEvents(long expectedVersion)
        {
            lock (_winEventHookLock)
            {
                if (_enabled || Volatile.Read(ref _hookStateVersion) != expectedVersion)
                    return;

                UnhookWinEventsLocked();
            }
        }

        private static void UnhookWinEventsLocked()
        {
            if (!_foregroundChangeHook.IsNull)
            {
                PInvoke.UnhookWinEvent(_foregroundChangeHook);
                _foregroundChangeHook = HWINEVENTHOOK.Null;
            }
            UnhookDialogTrackingHooksLocked();
            if (!_dialogEndChangeHook.IsNull)
            {
                PInvoke.UnhookWinEvent(_dialogEndChangeHook);
                _dialogEndChangeHook = HWINEVENTHOOK.Null;
            }
        }

        private static void UnhookMoveSizeHook()
        {
            static void UnhookCore()
            {
                lock (_moveSizeHookLock)
                {
                    if (!_moveSizeHook.IsNull)
                    {
                        PInvoke.UnhookWinEvent(_moveSizeHook);
                        _moveSizeHook = HWINEVENTHOOK.Null;
                    }
                }
            }

            RunOnHookDispatcherSync(UnhookCore, DispatcherHookTimeout);
        }

        private static async Task RunOnUiDispatcherAsync(Action action, TimeSpan timeout)
        {
            var dispatcher = _dragMoveTimer?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return;
            }

            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            try
            {
                await dispatcher.InvokeAsync(action).Task.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private static void RunOnHookDispatcherSync(Action action, TimeSpan timeout)
        {
            var dispatcher = _dragMoveTimer?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess() ||
                dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                action();
                return;
            }

            var claimed = 0;
            DispatcherOperation operation = null;
            try
            {
                operation = dispatcher.InvokeAsync(() =>
                {
                    if (Interlocked.Exchange(ref claimed, 1) == 0)
                        action();
                });

                if (!operation.Task.Wait(timeout))
                {
                    try
                    {
                        operation.Abort();
                    }
                    catch
                    {
                    }

                    if (Interlocked.Exchange(ref claimed, 1) == 0)
                        action();
                }
            }
            catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException or InvalidOperationException))
            {
                try
                {
                    operation?.Abort();
                }
                catch
                {
                }

                if (Interlocked.Exchange(ref claimed, 1) == 0)
                    action();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    operation?.Abort();
                }
                catch
                {
                }

                if (Interlocked.Exchange(ref claimed, 1) == 0)
                    action();
            }
            catch (InvalidOperationException)
            {
                try
                {
                    operation?.Abort();
                }
                catch
                {
                }

                if (Interlocked.Exchange(ref claimed, 1) == 0)
                    action();
            }
        }

        private static void StopDragMoveTimer()
        {
            var timer = _dragMoveTimer;
            if (timer == null)
                return;

            var dispatcher = timer.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                timer.Stop();
            }
            else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                _ = dispatcher.BeginInvoke(() => timer.Stop());
            }
        }

        private static void LogBackgroundException(string message, System.Exception ex, [System.Runtime.CompilerServices.CallerMemberName] string methodName = "")
        {
            Log.Error(ClassName, $"{message}: {ex}", methodName);
        }

        private static void InvokeHideDialogJumpWindow()
        {
            var dispatcher = _dragMoveTimer?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                _ = dispatcher.BeginInvoke(() =>
                {
                    HideDialogJumpWindow?.Invoke();
                    _dragMoveTimer?.Stop();
                });
                return;
            }

            // Hide Dialog Jump window
            HideDialogJumpWindow?.Invoke();

            // Stop drag move timer
            _dragMoveTimer?.Stop();
        }

        #endregion

        #region Hotkey

        public static void OnToggleHotkey(object sender, HotkeyEventArgs args)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await NavigateDialogPathAsync(PInvoke.GetForegroundWindow()).ConfigureAwait(false);
                }
                catch (System.Exception ex)
                {
                    LogBackgroundException("Failed to navigate dialog path", ex);
                }
            });
        }

        #endregion

        #region Windows Events

        private static void ForegroundChangeCallback(
            HWINEVENTHOOK hWinEventHook,
            uint eventType,
            HWND hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime
        )
        {
            if (hwnd.IsNull || !_enabled) return;

            var version = Interlocked.Increment(ref _foregroundEventVersion);
            try
            {
                _ = Task.Run(() => HandleForegroundChangeAsync(hwnd, version));
            }
            catch (System.Exception ex)
            {
                LogBackgroundException("Failed to invoke ForegroundChangeCallback", ex);
            }
        }

        private static async Task HandleForegroundChangeAsync(HWND hwnd, long version)
        {
            if (Volatile.Read(ref _foregroundEventVersion) != version || !_enabled)
                return;

            var isDialogWindow = false;
            var dialogWindowChanged = false;
            var shouldAutoNavigate = false;

            try
            {
                await _foregroundChangeLock.WaitAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                if (Volatile.Read(ref _foregroundEventVersion) != version || !_enabled)
                    return;
                // Check if it is a file dialog window
                foreach (var dialog in _dialogJumpDialogs.Keys)
                {
                    if (PublicApi.Instance.PluginModified(dialog.Metadata.ID) || // Plugin is modified
                        dialog.Metadata.Disabled) continue; // Plugin is disabled

                    IDialogJumpDialogWindow dialogWindow;
                    var existingDialogWindow = _dialogJumpDialogs[dialog];
                    if (existingDialogWindow != null && existingDialogWindow.Handle == hwnd)
                    {
                        // If the dialog window is already in the list, no need to check again
                        dialogWindow = existingDialogWindow;
                    }
                    else
                    {
                        dialogWindow = dialog.Plugin.CheckDialogWindow(hwnd);
                    }

                    // If the dialog window is found, set it
                    if (dialogWindow != null)
                    {
                        lock (_dialogWindowLock)
                        {
                            dialogWindowChanged = _dialogWindow == null || _dialogWindow.Handle != hwnd;
                            _dialogWindow = dialogWindow;
                        }

                        isDialogWindow = true;
                        break;
                    }
                }

                // Handle window based on its type
                if (isDialogWindow)
                {
                    if (!_enabled)
                        return;

                    if (_settings.AutoDialogJump)
                    {
                        // Check if we have already switched for this dialog
                        bool alreadySwitched;
                        lock (_autoSwitchedDialogsLock)
                        {
                            alreadySwitched = _autoSwitchedDialogs.Contains(hwnd);
                        }
                        shouldAutoNavigate = !alreadySwitched;
                    }
                }
                // Dialog jump window
                else if (hwnd == _mainWindowHandle)
                {
                    Log.Debug(ClassName, $"Main Window: {hwnd}");
                }
                // Other window
                else
                {
                    Log.Debug(ClassName, $"Other Window: {hwnd}");
                    var dialogWindowExist = false;
                    lock (_dialogWindowLock)
                    {
                        if (_dialogWindow != null)
                        {
                            dialogWindowExist = true;
                        }
                    }
                    if (dialogWindowExist) // Neither Dialog Jump window nor file dialog window is foreground
                    {
                        // Hide Dialog Jump window until the file dialog window is brought to the foreground
                        InvokeHideDialogJumpWindow();
                    }

                    // Check if there are foreground explorer windows
                    try
                    {
                        lock (_lastExplorerLock)
                        {
                            if (!_enabled || Volatile.Read(ref _foregroundEventVersion) != version)
                                return;

                            foreach (var explorer in _dialogJumpExplorers.Keys)
                            {
                                if (PublicApi.Instance.PluginModified(explorer.Metadata.ID) || // Plugin is modified
                                    explorer.Metadata.Disabled) continue; // Plugin is disabled

                                var explorerWindow = explorer.Plugin.CheckExplorerWindow(hwnd);
                                if (explorerWindow != null)
                                {
                                    if (!_enabled)
                                    {
                                        explorerWindow.Dispose();
                                        return;
                                    }

                                    Log.Debug(ClassName, $"Explorer window: {hwnd}");
                                    if (_dialogJumpExplorers.TryGetValue(explorer, out var oldExplorerWindow) &&
                                        !ReferenceEquals(oldExplorerWindow, explorerWindow))
                                    {
                                        oldExplorerWindow?.Dispose();
                                    }
                                    _dialogJumpExplorers[explorer] = explorerWindow;
                                    _lastExplorer = explorer;
                                    break;
                                }
                            }
                        }
                    }
                    catch (System.Exception ex)
                    {
                        LogBackgroundException("An error occurred while checking foreground explorer windows", ex);
                    }
                }
            }
            catch (System.Exception ex)
            {
                LogBackgroundException("Failed to invoke ForegroundChangeCallback", ex);
                return;
            }
            finally
            {
                try
                {
                    _foregroundChangeLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignored during shutdown
                }
            }

            if (!isDialogWindow || !_enabled)
                return;

            try
            {
                await EnsureDialogTrackingHooksAsync().ConfigureAwait(false);

                if (!_enabled)
                {
                    await UnhookDialogTrackingHooksAsync().ConfigureAwait(false);
                    return;
                }

                lock (_dialogWindowLock)
                {
                    if (_dialogWindow == null || _dialogWindow.Handle != hwnd)
                        return;
                }

                Log.Debug(ClassName, $"Dialog Window: {hwnd}");
                if (shouldAutoNavigate)
                {
                    var navigated = false;
                    try
                    {
                        navigated = await NavigateDialogPathAsync(hwnd, true).ConfigureAwait(false);
                    }
                    catch (System.Exception ex)
                    {
                        LogBackgroundException("Failed to navigate dialog path", ex);
                    }

                    if (!navigated && _enabled)
                    {
                        await InvokeShowDialogJumpWindowAsync(dialogWindowChanged).ConfigureAwait(false);
                    }
                }
                else
                {
                    await InvokeShowDialogJumpWindowAsync(dialogWindowChanged).ConfigureAwait(false);
                }
            }
            catch (System.Exception ex)
            {
                LogBackgroundException("Failed to handle foreground dialog window", ex);
            }
        }

        private static void LocationChangeCallback(
            HWINEVENTHOOK hWinEventHook,
            uint eventType,
            HWND hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime
        )
        {
            if (hwnd.IsNull) return;

            // If the dialog window is moved, update the Dialog Jump window position
            var dialogWindowExist = false;
            lock (_dialogWindowLock)
            {
                if (_dialogWindow != null && _dialogWindow.Handle == hwnd)
                {
                    dialogWindowExist = true;
                }
            }
            if (dialogWindowExist)
            {
                InvokeUpdateDialogJumpWindow();
            }
        }

        private static void MoveSizeCallBack(
            HWINEVENTHOOK hWinEventHook,
            uint eventType,
            HWND hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime
        )
        {
            if (hwnd.IsNull) return;

            // If the dialog window is moved or resized, update the Dialog Jump window position
            if (_dragMoveTimer != null)
            {
                switch (eventType)
                {
                    case PInvoke.EVENT_SYSTEM_MOVESIZESTART:
                        _dragMoveTimer.Start(); // Start dragging position
                        break;
                    case PInvoke.EVENT_SYSTEM_MOVESIZEEND:
                        _dragMoveTimer.Stop(); // Stop dragging
                        break;
                }
            }
        }

        private static void DestroyChangeCallback(
            HWINEVENTHOOK hWinEventHook,
            uint eventType,
            HWND hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime
        )
        {
            if (hwnd.IsNull) return;

            // If the dialog window is destroyed, set _dialogWindowHandle to null
            var dialogWindowExist = false;
            lock (_dialogWindowLock)
            {
                if (_dialogWindow != null && _dialogWindow.Handle == hwnd)
                {
                    Log.Debug(ClassName, $"Destory dialog: {hwnd}");
                    _dialogWindow = null;
                    dialogWindowExist = true;
                }
            }
            if (dialogWindowExist)
            {
                lock (_autoSwitchedDialogsLock)
                {
                    _autoSwitchedDialogs.Remove(hwnd);
                }
                InvokeResetDialogJumpWindow();
            }
        }

        private static void HideChangeCallback(
            HWINEVENTHOOK hWinEventHook,
            uint eventType,
            HWND hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime
        )
        {
            if (hwnd.IsNull) return;

            // If the dialog window is hidden, set _dialogWindowHandle to null
            var dialogWindowExist = false;
            lock (_dialogWindowLock)
            {
                if (_dialogWindow != null && _dialogWindow.Handle == hwnd)
                {
                    Log.Debug(ClassName, $"Hide dialog: {hwnd}");
                    _dialogWindow = null;
                    dialogWindowExist = true;
                }
            }
            if (dialogWindowExist)
            {
                lock (_autoSwitchedDialogsLock)
                {
                    _autoSwitchedDialogs.Remove(hwnd);
                }
                InvokeResetDialogJumpWindow();
            }
        }

        private static void DialogEndChangeCallback(
            HWINEVENTHOOK hWinEventHook,
            uint eventType,
            HWND hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime
        )
        {
            if (hwnd.IsNull) return;

            // If the dialog window is ended, set _dialogWindowHandle to null
            var dialogWindowExist = false;
            lock (_dialogWindowLock)
            {
                if (_dialogWindow != null && _dialogWindow.Handle == hwnd)
                {
                    Log.Debug(ClassName, $"End dialog: {hwnd}");
                    _dialogWindow = null;
                    dialogWindowExist = true;
                }
            }
            if (dialogWindowExist)
            {
                lock (_autoSwitchedDialogsLock)
                {
                    _autoSwitchedDialogs.Remove(hwnd);
                }
                InvokeResetDialogJumpWindow();
            }
        }

        #endregion

        #endregion

        #region Path Navigation

        // Edited from: https://github.com/idkidknow/Flow.Launcher.Plugin.DirQuickJump

        public static async Task<bool> JumpToPathAsync(nint hwnd, string path)
        {
            // Check handle
            if (hwnd == nint.Zero) return false;

            // Check path null or empty
            if (string.IsNullOrEmpty(path)) return false;

            // Check path
            if (!CheckPath(path, out var isFile)) return false;

            // Get dialog tab
            var dialogWindowTab = GetDialogWindowTab(new(hwnd));
            if (dialogWindowTab == null) return false;

            return await JumpToPathAsync(dialogWindowTab, path, isFile, false);
        }

        private static async Task<bool> NavigateDialogPathAsync(HWND hwnd, bool auto = false)
        {
            // Check handle
            if (hwnd == HWND.Null) return false;

            // Get explorer path
            string path;
            lock (_lastExplorerLock)
            {
                if (_lastExplorer == null || !_dialogJumpExplorers.TryGetValue(_lastExplorer, out var explorer) || explorer == null)
                {
                    return false;
                }
                path = explorer.GetExplorerPath();
            }

            // Check path null or empty
            if (string.IsNullOrEmpty(path)) return false;

            // Check path
            if (!CheckPath(path, out var isFile)) return false;

            // Get dialog tab
            var dialogWindowTab = GetDialogWindowTab(hwnd);
            if (dialogWindowTab == null) return false;

            // Jump to path
            return await JumpToPathAsync(dialogWindowTab, path, isFile, auto);
        }

        private static bool CheckPath(string path, out bool file)
        {
            file = false;
            try
            {
                // shell: and shell::: paths
                if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                // file: URI paths
                string localPath;
                if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    // Try to create a URI from the path
                    if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
                    {
                        localPath = uri.LocalPath;
                    }
                    else
                    {
                        // If URI creation fails, treat it as a regular path
                        // by removing the "file:" prefix
                        localPath = path.Substring(5);
                    }
                }
                else
                {
                    localPath = path;
                }
                // Is folder?
                var isFolder = Directory.Exists(localPath);
                // Is file?
                var isFile = File.Exists(localPath);
                file = isFile;
                return isFolder || isFile;
            }
            catch (System.Exception e)
            {
                LogBackgroundException("Failed to check path", e);
                return false;
            }
        }

        private static IDialogJumpDialogWindowTab GetDialogWindowTab(HWND hwnd)
        {
            var dialogWindow = GetDialogWindow(hwnd);
            if (dialogWindow == null) return null;
            var dialogWindowTab = dialogWindow.GetCurrentTab();
            return dialogWindowTab;
        }

        private static IDialogJumpDialogWindow GetDialogWindow(HWND hwnd)
        {
            // First check dialog window
            lock (_dialogWindowLock)
            {
                if (_dialogWindow != null && _dialogWindow.Handle == hwnd)
                {
                    return _dialogWindow;
                }
            }

            // Then check all dialog windows
            foreach (var dialog in _dialogJumpDialogs.Keys)
            {
                if (PublicApi.Instance.PluginModified(dialog.Metadata.ID) || // Plugin is modified
                    dialog.Metadata.Disabled) continue; // Plugin is disabled

                var dialogWindow = _dialogJumpDialogs[dialog];
                if (dialogWindow != null && dialogWindow.Handle == hwnd)
                {
                    return dialogWindow;
                }
            }

            // Finally search for the dialog window again
            foreach (var dialog in _dialogJumpDialogs.Keys)
            {
                if (PublicApi.Instance.PluginModified(dialog.Metadata.ID) || // Plugin is modified
                    dialog.Metadata.Disabled) continue; // Plugin is disabled

                IDialogJumpDialogWindow dialogWindow;
                var existingDialogWindow = _dialogJumpDialogs[dialog];
                if (existingDialogWindow != null && existingDialogWindow.Handle == hwnd)
                {
                    // If the dialog window is already in the list, no need to check again
                    dialogWindow = existingDialogWindow;
                }
                else
                {
                    dialogWindow = dialog.Plugin.CheckDialogWindow(hwnd);
                }

                // Update dialog window if found
                if (dialogWindow != null)
                {
                    if (existingDialogWindow != null && !ReferenceEquals(existingDialogWindow, dialogWindow))
                    {
                        bool inUseByActiveDialog;
                        lock (_dialogWindowLock)
                        {
                            inUseByActiveDialog = ReferenceEquals(_dialogWindow, existingDialogWindow);
                        }
                        if (!inUseByActiveDialog)
                        {
                            existingDialogWindow.Dispose();
                        }
                    }
                    _dialogJumpDialogs[dialog] = dialogWindow;
                    return dialogWindow;
                }
            }

            return null;
        }

        private static CancellationToken GetShutdownToken()
        {
            try
            {
                return _disposeCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }

        private static async Task<bool> JumpToPathAsync(IDialogJumpDialogWindowTab dialog, string path, bool isFile, bool auto = false)
        {
            // Jump after flow launcher window vanished (after JumpAction returned true)
            // and the dialog had been in the foreground.
            var dialogHandle = dialog.Handle;
            var token = GetShutdownToken();
            if (token.IsCancellationRequested) return false;

            var deadline = Environment.TickCount64 + 1000;
            while (!Win32Helper.IsForegroundWindow(dialogHandle))
            {
                if (token.IsCancellationRequested || Environment.TickCount64 >= deadline)
                    return false;

                try
                {
                    await Task.Delay(15, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }

            // Assume that the dialog is in the foreground now
            var lockAcquired = false;
            try
            {
                await _navigationLock.WaitAsync(token).ConfigureAwait(false);
                lockAcquired = true;

                bool result;
                if (isFile)
                {
                    switch (_settings.DialogJumpFileResultBehaviour)
                    {
                        case DialogJumpFileResultBehaviours.FullPath:
                            Log.Debug(ClassName, $"File Jump FullPath: {path}");
                            result = FileJump(path, dialog);
                            break;
                        case DialogJumpFileResultBehaviours.FullPathOpen:
                            Log.Debug(ClassName, $"File Jump FullPathOpen: {path}");
                            result = FileJump(path, dialog, openFile: true);
                            break;
                        case DialogJumpFileResultBehaviours.Directory:
                            Log.Debug(ClassName, $"File Jump Directory (Auto: {auto}): {path}");
                            result = DirJump(Path.GetDirectoryName(path), dialog, auto);
                            break;
                        default:
                            return false;
                    }
                }
                else
                {
                    Log.Debug(ClassName, $"Dir Jump: {path}");
                    result = DirJump(path, dialog, auto);
                }

                if (result)
                {
                    lock (_autoSwitchedDialogsLock)
                    {
                        _autoSwitchedDialogs.Add(new(dialogHandle));
                    }
                }

                return result;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (System.Exception e)
            {
                LogBackgroundException("Failed to jump to path", e);
                return false;
            }
            finally
            {
                if (lockAcquired)
                {
                    try
                    {
                        _navigationLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Ignored during shutdown
                    }
                }
            }
        }

        private static bool FileJump(string filePath, IDialogJumpDialogWindowTab dialog, bool openFile = false)
        {
            if (!dialog.JumpFile(filePath))
            {
                Log.Error(ClassName, "Failed to jump file");
                return false;
            }

            if (openFile && !dialog.Open())
            {
                Log.Error(ClassName, "Failed to open file");
                return false;
            }

            return true;
        }

        private static bool DirJump(string dirPath, IDialogJumpDialogWindowTab dialog, bool auto = false)
        {
            if (!dialog.JumpFolder(dirPath, auto))
            {
                Log.Error(ClassName, "Failed to jump folder");
                return false;
            }

            return true;
        }

        #endregion

        #region Dispose

        public static void Dispose()
        {
            // Reset flags & cancel pending waits
            _enabled = false;
            Interlocked.Increment(ref _hookStateVersion);
            RunOnHookDispatcherSync(UnhookWinEvents, DispatcherHookTimeout);
            _initialized = false;

            try
            {
                _disposeCts.Cancel();
                _disposeCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            // Unhook remaining events
            UnhookMoveSizeHook();

            // Dispose explorers
            foreach (var explorer in _dialogJumpExplorers.Keys)
            {
                _dialogJumpExplorers[explorer]?.Dispose();
            }
            _dialogJumpExplorers.Clear();
            lock (_lastExplorerLock)
            {
                _lastExplorer = null;
            }

            // Dispose dialogs
            foreach (var dialog in _dialogJumpDialogs.Keys)
            {
                _dialogJumpDialogs[dialog]?.Dispose();
            }
            _dialogJumpDialogs.Clear();
            lock (_dialogWindowLock)
            {
                _dialogWindow = null;
            }

            // Dispose locks
            _foregroundChangeLock.Dispose();
            _navigationLock.Dispose();

            // Stop drag move timer
            StopDragMoveTimer();
            _dragMoveTimer = null;
        }

        #endregion
    }
}
