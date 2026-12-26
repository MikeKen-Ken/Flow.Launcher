using System;
using System.Threading;
using Flow.Launcher.Infrastructure.DialogJump.Models;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
public class StaThreadRunnerTest
{
    [Test]
    public void DedicatedStaWorker_ReusesSingleStaThread_AllowsReentrancy_AndIsolatesExceptions()
    {
        var worker = DedicatedStaWorker.Instance;

        var first = worker.Invoke(() => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()));
        var second = worker.Invoke(() => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()));

        Assert.Multiple(() =>
        {
            Assert.That(first.Item2, Is.EqualTo(ApartmentState.STA));
            Assert.That(second.Item2, Is.EqualTo(ApartmentState.STA));
            Assert.That(second.Item1, Is.EqualTo(first.Item1), "DedicatedStaWorker must reuse the same STA OS thread.");
        });

        // Re-entrant nested invocation must complete inline without deadlocking.
        var nested = worker.Invoke(() => worker.Invoke(() => Environment.CurrentManagedThreadId));
        Assert.That(nested, Is.EqualTo(first.Item1));

        // Exception in a work item must propagate without killing the worker thread.
        Assert.Throws<InvalidOperationException>(() => worker.Invoke<int>(() => throw new InvalidOperationException("boom")));
        var afterError = worker.Invoke(() => Environment.CurrentManagedThreadId);
        Assert.That(afterError, Is.EqualTo(first.Item1));
    }
}
