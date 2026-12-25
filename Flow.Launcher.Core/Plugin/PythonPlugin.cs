using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.Core.Plugin
{
    internal class PythonPlugin : JsonRPCPlugin
    {
        private readonly ProcessStartInfo _startInfo;

        public PythonPlugin(string filename)
        {
            _startInfo = new ProcessStartInfo
            {
                FileName = filename,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            var path = Path.Combine(Constant.ProgramDirectory, JsonRPC);
            _startInfo.EnvironmentVariables["PYTHONPATH"] = path;
            // Prevent Python from writing .py[co] files.
            // Because .pyc contains location infos which will prevent python portable.
            _startInfo.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";

            _startInfo.EnvironmentVariables["FLOW_VERSION"] = Constant.Version;
            _startInfo.EnvironmentVariables["FLOW_PROGRAM_DIRECTORY"] = Constant.ProgramDirectory;
            _startInfo.EnvironmentVariables["FLOW_APPLICATION_DIRECTORY"] = Constant.ApplicationDirectory;
        }

        protected override Task<Stream> RequestAsync(JsonRPCRequestModel request, CancellationToken token = default)
        {
            var startInfo = CreateStartInfo(_startInfo, 2, JsonSerializer.Serialize(request, RequestSerializeOption), copyEnvironment: true);

            return ExecuteAsync(startInfo, token);
        }

        protected override string Request(JsonRPCRequestModel rpcRequest, CancellationToken token = default)
        {
            var startInfo = CreateStartInfo(_startInfo, 2, JsonSerializer.Serialize(rpcRequest, RequestSerializeOption), copyEnvironment: true);
            // TODO: Async Action
            return Execute(startInfo);
        }

        private const string BootstrapScript =
            """
            import os, runpy, sys
            for key in ('FLOW_PLUGIN_ROOT', 'FLOW_PLUGIN_LIB', 'FLOW_PLUGIN_PYWIN32_LIB', 'FLOW_PLUGIN_PYWIN32', 'FLOW_PLUGIN_DIR'):
                value = os.environ.get(key)
                if value:
                    sys.path.append(value)
            runpy.run_path(os.environ['FLOW_PLUGIN_ENTRY'], None, '__main__')
            """;

        internal static string BuildBootstrapScript() => BootstrapScript;

        internal static void ConfigurePythonEntryEnvironment(ProcessStartInfo startInfo, string pluginDirectory, string executeFilePath)
        {
            var libDirectory = Path.Combine(pluginDirectory, "lib");
            var libPyWin32Directory = Path.Combine(libDirectory, "win32");
            var libPyWin32LibDirectory = Path.Combine(libPyWin32Directory, "lib");

            startInfo.EnvironmentVariables["FLOW_PLUGIN_ROOT"] = pluginDirectory;
            startInfo.EnvironmentVariables["FLOW_PLUGIN_LIB"] = libDirectory;
            startInfo.EnvironmentVariables["FLOW_PLUGIN_PYWIN32_LIB"] = libPyWin32LibDirectory;
            startInfo.EnvironmentVariables["FLOW_PLUGIN_PYWIN32"] = libPyWin32Directory;
            startInfo.EnvironmentVariables["FLOW_PLUGIN_DIR"] = Path.Combine(pluginDirectory, "plugin");
            startInfo.EnvironmentVariables["FLOW_PLUGIN_ENTRY"] = executeFilePath;
        }

        public override async Task InitAsync(PluginInitContext context)
        {
            // Run .py files via a static `-c` bootstrap that reads paths from environment variables,
            // preventing code injection from quotes/backslashes/newlines in plugin paths.
            if (context.CurrentPluginMetadata.ExecuteFilePath.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
            {
                ConfigurePythonEntryEnvironment(
                    _startInfo,
                    context.CurrentPluginMetadata.PluginDirectory,
                    context.CurrentPluginMetadata.ExecuteFilePath);

                _startInfo.ArgumentList.Add("-c");
                _startInfo.ArgumentList.Add(BuildBootstrapScript());
                // Plugins always expect the JSON data to be in the third argument
                // (we're always setting it as _startInfo.ArgumentList[2] = ...).
                _startInfo.ArgumentList.Add("");
            }
            // Run .pyz files as is
            else
            {
                // No need for -B flag because we're using PYTHONDONTWRITEBYTECODE env variable now,
                // but the plugins still expect data to be sent as the third argument, so we're keeping
                // the flag here, even though it's not necessary anymore.
                _startInfo.ArgumentList.Add("-B");
                _startInfo.ArgumentList.Add(context.CurrentPluginMetadata.ExecuteFilePath);
                // Plugins always expect the JSON data to be in the third argument
                // (we're always setting it as _startInfo.ArgumentList[2] = ...).
                _startInfo.ArgumentList.Add("");
            }

            _startInfo.WorkingDirectory = context.CurrentPluginMetadata.PluginDirectory;
            await base.InitAsync(context);
        }
    }
}
