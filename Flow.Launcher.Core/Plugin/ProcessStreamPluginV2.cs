using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Plugin;
using Meziantou.Framework.Win32;
using Nerdbank.Streams;

#nullable enable

namespace Flow.Launcher.Core.Plugin
{
    internal abstract class ProcessStreamPluginV2 : JsonRPCPluginV2
    {
        private static readonly JobObject _jobObject = new();

        static ProcessStreamPluginV2()
        {
            _jobObject.SetLimits(new JobObjectLimits()
            {
                Flags = JobObjectLimitFlags.KillOnJobClose | JobObjectLimitFlags.DieOnUnhandledException |
                        JobObjectLimitFlags.SilentBreakawayOk
            });

            _jobObject.AssignProcess(Process.GetCurrentProcess());
        }

        protected sealed override IDuplexPipe ClientPipe { get; set; } = null!;

        protected abstract ProcessStartInfo StartInfo { get; set; }

        protected Process ClientProcess { get; set; } = null!;

        public override async Task InitAsync(PluginInitContext context)
        {
            StartInfo.EnvironmentVariables["FLOW_VERSION"] = Constant.Version;
            StartInfo.EnvironmentVariables["FLOW_PROGRAM_DIRECTORY"] = Constant.ProgramDirectory;
            StartInfo.EnvironmentVariables["FLOW_APPLICATION_DIRECTORY"] = Constant.ApplicationDirectory;

            StartInfo.RedirectStandardError = true;
            StartInfo.RedirectStandardInput = true;
            StartInfo.RedirectStandardOutput = true;
            StartInfo.CreateNoWindow = true;
            StartInfo.UseShellExecute = false;
            StartInfo.WorkingDirectory = context.CurrentPluginMetadata.PluginDirectory;

            var process = Process.Start(StartInfo);
            ArgumentNullException.ThrowIfNull(process);
            ClientProcess = process;
            _jobObject.AssignProcess(ClientProcess);

            SetupPipe(ClientProcess);

            ErrorStream = ClientProcess.StandardError;

            await base.InitAsync(context);
        }

        private void SetupPipe(Process process)
        {
            var (reader, writer) = (PipeReader.Create(process.StandardOutput.BaseStream),
                PipeWriter.Create(process.StandardInput.BaseStream));
            ClientPipe = new DuplexPipe(reader, writer);
        }

        public override async Task ReloadDataAsync()
        {
            var oldProcess = ClientProcess;
            await DisposeJsonRPCAsync();
            await TerminateProcessAsync(oldProcess);
            ClientProcess = null!;

            var newProcess = Process.Start(StartInfo);
            ArgumentNullException.ThrowIfNull(newProcess);
            ClientProcess = newProcess;
            _jobObject.AssignProcess(ClientProcess);

            SetupPipe(ClientProcess);
            ErrorStream = ClientProcess.StandardError;

            SetupJsonRPC();
            _ = ReadErrorAsync();
            await InitializeJsonRPCAsync(Context);
            await base.ReloadDataAsync();
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await TerminateProcessAsync(ClientProcess);
            ClientProcess = null!;
        }

        private static async ValueTask TerminateProcessAsync(Process? process)
        {
            if (process == null)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    using var timeoutCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await process.WaitForExitAsync(timeoutCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Avoid hanging Flow.Launcher shutdown/reload if a wedged plugin process does not exit promptly.
            }
            catch (InvalidOperationException)
            {
                // Process already exited or was never started
            }
            catch (Win32Exception)
            {
                // Process already exited or cannot be terminated
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
