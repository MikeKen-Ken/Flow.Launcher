using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Flow.Launcher.ViewModel;

/// <summary>
/// How long the result view waits to coalesce plugin batches before refreshing the list.
/// The first batch after a pause is shown immediately; batches arriving in a burst are
/// merged so the list is not rebuilt once per plugin while the user types.
/// </summary>
internal static class ResultBatchWindow
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;
    private const int MaxPooledTimers = 4;

    internal static readonly TimeSpan FirstBatchDelay = TimeSpan.Zero;
    internal static readonly TimeSpan BurstDelay = TimeSpan.FromMilliseconds(8);
    private static readonly TimeSpan BurstThreshold = TimeSpan.FromMilliseconds(100);

    private static readonly ConcurrentQueue<WaitableTimerHandle> TimerPool = new();
    private static volatile bool _highResTimerUnsupported;

    internal static TimeSpan DelayAfter(TimeSpan sinceLastFlush) =>
        sinceLastFlush < BurstThreshold ? BurstDelay : FirstBatchDelay;

    internal static ValueTask WaitForNextBatchAsync(TimeSpan sinceLastFlush, CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(token);
        }

        if (sinceLastFlush >= BurstThreshold)
        {
            return ValueTask.CompletedTask;
        }

        if (_highResTimerUnsupported)
        {
            return new ValueTask(Task.Delay(BurstDelay, token));
        }

        var timer = RentTimer();
        if (timer is null)
        {
            _highResTimerUnsupported = true;
            return new ValueTask(Task.Delay(BurstDelay, token));
        }

        long dueTime = -BurstDelay.Ticks;
        if (!SetWaitableTimer(timer.SafeWaitHandle, in dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            timer.Dispose();
            return new ValueTask(Task.Delay(BurstDelay, token));
        }

        var state = new TimerWaitState(timer, token);
        lock (state.Sync)
        {
            if (!state.Done)
            {
                state.RegisteredWait = ThreadPool.RegisterWaitForSingleObject(
                    timer,
                    static (s, _) => ((TimerWaitState)s!).Complete(),
                    state,
                    Timeout.Infinite,
                    executeOnlyOnce: true);
            }
        }

        if (token.CanBeCanceled)
        {
            var reg = token.Register(static s => ((TimerWaitState)s!).Cancel(), state);
            bool shouldDispose;
            lock (state.Sync)
            {
                shouldDispose = state.Done;
                if (!shouldDispose)
                {
                    state.TokenRegistration = reg;
                }
            }

            if (shouldDispose)
            {
                reg.Dispose();
            }
        }

        return new ValueTask(state.Tcs.Task);
    }

    private static WaitableTimerHandle RentTimer()
    {
        if (TimerPool.TryDequeue(out var pooled))
        {
            return pooled;
        }

        var handle = CreateWaitableTimerExW(
            IntPtr.Zero,
            null,
            CreateWaitableTimerHighResolution,
            TimerAllAccess);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return new WaitableTimerHandle(handle);
    }

    private static void ReturnTimer(WaitableTimerHandle timer)
    {
        if (timer is null)
        {
            return;
        }

        if (TimerPool.Count < MaxPooledTimers)
        {
            TimerPool.Enqueue(timer);
        }
        else
        {
            timer.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        string lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        SafeWaitHandle hTimer,
        in long lpDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelWaitableTimer(SafeWaitHandle hTimer);

    private sealed class WaitableTimerHandle : WaitHandle
    {
        public WaitableTimerHandle(SafeWaitHandle handle)
        {
            SafeWaitHandle = handle;
        }
    }

    private sealed class TimerWaitState
    {
        public readonly object Sync = new();
        public readonly TaskCompletionSource Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly WaitableTimerHandle Timer;
        public readonly CancellationToken Token;
        public RegisteredWaitHandle RegisteredWait;
        public CancellationTokenRegistration TokenRegistration;
        public bool Done;

        public TimerWaitState(WaitableTimerHandle timer, CancellationToken token)
        {
            Timer = timer;
            Token = token;
        }

        public void Complete()
        {
            CancellationTokenRegistration reg;
            lock (Sync)
            {
                if (Done)
                {
                    return;
                }

                Done = true;
                RegisteredWait?.Unregister(null);
                RegisteredWait = null;
                reg = TokenRegistration;
                TokenRegistration = default;
            }

            reg.Dispose();
            ReturnTimer(Timer);
            Tcs.TrySetResult();
        }

        public void Cancel()
        {
            lock (Sync)
            {
                if (Done)
                {
                    return;
                }

                Done = true;
                RegisteredWait?.Unregister(null);
                RegisteredWait = null;
                TokenRegistration = default;
            }

            CancelWaitableTimer(Timer.SafeWaitHandle);
            ReturnTimer(Timer);
            Tcs.TrySetCanceled(Token);
        }
    }
}
