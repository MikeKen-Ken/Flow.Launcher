using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.Core.Plugin
{
    /// <summary>
    /// Execution of JavaScript & TypeScript plugins
    /// </summary>
    internal class NodePlugin : JsonRPCPlugin
    {
        private readonly ProcessStartInfo _startInfo;

        public NodePlugin(string filename)
        {
            _startInfo = new ProcessStartInfo
            {
                FileName = filename,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
        }

        protected override Task<Stream> RequestAsync(JsonRPCRequestModel request, CancellationToken token = default)
        {
            var startInfo = CreateStartInfo(_startInfo, 1, JsonSerializer.Serialize(request, RequestSerializeOption));
            return ExecuteAsync(startInfo, token);
        }

        protected override string Request(JsonRPCRequestModel rpcRequest, CancellationToken token = default)
        {
            var startInfo = CreateStartInfo(_startInfo, 1, JsonSerializer.Serialize(rpcRequest, RequestSerializeOption));
            return Execute(startInfo);
        }

        public override async Task InitAsync(PluginInitContext context)
        {
            _startInfo.ArgumentList.Add(context.CurrentPluginMetadata.ExecuteFilePath);
            _startInfo.ArgumentList.Add(string.Empty);
            _startInfo.WorkingDirectory = context.CurrentPluginMetadata.PluginDirectory;
            await base.InitAsync(context);
        }
    }
}
