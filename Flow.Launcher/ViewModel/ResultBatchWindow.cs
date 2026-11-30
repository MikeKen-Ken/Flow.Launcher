using System;

namespace Flow.Launcher.ViewModel;

/// <summary>
/// How long the result view waits to coalesce plugin batches before refreshing the list.
/// The first batch after a pause is shown almost immediately; batches arriving in a burst are
/// merged so the list is not rebuilt once per plugin while the user types.
/// </summary>
internal static class ResultBatchWindow
{
    internal static readonly TimeSpan FirstBatchDelay = TimeSpan.FromMilliseconds(4);
    internal static readonly TimeSpan BurstDelay = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan BurstThreshold = TimeSpan.FromMilliseconds(100);

    internal static TimeSpan DelayAfter(TimeSpan sinceLastFlush) =>
        sinceLastFlush < BurstThreshold ? BurstDelay : FirstBatchDelay;
}
