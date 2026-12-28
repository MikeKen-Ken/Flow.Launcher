using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Helper;
using NUnit.Framework;

namespace Flow.Launcher.Test;

public class SingleInstanceIntegrityTest
{
    [Test]
    public async Task CreateInboundPipe_IsMediumIntegrityAndAcceptsAClient()
    {
        var name = "Flow.Launcher.Test." + Guid.NewGuid().ToString("N");
        await using var server = SingleInstanceNativeMethods.CreateInboundPipe(name);
        var label = SingleInstanceNativeMethods.GetIntegrityLabelSid(server.SafePipeHandle);

        using var client = new NamedPipeClientStream(".", name, PipeDirection.Out);
        var connect = Task.Run(() => client.Connect(2000));
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await connect.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Multiple(() =>
        {
            Assert.That(label, Is.EqualTo(SingleInstanceNativeMethods.MediumIntegritySid));
            Assert.That(client.IsConnected, Is.True);
        });
    }

    [Test]
    public async Task CreateRemoteServiceAsync_WhenCancelled_StopsWaitingPromptly()
    {
        var channelName = "Flow.Launcher.Test.RemoteService." + Guid.NewGuid().ToString("N");
        using var cts = new CancellationTokenSource();

        var serviceTask = SingleInstance<App>.CreateRemoteServiceAsync(channelName, cts.Token);
        await Task.Delay(100);

        var sw = Stopwatch.StartNew();
        await cts.CancelAsync();
        await serviceTask.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.Multiple(() =>
        {
            Assert.That(serviceTask.IsCompletedSuccessfully, Is.True);
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2000));
        });
    }

    [Test]
    public async Task Cleanup_IsIdempotentAndSafeFromNonOwningThread()
    {
        SingleInstance<App>.Cleanup();

        try
        {
            var ownedOnOtherThread = await Task.Run(() => new Mutex(initiallyOwned: true));
            SingleInstance<App>.SingleInstanceMutex = ownedOnOtherThread;

            Assert.DoesNotThrow(() => SingleInstance<App>.Cleanup());
            Assert.DoesNotThrow(() => SingleInstance<App>.Cleanup());
            await Task.Run(() => Assert.DoesNotThrow(() => SingleInstance<App>.Cleanup()));

            Assert.That(SingleInstance<App>.SingleInstanceMutex, Is.Null);
        }
        finally
        {
            SingleInstance<App>.Cleanup();
        }
    }

    [Test]
    public async Task ConcurrentStartRemoteServiceAndCleanup_NeverThrowsObjectDisposedException()
    {
        SingleInstance<App>.Cleanup();

        var exceptions = new ConcurrentQueue<Exception>();
        var startedTasks = new ConcurrentBag<Task>();
        var channelPrefix = "Flow.Launcher.Test.Race." + Guid.NewGuid().ToString("N") + ".";

        try
        {
            var starterTask = Task.Run(() =>
            {
                for (var i = 0; i < 40; i++)
                {
                    try
                    {
                        startedTasks.Add(SingleInstance<App>.StartRemoteService(channelPrefix + i));
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                }
            });

            var cleanupTask1 = Task.Run(() =>
            {
                for (var i = 0; i < 80; i++)
                {
                    try
                    {
                        SingleInstance<App>.Cleanup();
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                }
            });

            var cleanupTask2 = Task.Run(() =>
            {
                for (var i = 0; i < 80; i++)
                {
                    try
                    {
                        SingleInstance<App>.Cleanup();
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                }
            });

            await Task.WhenAll(starterTask, cleanupTask1, cleanupTask2).WaitAsync(TimeSpan.FromSeconds(10));
            SingleInstance<App>.Cleanup();
            await Task.WhenAll(startedTasks).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(exceptions, Is.Empty);
        }
        finally
        {
            SingleInstance<App>.Cleanup();
        }
    }
}
