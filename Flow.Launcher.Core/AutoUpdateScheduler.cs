using System;
using System.Threading;
using System.Threading.Tasks;

namespace Flow.Launcher.Core;

public enum UpdateCheckOutcome
{
    AlreadyLatest,
    AppliedPendingRestart,
    AlreadyAppliedPendingRestart,
    NotAvailable,
    TransientFailure,
    Cancelled
}

/// <summary>
/// Manages background auto-update checks with dynamic enable/disable support,
/// startup delay, and short retry backoff for transient failures.
/// </summary>
public sealed class AutoUpdateScheduler : IDisposable
{
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromHours(2);
    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMinutes(15);
    public const int DefaultMaxShortRetries = 3;

    private readonly Func<CancellationToken, Task<UpdateCheckOutcome>> _checkAsync;
    private readonly CancellationToken _shutdownToken;
    private readonly Action<string, Exception> _logError;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _checkInterval;
    private readonly TimeSpan _retryInterval;
    private readonly int _maxShortRetries;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();

    private CancellationTokenSource _loopCts;
    private bool _disposed;

    public AutoUpdateScheduler(
        Func<CancellationToken, Task<UpdateCheckOutcome>> checkAsync,
        CancellationToken shutdownToken,
        Action<string, Exception> logError = null)
        : this(
            checkAsync,
            shutdownToken,
            DefaultInitialDelay,
            DefaultCheckInterval,
            DefaultRetryInterval,
            DefaultMaxShortRetries,
            TimeProvider.System,
            logError)
    {
    }

    internal AutoUpdateScheduler(
        Func<CancellationToken, Task<UpdateCheckOutcome>> checkAsync,
        CancellationToken shutdownToken,
        TimeSpan initialDelay,
        TimeSpan checkInterval,
        TimeSpan retryInterval,
        int maxShortRetries,
        TimeProvider timeProvider,
        Action<string, Exception> logError = null)
    {
        ArgumentNullException.ThrowIfNull(checkAsync);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _checkAsync = checkAsync;
        _shutdownToken = shutdownToken;
        _initialDelay = initialDelay < TimeSpan.Zero ? TimeSpan.Zero : initialDelay;
        _checkInterval = checkInterval;
        _retryInterval = retryInterval;
        _maxShortRetries = Math.Max(0, maxShortRetries);
        _timeProvider = timeProvider;
        _logError = logError;
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _loopCts != null && !_loopCts.IsCancellationRequested;
            }
        }
    }

    public void SetEnabled(bool enabled, bool runImmediatelyWhenEnabled = false)
    {
        CancellationTokenSource toCancel = null;
        CancellationTokenSource toStart = null;
        TimeSpan startDelay = _initialDelay;

        lock (_sync)
        {
            if (_disposed)
                return;

            if (!enabled)
            {
                toCancel = _loopCts;
                _loopCts = null;
            }
            else
            {
                if (_loopCts != null && !_loopCts.IsCancellationRequested)
                    return;

                if (_shutdownToken.IsCancellationRequested)
                    return;

                toStart = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
                _loopCts = toStart;
                startDelay = runImmediatelyWhenEnabled ? TimeSpan.Zero : _initialDelay;
            }
        }

        if (toCancel != null)
        {
            TryCancel(toCancel, _logError);
        }

        if (toStart != null)
        {
            _ = RunLoopAsync(toStart, startDelay);
        }
    }

    private async Task RunLoopAsync(CancellationTokenSource loopCts, TimeSpan initialDelay)
    {
        var token = loopCts.Token;
        var consecutiveFailures = 0;

        try
        {
            if (initialDelay > TimeSpan.Zero)
            {
                await Task.Delay(initialDelay, _timeProvider, token).ConfigureAwait(false);
            }

            while (!token.IsCancellationRequested)
            {
                UpdateCheckOutcome outcome;
                try
                {
                    outcome = await _checkAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    _logError?.Invoke("Background auto-update check threw an unexpected exception.", e);
                    outcome = UpdateCheckOutcome.TransientFailure;
                }

                if (token.IsCancellationRequested)
                    break;

                TimeSpan nextDelay;
                switch (outcome)
                {
                    case UpdateCheckOutcome.NotAvailable:
                        return;
                    case UpdateCheckOutcome.TransientFailure:
                        consecutiveFailures++;
                        nextDelay = consecutiveFailures <= _maxShortRetries
                            ? _retryInterval
                            : _checkInterval;
                        break;
                    default:
                        consecutiveFailures = 0;
                        nextDelay = _checkInterval;
                        break;
                }

                await Task.Delay(nextDelay, _timeProvider, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected when auto-updates are disabled or the app is shutting down.
        }
        catch (ObjectDisposedException)
        {
            // Expected during shutdown.
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_loopCts, loopCts))
                    _loopCts = null;
            }

            loopCts.Dispose();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource toCancel;
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            toCancel = _loopCts;
            _loopCts = null;
        }

        if (toCancel != null)
        {
            TryCancel(toCancel, _logError);
        }
    }

    private static void TryCancel(CancellationTokenSource cts, Action<string, Exception> logError)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Loop already exited and disposed this CTS.
        }
        catch (AggregateException ex)
        {
            logError?.Invoke("Cancellation callback threw an exception.", ex);
        }
    }
}

/// <summary>
/// Waits until Flow Launcher remains hidden and free of open dialogs for a continuous dwell
/// window before triggering a single silent restart into a staged update.
/// </summary>
public sealed class IdleRestartCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultIdleDwell = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    private readonly Func<bool> _isAutoUpdateEnabled;
    private readonly Func<bool> _isSafeToRestart;
    private readonly Func<string, bool> _performRestart;
    private readonly CancellationToken _shutdownToken;
    private readonly Action<string, Exception> _logError;
    private readonly TimeSpan _idleDwell;
    private readonly TimeSpan _pollInterval;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();

    private CancellationTokenSource _watcherCts;
    private string _pendingVersion;
    private bool _restartInFlight;
    private bool _restartCompleted;
    private bool _disposed;

    public IdleRestartCoordinator(
        Func<bool> isAutoUpdateEnabled,
        Func<bool> isSafeToRestart,
        Func<string, bool> performRestart,
        CancellationToken shutdownToken,
        Action<string, Exception> logError = null)
        : this(
            isAutoUpdateEnabled,
            isSafeToRestart,
            performRestart,
            shutdownToken,
            DefaultIdleDwell,
            DefaultPollInterval,
            TimeProvider.System,
            logError)
    {
    }

    internal IdleRestartCoordinator(
        Func<bool> isAutoUpdateEnabled,
        Func<bool> isSafeToRestart,
        Func<string, bool> performRestart,
        CancellationToken shutdownToken,
        TimeSpan idleDwell,
        TimeSpan pollInterval,
        TimeProvider timeProvider,
        Action<string, Exception> logError = null)
    {
        ArgumentNullException.ThrowIfNull(isAutoUpdateEnabled);
        ArgumentNullException.ThrowIfNull(isSafeToRestart);
        ArgumentNullException.ThrowIfNull(performRestart);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _isAutoUpdateEnabled = isAutoUpdateEnabled;
        _isSafeToRestart = isSafeToRestart;
        _performRestart = performRestart;
        _shutdownToken = shutdownToken;
        _idleDwell = idleDwell < TimeSpan.Zero ? TimeSpan.Zero : idleDwell;
        _pollInterval = pollInterval <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(50) : pollInterval;
        _timeProvider = timeProvider;
        _logError = logError;
    }

    public bool IsArmed
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _watcherCts != null && !_watcherCts.IsCancellationRequested;
            }
        }
    }

    public void Arm(string version)
    {
        CancellationTokenSource toStart = null;

        lock (_sync)
        {
            if (_disposed
                || string.IsNullOrWhiteSpace(version)
                || _shutdownToken.IsCancellationRequested
                || _restartCompleted)
            {
                return;
            }

            _pendingVersion = version;

            if (_watcherCts != null && !_watcherCts.IsCancellationRequested)
                return;

            toStart = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
            _watcherCts = toStart;
        }

        _ = WatchLoopAsync(toStart);
    }

    public void Disarm()
    {
        CancellationTokenSource toCancel;
        lock (_sync)
        {
            toCancel = _watcherCts;
            _watcherCts = null;
        }

        if (toCancel != null)
        {
            TryCancel(toCancel, _logError);
        }
    }

    private async Task WatchLoopAsync(CancellationTokenSource watcherCts)
    {
        var token = watcherCts.Token;
        DateTimeOffset? idleSince = null;

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!SafeEvaluate(_isAutoUpdateEnabled, "Failed to evaluate AutoUpdates enabled state."))
                    return;

                if (SafeEvaluate(_isSafeToRestart, "Failed to evaluate safe restart state."))
                {
                    var now = _timeProvider.GetUtcNow();
                    idleSince ??= now;

                    if (now - idleSince.Value >= _idleDwell)
                    {
                        if (!token.IsCancellationRequested
                            && SafeEvaluate(_isAutoUpdateEnabled, "Failed to re-verify AutoUpdates enabled state.")
                            && SafeEvaluate(_isSafeToRestart, "Failed to re-verify safe restart state."))
                        {
                            string version = null;
                            lock (_sync)
                            {
                                if (token.IsCancellationRequested || _disposed || _restartCompleted)
                                    return;

                                if (!_restartInFlight)
                                {
                                    _restartInFlight = true;
                                    version = _pendingVersion;
                                }
                            }

                            if (version != null)
                            {
                                bool handled;
                                try
                                {
                                    handled = _performRestart(version);
                                }
                                catch (Exception e)
                                {
                                    _logError?.Invoke($"Silent restart for update {version} failed.", e);
                                    bool shouldContinue;
                                    lock (_sync)
                                    {
                                        _restartInFlight = false;
                                        shouldContinue = !token.IsCancellationRequested
                                            && !_disposed
                                            && !_restartCompleted
                                            && !string.Equals(_pendingVersion, version, StringComparison.Ordinal);
                                    }

                                    if (!shouldContinue)
                                        return;

                                    idleSince = null;
                                    continue;
                                }

                                if (handled)
                                {
                                    lock (_sync)
                                    {
                                        _restartInFlight = false;
                                        _restartCompleted = true;
                                    }

                                    return;
                                }

                                lock (_sync)
                                {
                                    _restartInFlight = false;
                                }

                                idleSince = null;
                            }
                            else
                            {
                                return;
                            }
                        }

                        idleSince = null;
                    }
                }
                else
                {
                    idleSince = null;
                }

                await Task.Delay(_pollInterval, _timeProvider, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected when disarmed or shutting down.
        }
        catch (ObjectDisposedException)
        {
            // Expected during shutdown.
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_watcherCts, watcherCts))
                    _watcherCts = null;
            }

            watcherCts.Dispose();
        }
    }

    private bool SafeEvaluate(Func<bool> predicate, string errorMessage)
    {
        try
        {
            return predicate();
        }
        catch (Exception e)
        {
            _logError?.Invoke(errorMessage, e);
            return false;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource toCancel;
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            toCancel = _watcherCts;
            _watcherCts = null;
        }

        if (toCancel != null)
        {
            TryCancel(toCancel, _logError);
        }
    }

    private static void TryCancel(CancellationTokenSource cts, Action<string, Exception> logError)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Watcher already exited and disposed this CTS.
        }
        catch (AggregateException ex)
        {
            logError?.Invoke("Cancellation callback threw an exception.", ex);
        }
    }
}
