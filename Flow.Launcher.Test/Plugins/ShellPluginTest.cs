using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Shell;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test.Plugins
{
    [TestFixture]
    public class ShellPluginTest
    {
        private const string ClosePrompt = "Press any key to close...";

        [TearDown]
        public void TearDown()
        {
            typeof(Main)
                .GetProperty(nameof(Main.Context), BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, null);
        }

        private static ProcessStartInfo Create(
            string command = "test",
            Shell shell = Shell.Cmd,
            bool leaveShellOpen = false,
            bool closeShellAfterPress = false,
            bool useWindowsTerminal = false,
            bool runAsAdmin = false,
            CustomTemplateShellConfig customConfig = null)
            => Main.CreateProcessStartInfo(
                command,
                shell,
                leaveShellOpen,
                closeShellAfterPress,
                useWindowsTerminal,
                runAsAdmin,
                ClosePrompt,
                customConfig);

        #region CMD

        [Test]
        public void Cmd_ShouldPreserveQuotedCommands()
        {
            var info = Create(
                command: "\"cmd.exe\"",
                shell: Shell.Cmd);

            Assert.That(info.FileName, Is.EqualTo("cmd.exe"));
            Assert.That(info.Arguments, Is.EqualTo("/c \"cmd.exe\""));
            Assert.That(info.ArgumentList, Is.Empty);
        }

        [Test]
        public void Cmd_ShouldUseArgumentListForWindowsTerminal()
        {
            var info = Create(
                command: "\"cmd.exe\"",
                shell: Shell.Cmd,
                useWindowsTerminal: true);

            Assert.That(info.FileName, Is.EqualTo("wt.exe"));
            Assert.That(info.ArgumentList, Is.EqualTo(["cmd", "/c", "\"cmd.exe\""]));
            Assert.That(info.Arguments, Is.Empty);
        }

        [TestCase(true, "/k")]
        [TestCase(false, "/c")]
        public void Cmd_UsesCorrectShellSwitch(bool leaveShellOpen, string expectedSwitch)
        {
            const string command = "test";
            var info = Create(
                command: command,
                leaveShellOpen: leaveShellOpen,
                shell: Shell.Cmd);

            Assert.That(info.Arguments, Is.EqualTo($"{expectedSwitch} {command}"));
        }

        [Test]
        public void Cmd_CloseShellAfterPress_AppendsPause()
        {
            const string command = "test";
            var info = Create(
                command: command,
                closeShellAfterPress: true,
                shell: Shell.Cmd);

            Assert.That(info.Arguments, Is.EqualTo($"/c {command} && echo {ClosePrompt} && pause > nul"));
        }

        [Test]
        public void Cmd_TrimsCommandWhitespace()
        {
            var info = Create(
                command: "  dir  ",
                shell: Shell.Cmd);

            Assert.That(info.Arguments, Is.EqualTo("/c dir"));
        }

        [Test]
        public void Cmd_WithSpacesAndQuotes_PassesThroughUnchanged()
        {
            var info = Create(
                command: "\"C:\\Program Files\\app.exe\" --flag",
                shell: Shell.Cmd);

            Assert.That(info.Arguments, Is.EqualTo("/c \"C:\\Program Files\\app.exe\" --flag"));
        }

        #endregion

        #region PowerShell

        [Test]
        public void Powershell_DirectExecution()
        {
            var info = Create(shell: Shell.Powershell);

            Assert.That(info.FileName, Is.EqualTo("powershell.exe"));
            Assert.That(info.ArgumentList, Is.EqualTo(["-Command", "test;"]));
        }

        [Test]
        public void Powershell_WithSpecialCharacters_PassesThrough()
        {
            var info = Create(
                command: "$env:USERNAME",
                shell: Shell.Powershell);

            Assert.That(info.ArgumentList, Is.EqualTo(["-Command", "$env:USERNAME;"]));
        }

        [Test]
        public void Powershell_CloseShellAfterPress_AppendsPrompt()
        {
            var info = Create(
                shell: Shell.Powershell,
                closeShellAfterPress: true);

            var commandArg = info.ArgumentList.Last();
            Assert.That(commandArg, Does.Contain($"Write-Host '{ClosePrompt}'"));
        }

        [Test]
        public void Powershell_WT_UsesWindowsTerminal()
        {
            var info = Create(
                shell: Shell.Powershell,
                useWindowsTerminal: true);

            Assert.That(info.FileName, Is.EqualTo("wt.exe"));
            Assert.That(info.ArgumentList, Does.Contain("powershell"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Powershell_AddsNoExitOnlyWhenLeaveShellOpen(bool leaveShellOpen)
        {
            var info = Create(
                shell: Shell.Powershell,
                leaveShellOpen: leaveShellOpen);

            Assert.That(info.ArgumentList, leaveShellOpen
                ? Does.Contain("-NoExit")
                : Does.Not.Contain("-NoExit"));
        }

        [Test]
        public void Powershell_LeaveShellOpen_IncludesCommandSwitch()
        {
            var info = Create(
                shell: Shell.Powershell,
                leaveShellOpen: true);

            Assert.That(info.ArgumentList, Does.Contain("-Command"));
        }

        #endregion

        #region Pwsh

        [Test]
        public void Pwsh_AlwaysAddsCommandSwitch()
        {
            var info = Create(shell: Shell.Pwsh);

            Assert.That(info.FileName, Is.EqualTo("pwsh.exe"));
            Assert.That(info.ArgumentList, Does.Contain("-Command"));
        }

        [TestCase(@"\", true)]
        [TestCase(@"/", true)]
        [TestCase(@"\\", true)]
        [TestCase(@"//", true)]
        [TestCase(@"\\server", true)]
        [TestCase(@"\\server\", true)]
        [TestCase(@"//server", true)]
        [TestCase(@"//server/", true)]
        [TestCase(@"\\\server", true)]
        [TestCase(@"\/server", true)]
        [TestCase(@"\\server\share", false)]
        [TestCase(@"//server/share", false)]
        [TestCase(@"\\server\share\dir\", false)]
        [TestCase(@"C:\Windows", false)]
        public void IsIncompleteUncPrefix_BlocksOnlyIncompleteNetworkPrefixes(string path, bool expected)
        {
            Assert.That(Main.IsIncompleteUncPrefix(path), Is.EqualTo(expected));
        }

        [Test]
        public async Task QueryAsync_TimesOutSynchronousBlockedProbeWithoutHangingCallerAsync()
        {
            var api = new Mock<IPublicAPI>();
            api.Setup(a => a.LoadSettingJsonStorage<Flow.Launcher.Plugin.Shell.Settings>())
                .Returns(new Flow.Launcher.Plugin.Shell.Settings());
            api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);

            using var release = new ManualResetEventSlim();
            var plugin = new Main
            {
                AutocompleteTimeout = TimeSpan.FromMilliseconds(100),
                AutocompleteCollector = (_, _, _) =>
                {
                    release.Wait(TimeSpan.FromSeconds(5));
                    return ["never-returned"];
                }
            };
            await plugin.InitAsync(new PluginInitContext { API = api.Object });

            var sw = Stopwatch.StartNew();
            var results = await plugin.QueryAsync(new Query { Search = @"C:\slow\" }, CancellationToken.None);
            sw.Stop();
            release.Set();

            Assert.Multiple(() =>
            {
                Assert.That(results.Select(r => r.Title), Does.Contain(@"C:\slow\"));
                Assert.That(results.Select(r => r.Title), Does.Not.Contain("never-returned"));
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1500));
            });
        }

        [Test]
        public async Task QueryAsync_PrefixPushdown_ReturnsOnlyMatchingEntriesAsync()
        {
            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"fl-shell-prefix-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(tempDir);
            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "alpha.txt"), "");
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "alphabet.log"), "");
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "beta.txt"), "");

                var api = new Mock<IPublicAPI>();
                api.Setup(a => a.LoadSettingJsonStorage<Flow.Launcher.Plugin.Shell.Settings>())
                    .Returns(new Flow.Launcher.Plugin.Shell.Settings());
                api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);

                var plugin = new Main();
                await plugin.InitAsync(new PluginInitContext { API = api.Object });

                var prefix = System.IO.Path.Combine(tempDir, "alp");
                var results = await plugin.QueryAsync(new Query { Search = prefix }, CancellationToken.None);
                var titles = results.Select(r => r.Title).ToList();

                // Double-backslash separator must also slice dir/prefix cleanly without passing backslashes into searchPattern.
                var doubleSepQuery = $"{tempDir}\\\\alp";
                var doubleSepResults = await plugin.QueryAsync(new Query { Search = doubleSepQuery }, CancellationToken.None);

                Assert.Multiple(() =>
                {
                    Assert.That(titles, Does.Contain(System.IO.Path.Combine(tempDir, "alpha.txt")));
                    Assert.That(titles, Does.Contain(System.IO.Path.Combine(tempDir, "alphabet.log")));
                    Assert.That(titles, Does.Not.Contain(System.IO.Path.Combine(tempDir, "beta.txt")));
                    Assert.That(doubleSepResults.Select(r => r.Title), Does.Contain($"{tempDir}\\\\alpha.txt"));
                });

                // Calling QueryAsync repeatedly with disposed CancellationTokens must NOT leak AutocompleteProbeGate slots.
                for (var i = 0; i < 4; i++)
                {
                    var disposedCts = new CancellationTokenSource();
                    var disposedToken = disposedCts.Token;
                    disposedCts.Dispose();
                    _ = await plugin.QueryAsync(new Query { Search = prefix }, disposedToken);
                }

                var afterDisposed = await plugin.QueryAsync(new Query { Search = prefix }, CancellationToken.None);
                Assert.That(afterDisposed.Select(r => r.Title), Does.Contain(System.IO.Path.Combine(tempDir, "alpha.txt")));
            }
            finally
            {
                if (System.IO.Directory.Exists(tempDir))
                    System.IO.Directory.Delete(tempDir, true);
            }
        }

        [Test]
        public async Task QueryAsync_WithIncompleteUncOrCanceledToken_ReturnsCurrentCommandWithoutBlockingAsync()
        {
            var api = new Mock<IPublicAPI>();
            api.Setup(a => a.LoadSettingJsonStorage<Flow.Launcher.Plugin.Shell.Settings>())
                .Returns(new Flow.Launcher.Plugin.Shell.Settings());
            api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);

            var plugin = new Main();
            await plugin.InitAsync(new PluginInitContext { API = api.Object });

            var uncResults = await plugin.QueryAsync(new Query { Search = @"\\nonexistent-host" }, CancellationToken.None);
            Assert.That(uncResults.Select(r => r.Title), Does.Contain(@"\\nonexistent-host"));

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceledResults = await plugin.QueryAsync(new Query { Search = @"C:\Windows\" }, cts.Token);
            Assert.That(canceledResults.Select(r => r.Title), Does.Contain(@"C:\Windows\"));
        }

        [Test]
        public void DefaultShellSettings_DoNotElevateCommandsByDefault()
        {
            var settings = new Flow.Launcher.Plugin.Shell.Settings();
            Assert.That(settings.RunAsAdministrator, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Pwsh_AddsNoExitOnlyWhenLeaveShellOpen(bool leaveShellOpen)
        {
            var info = Create(
                shell: Shell.Pwsh,
                leaveShellOpen: leaveShellOpen);

            Assert.That(
                info.ArgumentList, 
                leaveShellOpen
                    ? Does.Contain("-NoExit")
                    : Does.Not.Contain("-NoExit")
                );
        }

        [Test]
        public void Pwsh_CloseShellAfterPress_AppendsPrompt()
        {
            var info = Create(
                shell: Shell.Pwsh,
                closeShellAfterPress: true);

            var commandArg = info.ArgumentList.Last();
            Assert.That(commandArg, Does.Contain($"Write-Host '{ClosePrompt}'"));
        }

        #endregion

        #region RunCommand

        [Test]
        public void RunCommand_SingleWord_SetsFileName()
        {
            var info = Create(
                command: "notepad",
                shell: Shell.RunCommand);

            Assert.That(info.FileName, Is.EqualTo("notepad"));
            Assert.That(info.Arguments, Is.Empty);
        }

        [Test]
        public void RunCommand_UnknownExecutable_SetsWholeCommandAsFileName()
        {
            var info = Create(
                command: "nonexistentapp123 argument",
                shell: Shell.RunCommand);

            Assert.That(info.FileName, Is.EqualTo("nonexistentapp123 argument"));
        }

        [Test]
        public void RunCommand_UnknownQuotedExecutable_SetsWholeCommandAsFileName()
        {
            var info = Create(
                command: "\"C:\\nonexistent\\app.exe\" --flag",
                shell: Shell.RunCommand);

            Assert.That(info.FileName, Is.EqualTo("\"C:\\nonexistent\\app.exe\" --flag"));
        }

        [Test]
        public void RunCommand_QuotedPathNoArgs_ExtractsFileName()
        {
            var systemDir = Environment.SystemDirectory;
            var info = Create(
                command: $"\"{systemDir}\\cmd.exe\"",
                shell: Shell.RunCommand);

            Assert.That(info.FileName, Is.EqualTo($"{systemDir}\\cmd.exe"));
            Assert.That(info.Arguments, Is.Empty);
        }

        [Test]
        public void RunCommand_QuotedPath_WithQuotedArgs_Preserved()
        {
            var systemDir = Environment.SystemDirectory;
            var info = Create(
                command: $"\"{systemDir}\\cmd.exe\" /c echo \"hello world\"",
                shell: Shell.RunCommand);

            Assert.That(info.FileName, Is.EqualTo($"{systemDir}\\cmd.exe"));
            Assert.That(info.Arguments, Is.EqualTo("/c echo \"hello world\""));
        }

        [Test]
        public void RunCommand_UsesArgumentsForCommandTail()
        {
            var info = Create(
                command: "cmd /c echo hello",
                shell: Shell.RunCommand);

            Assert.That(info.FileName, Is.EqualTo("cmd"));
            Assert.That(info.Arguments, Is.EqualTo("/c echo hello"));
        }

        [Test]
        public void RunCommand_QuotedExecutablePath_ExtractsFileName()
        {
            var systemDir = Environment.SystemDirectory;
            var info = Create(
                command: $"\"{systemDir}\\cmd.exe\" /c echo hello",
                shell: Shell.RunCommand);

            Assert.That(info.FileName, Is.EqualTo($"{systemDir}\\cmd.exe"));
            Assert.That(info.Arguments, Is.EqualTo("/c echo hello"));
        }

        #endregion

        #region CustomTemplate

        [Test]
        public void CustomTemplate_NullConfig_LeavesFileNameAsEmptyString()
        {
            var info = Create(
                command: "notepad",
                shell: Shell.CustomTemplate);

            Assert.That(info.FileName, Is.Empty);
        }

        [TestCase("")]
        [TestCase("  ")]
        public void CustomTemplate_EmptyExecutablePath_LeavesFileNameAsEmptyString(string exePath)
        {
            var config = new CustomTemplateShellConfig { ExecutablePath = exePath };
            var info = Create(
                command: "notepad",
                shell: Shell.CustomTemplate,
                customConfig: config);

            Assert.That(info.FileName, Is.Empty);
        }


        [TestCase("cmd.exe", "/c \"{command}\"", "dir", "/c \"dir\"")]
        [TestCase("powershell.exe", "-Command \"{command};\"", "Get-Process", "-Command \"Get-Process;\"")]
        [TestCase("wsl.exe", "{command}", "ls", "ls")]
        public void CustomTemplate_ReplacesCommandPlaceholder(
            string exePath, string template, string command, string expectedArgs)
        {
            var config = new CustomTemplateShellConfig
            {
                ExecutablePath = exePath,
                ArgumentsTemplate = template
            };
            var info = Create(
                command: command,
                shell: Shell.CustomTemplate,
                customConfig: config);

            Assert.That(info.FileName, Is.EqualTo(exePath));
            Assert.That(info.Arguments, Is.EqualTo(expectedArgs));
        }

        [TestCase("")]
        [TestCase("  ")]
        public void CustomTemplate_EmptyTemplate_DoesNotSetArguments(string template)
        {
            var config = new CustomTemplateShellConfig
            {
                ExecutablePath = "pwsh.exe",
                ArgumentsTemplate = template
            };
            var info = Create(
                command: "Get-Process",
                shell: Shell.CustomTemplate,
                customConfig: config);

            Assert.That(info.FileName, Is.EqualTo("pwsh.exe"));
            Assert.That(info.Arguments, Is.Empty);
        }

        [Test]
        public void CustomTemplate_TrimsExecutablePath()
        {
            var config = new CustomTemplateShellConfig
            {
                ExecutablePath = "  pwsh.exe  ",
                ArgumentsTemplate = "-Command \"{command};\""
            };
            var info = Create(
                command: "Get-Process",
                shell: Shell.CustomTemplate,
                customConfig: config);

            Assert.That(info.FileName, Is.EqualTo("pwsh.exe"));
        }

        [Test]
        public void CustomTemplate_StripsQuotesFromExecutablePath()
        {
            var config = new CustomTemplateShellConfig
            {
                ExecutablePath = "\"C:\\Program Files\\pwsh.exe\"",
                ArgumentsTemplate = "-Command \"{command};\""
            };
            var info = Create(
                command: "Get-Process",
                shell: Shell.CustomTemplate,
                customConfig: config);

            Assert.That(info.FileName, Is.EqualTo("C:\\Program Files\\pwsh.exe"));
        }

        [Test]
        public void CustomTemplate_ExpandsEnvironmentVariablesInExecutablePath()
        {
            var config = new CustomTemplateShellConfig
            {
                ExecutablePath = "%USERPROFILE%\\pwsh.exe",
                ArgumentsTemplate = "-Command \"{command};\""
            };
            var info = Create(
                command: "Get-Process",
                shell: Shell.CustomTemplate,
                customConfig: config);

            var expectedPath = Environment.ExpandEnvironmentVariables("%USERPROFILE%\\pwsh.exe");
            Assert.That(info.FileName, Is.EqualTo(expectedPath));
        }

        [Test]
        public void CustomTemplate_ExpandsEnvironmentVariablesInTemplate()
        {
            var config = new CustomTemplateShellConfig
            {
                ExecutablePath = "cmd.exe",
                ArgumentsTemplate = "/c \"%USERPROFILE%\\{command}\""
            };
            var info = Create(
                command: "test.cmd",
                shell: Shell.CustomTemplate,
                customConfig: config);

            var expectedArg = $"/c \"{Environment.ExpandEnvironmentVariables("%USERPROFILE%")}\\test.cmd\"";
            Assert.That(info.Arguments, Is.EqualTo(expectedArg));
        }

        #endregion

        #region Common

        [Test]
        public void Query_AssignsCommandAsStableRecordKey()
        {
            const string command = "echo flow-history-record-key";
            var api = new Mock<IPublicAPI>();
            api.Setup(x => x.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
            api.Setup(x => x.LoadSettingJsonStorage<Settings>()).Returns(new Settings());

            var plugin = new Main();
            plugin.Init(new PluginInitContext { API = api.Object });

            var result = plugin.Query(new Query { Search = command }).First(r => r.Title == command);

            Assert.That(result.RecordKey, Is.EqualTo(command));
        }

        [TestCase(false, "")]
        [TestCase(true, "runas")]
        public void SetsRunAsAdminVerb(bool runAsAdmin, string expectedVerb)
        {
            var info = Create(runAsAdmin: runAsAdmin);

            Assert.That(info.Verb, Is.EqualTo(expectedVerb));
        }

        [TestCase(Shell.Cmd)]
        [TestCase(Shell.Powershell)]
        [TestCase(Shell.Pwsh)]
        [TestCase(Shell.RunCommand)]
        [TestCase(Shell.CustomTemplate)]
        public void SetsWorkingDirectory(Shell shell)
        {
            var info = Create(shell: shell);

            var expected = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.That(info.WorkingDirectory, Is.EqualTo(expected));
        }

        [TestCase(Shell.Cmd)]
        [TestCase(Shell.Powershell)]
        [TestCase(Shell.Pwsh)]
        [TestCase(Shell.RunCommand)]
        [TestCase(Shell.CustomTemplate)]
        public void SetsUseShellExecute(Shell shell)
        {
            var info = Create(shell: shell);

            Assert.That(info.UseShellExecute, Is.True);
        }

        [TestCase(Shell.Cmd)]
        [TestCase(Shell.Powershell)]
        [TestCase(Shell.Pwsh)]
        [TestCase(Shell.RunCommand)]
        [TestCase(Shell.CustomTemplate)]
        public void ExpandsEnvironmentVariables(Shell shell)
        {
            var expandedPath = Environment.ExpandEnvironmentVariables("%USERPROFILE%\\test");

            CustomTemplateShellConfig config = null;
            if (shell == Shell.CustomTemplate)
            {
                config = new CustomTemplateShellConfig
                {
                    ExecutablePath = "cmd.exe",
                    ArgumentsTemplate = "/c \"{command}\""
                };
            }

            var info = Create(
                command: "%USERPROFILE%\\test",
                shell: shell,
                customConfig: config);

            switch (shell)
            {
                case Shell.Cmd:
                    Assert.That(info.Arguments, Is.EqualTo($"/c {expandedPath}"));
                    break;
                case Shell.Powershell:
                case Shell.Pwsh:
                    Assert.That(info.ArgumentList, Does.Contain(expandedPath + ";"));
                    break;
                case Shell.RunCommand:
                    Assert.That(info.FileName, Is.EqualTo(expandedPath));
                    break;
                case Shell.CustomTemplate:
                    Assert.That(info.Arguments, Is.EqualTo($"/c \"{expandedPath}\""));
                    break;
            }
        }

        #endregion


    }
}
