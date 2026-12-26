using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Core.Plugin.JsonRPCV2Models;
using Flow.Launcher.Plugin;
using Microsoft.VisualStudio.Threading;
using StreamJsonRpc;
using IAsyncDisposable = System.IAsyncDisposable;

namespace Flow.Launcher.Core.Plugin
{
    internal abstract class JsonRPCPluginV2 : JsonRPCPluginBase, IAsyncDisposable, IAsyncReloadable, IResultUpdated
    {
        public const string JsonRpc = "JsonRPC";

        private static readonly string ClassName = nameof(JsonRPCPluginV2);

        protected abstract IDuplexPipe ClientPipe { get; set; }

        protected StreamReader ErrorStream { get; set; }

        private JsonRpc RPC { get; set; }

        protected override async Task<bool> ExecuteResultAsync(JsonRPCResult result)
        {
            if (result?.JsonRPCAction == null) return false;

            var rpc = RPC;
            if (rpc == null) return false;

            try
            {
                var res = await rpc.InvokeAsync<JsonRPCExecuteResponse>(result.JsonRPCAction.Method,
                    argument: result.JsonRPCAction.Parameters);

                return res?.Hide ?? true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        private JoinableTaskFactory JTF { get; } = new JoinableTaskFactory(new JoinableTaskContext());

        public override List<Result> LoadContextMenus(Result selectedResult)
        {
            var rpc = RPC;
            if (rpc == null) return [];

            try
            {
                var res = JTF.Run(() => rpc.InvokeWithCancellationAsync<JsonRPCQueryResponseModel>("context_menu",
                    new object[] { selectedResult.ContextData }));

                var results = ParseResults(res);

                return results;
            }
            catch (ObjectDisposedException)
            {
                return [];
            }
        }

        public override async Task<List<Result>> QueryAsync(Query query, CancellationToken token)
        {
            var rpc = RPC;
            if (rpc == null) return [];

            try
            {
                var res = await rpc.InvokeWithCancellationAsync<JsonRPCQueryResponseModel>("query",
                    new object[] { query, Settings.Inner },
                    token);

                var results = ParseResults(res);

                return results;
            }
            catch (ObjectDisposedException)
            {
                return [];
            }
        }

        public override async Task InitAsync(PluginInitContext context)
        {
            await base.InitAsync(context);

            SetupJsonRPC();

            _ = ReadErrorAsync();

            await InitializeJsonRPCAsync(context);
        }

        protected async Task ReadErrorAsync()
        {
            var errorStream = ErrorStream;
            if (errorStream == null) return;

            try
            {
                var error = await errorStream.ReadToEndAsync();

                if (!string.IsNullOrEmpty(error))
                {
                    Context.API.LogError(ClassName, $"Error from plugin {Context.CurrentPluginMetadata.Name}: {error}");
                }
            }
            catch (ObjectDisposedException)
            {
                // Stream disposed during reload or shutdown
            }
            catch (Exception e)
            {
                Context.API.LogException(ClassName, $"Failed to read error stream for plugin {Context.CurrentPluginMetadata.Name}", e);
            }
        }

        protected Task InitializeJsonRPCAsync(PluginInitContext context)
        {
            return RPC.InvokeAsync("initialize", context);
        }

        public event ResultUpdatedEventHandler ResultsUpdated;

        protected enum MessageHandlerType
        {
            HeaderDelimited,
            LengthHeaderDelimited,
            NewLineDelimited
        }

        protected abstract MessageHandlerType MessageHandler { get; }

        protected void SetupJsonRPC()
        {
            var formatter = new SystemTextJsonFormatter { JsonSerializerOptions = RequestSerializeOption };
            IJsonRpcMessageHandler handler = MessageHandler switch
            {
                MessageHandlerType.HeaderDelimited => new HeaderDelimitedMessageHandler(ClientPipe, formatter),
                MessageHandlerType.LengthHeaderDelimited => new LengthHeaderMessageHandler(ClientPipe, formatter),
                MessageHandlerType.NewLineDelimited => new NewLineDelimitedMessageHandler(ClientPipe, formatter),
                _ => throw new ArgumentOutOfRangeException()
            };

            RPC = new JsonRpc(handler, new JsonRPCPublicAPI(Context.API));

            RPC.AddLocalRpcMethod("UpdateResults", new Action<string, JsonRPCQueryResponseModel>((trimmedQuery, response) =>
            {
                var results = ParseResults(response);
                ResultsUpdated?.Invoke(this,
                    new ResultUpdatedEventArgs { Query = new Query() { TrimmedQuery = trimmedQuery }, Results = results });
            }));
            RPC.SynchronizationContext = null;
            RPC.StartListening();
        }

        public virtual async Task ReloadDataAsync()
        {
            try
            {
                await RPC.InvokeAsync("reload_data", Context);
            }
            catch (RemoteMethodNotFoundException)
            {
                // Ignored
            }
            catch (ConnectionLostException)
            {
                // Ignored
            }
            catch (Exception e)
            {
                Context.API.LogException(ClassName, $"Failed to call reload_data for plugin {Context.CurrentPluginMetadata.Name}", e);
            }
        }

        internal TimeSpan DisposeCloseTimeout { get; set; } = TimeSpan.FromSeconds(2);

        protected async ValueTask DisposeJsonRPCAsync()
        {
            var rpc = RPC;
            RPC = null;
            if (rpc != null)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(DisposeCloseTimeout);
                    var closeTask = rpc.InvokeWithCancellationAsync("close", arguments: null, cancellationToken: closeCts.Token);
                    await closeTask.WaitAsync(DisposeCloseTimeout).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or ObjectDisposedException)
                {
                    Context?.API?.LogWarn(ClassName, $"Timed out or cancelled waiting for close on plugin {Context?.CurrentPluginMetadata?.Name}");
                }
                catch (RemoteMethodNotFoundException)
                {
                    // Ignored
                }
                catch (ConnectionLostException)
                {
                    // Ignored
                }
                catch (Exception e)
                {
                    Context?.API?.LogException(ClassName, $"Failed to call close for plugin {Context?.CurrentPluginMetadata?.Name}", e);
                }
                finally
                {
                    rpc.Dispose();
                }
            }

            ErrorStream?.Dispose();
            ErrorStream = null;
        }

        public virtual ValueTask DisposeAsync()
        {
            return DisposeJsonRPCAsync();
        }
    }
}
