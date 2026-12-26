using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Plugin;
using Moq;
using NUnit.Framework;
using StreamJsonRpc;

namespace Flow.Launcher.Test.Plugins;

[TestFixture]
public class JsonRPCPluginV2DisposeTest
{
    private sealed class HungClosePlugin : JsonRPCPluginV2
    {
        protected override IDuplexPipe ClientPipe { get; set; }
        protected override MessageHandlerType MessageHandler => MessageHandlerType.HeaderDelimited;

        public void AttachRpc(JsonRpc rpc)
        {
            typeof(JsonRPCPluginV2)
                .GetProperty("RPC", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(this, rpc);
            Context = new PluginInitContext(new PluginMetadata { Name = "HungPlugin" }, Mock.Of<IPublicAPI>());
        }

        public override Task<List<Result>> QueryAsync(Query query, CancellationToken token) =>
            Task.FromResult(new List<Result>());
    }

    private sealed class SlowCloseTarget
    {
        [JsonRpcMethod("close")]
        public async Task CloseAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task DisposeJsonRPCAsync_WhenCloseHangs_TimesOutPromptlyAndDisposesRpcAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var acceptTask = listener.AcceptTcpClientAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var server = await acceptTask;

            await using var clientStream = client.GetStream();
            await using var serverStream = server.GetStream();

            using var serverRpc = new JsonRpc(serverStream, serverStream, new SlowCloseTarget());
            serverRpc.StartListening();

            var clientRpc = new JsonRpc(clientStream, clientStream);
            clientRpc.StartListening();

            var plugin = new HungClosePlugin
            {
                DisposeCloseTimeout = TimeSpan.FromMilliseconds(200)
            };
            plugin.AttachRpc(clientRpc);

            var sw = Stopwatch.StartNew();
            await plugin.DisposeAsync();
            sw.Stop();

            var rpcField = typeof(JsonRPCPluginV2).GetProperty("RPC", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plugin);
            Assert.Multiple(() =>
            {
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2000), "DisposeJsonRPCAsync must time out hung close RPC.");
                Assert.That(clientRpc.IsDisposed, Is.True);
                Assert.That(rpcField, Is.Null);
            });
        }
        finally
        {
            listener.Stop();
        }
    }
}
