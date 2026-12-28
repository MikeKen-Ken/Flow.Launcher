using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Flow.Launcher.Core;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Infrastructure;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
[Category("BuildGate")]
public class BuildAndPackagingGateTests
{
    private static readonly string[] DeadDependencies =
    [
        "FSharp.Core.dll",
        "System.Linq.Async.dll",
        "Microsoft.Extensions.Hosting.dll",
        "Droplex.dll"
    ];

    private static readonly string[] WinRtAssemblies =
    [
        "Microsoft.Windows.SDK.NET.dll",
        "WinRT.Runtime.dll"
    ];

    private static readonly string ExpectedWinRtRelativeDirectory =
        Path.Combine("Plugins", "Flow.Launcher.Plugin.Program");

    private static readonly string[] RequiredLockfiles =
    [
        "Flow.Launcher/packages.lock.json",
        "Flow.Launcher.Core/packages.lock.json",
        "Flow.Launcher.Infrastructure/packages.lock.json",
        "Flow.Launcher.Plugin/packages.lock.json"
    ];

    [Test]
    public void ConstantVersion_AndCiFormats_PassBothUpdaterSemVerAndPluginManagerParsers()
    {
        Assert.That(Constant.Version, Is.Not.Null.And.Not.Empty, "Constant.Version must not be empty.");

        var validVersions = new[]
        {
            "1.0.0",
            "2.1.3",
            "2.1.3.42",
            "2.1.3-ci42",
            "2.1.3.999",
            Constant.Version
        };

        Assert.Multiple(() =>
        {
            foreach (var version in validVersions)
            {
                var updaterOk = Updater.TryNormalizeVersion(version, out var semver, out var fourthPart);
                Assert.That(updaterOk, Is.True, $"Updater.TryNormalizeVersion failed for '{version}'.");
                Assert.That(semver, Is.Not.Null, $"Normalized SemVer was null for '{version}'.");
                Assert.That(fourthPart, Is.GreaterThanOrEqualTo(0));

                var pluginManagerOk = PluginManager.TryParseAppVersion(version, out var sysVer);
                Assert.That(pluginManagerOk, Is.True, $"PluginManager.TryParseAppVersion failed for '{version}'.");
                Assert.That(sysVer, Is.Not.Null, $"Parsed System.Version was null for '{version}'.");
            }

            Assert.That(Updater.TryNormalizeVersion("", out _, out _), Is.False);
            Assert.That(Updater.TryNormalizeVersion("2.1", out _, out _), Is.False);
            Assert.That(Updater.TryNormalizeVersion("abc", out _, out _), Is.False);
            Assert.That(PluginManager.TryParseAppVersion("", out _), Is.False);
            Assert.That(PluginManager.TryParseAppVersion("abc", out _), Is.False);
        });

        Assert.That(Updater.TryNormalizeVersion("2.1.3.41", out var v41, out var p41), Is.True);
        Assert.That(Updater.TryNormalizeVersion("2.1.3.42", out var v42, out var p42), Is.True);
        Assert.That(Updater.TryNormalizeVersion("2.1.4", out var v214, out var p214), Is.True);
        Assert.That(Updater.TryNormalizeVersion("2.1.3-ci42", out var vCi42, out var pCi42), Is.True);
        Assert.That(Updater.TryNormalizeVersion("2.1.3", out var v213, out var p213), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(Updater.CompareVersions(v41, p41, v42, p42), Is.LessThan(0));
            Assert.That(Updater.CompareVersions(v42, p42, v214, p214), Is.LessThan(0));
            Assert.That(Updater.CompareVersions(vCi42, pCi42, v213, p213), Is.LessThan(0));
            Assert.That(Updater.CompareVersions(v213, p213, v42, p42), Is.LessThan(0));
            Assert.That(Updater.CompareVersions(v42, p42, v42, p42), Is.EqualTo(0));
        });
    }

    [Test]
    public void PackagingConfigs_ExcludePdb_SinkWinRt_AndAlignLockfiles()
    {
        var repoRoot = FindRepoRoot();

        // 1. Verify Scripts/flowlauncher.nuspec
        var nuspecPath = Path.Combine(repoRoot, "Scripts", "flowlauncher.nuspec");
        Assert.That(File.Exists(nuspecPath), Is.True, $"Missing {nuspecPath}");
        var nuspecDoc = XDocument.Load(nuspecPath);
        var projectUrl = nuspecDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "projectUrl")?.Value?.Trim() ?? "";
        var iconUrl = nuspecDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "iconUrl")?.Value?.Trim() ?? "";
        var fileNodes = nuspecDoc.Descendants().Where(e => e.Name.LocalName == "file").ToList();
        Assert.That(fileNodes, Is.Not.Empty, "flowlauncher.nuspec must contain <file> elements.");

        var excludes = fileNodes
            .SelectMany(f => (f.Attribute("exclude")?.Value ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Multiple(() =>
        {
            Assert.That(excludes, Does.Contain("*.pdb"));
            Assert.That(excludes, Does.Contain(@"**\*.pdb"));
            Assert.That(excludes, Does.Contain("*.xml"));
            Assert.That(excludes, Does.Contain(@"**\*.xml"));
            Assert.That(excludes, Does.Contain("createdump.exe"));
            Assert.That(projectUrl, Does.StartWith("https://github.com/MikeKen-Ken/Flow.Launcher"));
            Assert.That(iconUrl, Does.StartWith("https://raw.githubusercontent.com/MikeKen-Ken/Flow.Launcher/"));
        });

        // 2. Verify Net9.0-SelfContained.pubxml
        var pubxmlPath = Path.Combine(repoRoot, "Flow.Launcher", "Properties", "PublishProfiles", "Net9.0-SelfContained.pubxml");
        Assert.That(File.Exists(pubxmlPath), Is.True, $"Missing {pubxmlPath}");
        var pubxmlDoc = XDocument.Load(pubxmlPath);
        var targetFramework = pubxmlDoc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "TargetFramework")?.Value?.Trim();
        Assert.That(targetFramework, Is.EqualTo("net9.0-windows"),
            "Net9.0-SelfContained.pubxml must target net9.0-windows so WinRT stays isolated in Program plugin.");

        // 3. Verify Scripts exist and post_build.ps1 guards against NU1005 when disabling lockfile restore
        var postBuildPath = Path.Combine(repoRoot, "Scripts", "post_build.ps1");
        Assert.That(File.Exists(postBuildPath), Is.True);
        Assert.That(File.Exists(Path.Combine(repoRoot, "Scripts", "verify_release_output.ps1")), Is.True);

        var postBuildActiveContent = string.Join("\n", File.ReadAllLines(postBuildPath)
            .Where(line => !line.TrimStart().StartsWith('#')));
        var normalizedPostBuild = Regex.Replace(postBuildActiveContent, @"`\r?\n", " ");
        foreach (var line in normalizedPostBuild.Split('\n'))
        {
            if (Regex.IsMatch(line, @"RestorePackagesWithLockFile\s*=\s*false", RegexOptions.IgnoreCase))
            {
                Assert.That(line, Does.Match(@"(?i)(/|-)?p:NuGetLockFilePath\s*="),
                    "Scripts/post_build.ps1 must redirect NuGetLockFilePath when passing RestorePackagesWithLockFile=false to avoid NU1005.");
                Assert.That(line, Does.Not.Match(@"(?i)NuGetLockFilePath\s*=\s*[""']?packages\.lock\.json"),
                    "Scripts/post_build.ps1 must not point NuGetLockFilePath at committed packages.lock.json.");
            }
        }

        // 4. Verify .github/workflows/dotnet.yml permissions, NuGet cache, lockfiles, single build, and 5 gate steps
        var workflowPath = Path.Combine(repoRoot, ".github", "workflows", "dotnet.yml");
        Assert.That(File.Exists(workflowPath), Is.True, $"Missing {workflowPath}");
        var workflowLines = File.ReadAllLines(workflowPath);
        var activeLines = workflowLines
            .Where(line => !line.TrimStart().StartsWith('#'))
            .ToList();
        var activeContent = string.Join("\n", activeLines);

        var topLevelPermissionsIndex = activeLines.FindIndex(l => l.StartsWith("permissions:", StringComparison.Ordinal));
        Assert.That(topLevelPermissionsIndex, Is.GreaterThanOrEqualTo(0), "Top-level permissions block missing in dotnet.yml.");
        var topLevelContentLine = activeLines
            .Skip(topLevelPermissionsIndex + 1)
            .TakeWhile(l => l.StartsWith("  ", StringComparison.Ordinal))
            .FirstOrDefault(l => l.Contains("contents:", StringComparison.Ordinal));
        Assert.That(topLevelContentLine?.Trim(), Is.EqualTo("contents: read"),
            "Top-level workflow permissions must remain 'contents: read'.");

        var releaseJobIndex = activeLines.FindIndex(l => Regex.IsMatch(l, @"^\s{2}release:\s*$"));
        Assert.That(releaseJobIndex, Is.GreaterThan(0), "release job missing in dotnet.yml.");
        var releaseJobLines = activeLines.Skip(releaseJobIndex + 1).ToList();
        var releasePermissionsLine = releaseJobLines.FirstOrDefault(l => l.Trim() == "contents: write");
        Assert.That(releasePermissionsLine, Is.Not.Null, "release job must retain 'contents: write' permission.");

        Assert.Multiple(() =>
        {
            Assert.That(activeLines.Any(l => l.Trim() == "cache: true"), Is.True,
                "actions/setup-dotnet cache: true must be enabled in dotnet.yml.");

            foreach (var lockfile in RequiredLockfiles)
            {
                Assert.That(activeLines.Any(l => l.Trim() == lockfile), Is.True,
                    $"dotnet.yml cache-dependency-path must include '{lockfile}'.");
                Assert.That(File.Exists(Path.Combine(repoRoot, lockfile.Replace('/', Path.DirectorySeparatorChar))), Is.True,
                    $"Lockfile '{lockfile}' referenced by dotnet.yml does not exist on disk.");
            }

            var buildCommandCount = Regex.Matches(activeContent, @"\bdotnet build\b").Count;
            Assert.That(buildCommandCount, Is.EqualTo(1),
                $"dotnet.yml must invoke 'dotnet build' exactly once (found {buildCommandCount}).");
            Assert.That(activeContent, Does.Contain("dotnet build --no-restore -c Release"));

            Assert.That(activeContent, Does.Contain("Category=PerfGate"));
            Assert.That(activeContent, Does.Contain("Category=KeyboardFlowGate"));
            Assert.That(activeContent, Does.Contain("Category=ThemeContrastGate"));
            Assert.That(activeContent, Does.Contain("Category=ReliabilityGate"));
            Assert.That(activeContent, Does.Contain("Category=BuildGate"));
            Assert.That(activeContent, Does.Contain(@"verify_release_output.ps1 -Mode Build"));
            Assert.That(activeContent, Does.Contain(@"verify_release_output.ps1 -Mode Package"));
            Assert.That(activeContent, Does.Contain("post_build.ps1"));
        });
    }

    [Test]
    public void ReleaseOutput_AndDebugOutput_PassPackagingChecks()
    {
        var repoRoot = FindRepoRoot();

#if DEBUG
        var debugDir = Path.Combine(repoRoot, "Output", "Debug");
        Assert.That(File.Exists(Path.Combine(debugDir, "Flow.Launcher.dll")), Is.True,
            $"Expected compiled Debug output at '{debugDir}'. Run 'dotnet build Flow.Launcher.sln -c Debug' cleanly.");
        ValidateOutputDirectoryDirect(debugDir, "Debug");

        var releaseDir = Path.Combine(repoRoot, "Output", "Release");
        if (File.Exists(Path.Combine(releaseDir, "Flow.Launcher.dll")) &&
            !File.Exists(Path.Combine(releaseDir, "coreclr.dll")))
        {
            RunVerifyReleaseOutputScript(repoRoot, releaseDir);
        }
#else
        var releaseDir = Path.Combine(repoRoot, "Output", "Release");
        Assert.That(File.Exists(Path.Combine(releaseDir, "Flow.Launcher.dll")), Is.True,
            $"Expected compiled Release output at '{releaseDir}'. Run 'dotnet build Flow.Launcher.sln -c Release' cleanly.");

        if (!File.Exists(Path.Combine(releaseDir, "coreclr.dll")))
        {
            RunVerifyReleaseOutputScript(repoRoot, releaseDir);
        }
        else
        {
            ValidateOutputDirectoryDirect(releaseDir, "Release (post-publish)");
        }
#endif
    }

    [Test]
    public void VerifyReleaseOutputScript_HandlesWindows83ShortPaths()
    {
        var repoRoot = FindRepoRoot();
        var releaseDir = Path.Combine(repoRoot, "Output", "Release");
        var tempRoot = Environment.GetEnvironmentVariable("TEMP");
        if (string.IsNullOrWhiteSpace(tempRoot) || !Directory.Exists(tempRoot))
        {
            tempRoot = Path.GetTempPath();
        }

        var longDirName = "FlowBuildGateShortPathTest_" + Guid.NewGuid().ToString("N");
        var tempProbePath = Path.Combine(tempRoot, longDirName);
        var createdJunction = false;

        try
        {
            if (File.Exists(Path.Combine(releaseDir, "Flow.Launcher.dll")) &&
                !File.Exists(Path.Combine(releaseDir, "coreclr.dll")))
            {
                createdJunction = TryCreateDirectoryJunction(tempProbePath, releaseDir);
            }

            if (!createdJunction)
            {
                var programDir = Path.Combine(tempProbePath, "Plugins", "Flow.Launcher.Plugin.Program");
                var langDir = Path.Combine(tempProbePath, "Languages");
                Directory.CreateDirectory(programDir);
                Directory.CreateDirectory(langDir);

                var infraSource = Path.Combine(TestContext.CurrentContext.TestDirectory, "Flow.Launcher.Infrastructure.dll");
                Assert.That(File.Exists(infraSource), Is.True, $"Missing {infraSource}");
                File.Copy(infraSource, Path.Combine(tempProbePath, "Flow.Launcher.Infrastructure.dll"), overwrite: true);
                File.WriteAllText(Path.Combine(programDir, "Microsoft.Windows.SDK.NET.dll"), "stub");
                File.WriteAllText(Path.Combine(programDir, "WinRT.Runtime.dll"), "stub");
                File.WriteAllText(Path.Combine(langDir, "en.xaml"), "<ResourceDictionary/>");
                File.WriteAllText(Path.Combine(langDir, "zh-cn.xaml"), "<ResourceDictionary/>");
            }

            var shortOrTempPath = GetShortPathOrFallback(tempProbePath);
            Assert.That(Directory.Exists(shortOrTempPath), Is.True, $"Short/temp path does not exist: '{shortOrTempPath}'");

            RunVerifyReleaseOutputScript(repoRoot, shortOrTempPath);
        }
        finally
        {
            if (Directory.Exists(tempProbePath))
            {
                if (createdJunction)
                {
                    // Delete only the junction reparse point, never the target Output\Release directory.
                    Directory.Delete(tempProbePath, recursive: false);
                }
                else
                {
                    Directory.Delete(tempProbePath, recursive: true);
                }
            }
        }
    }

    private static bool TryCreateDirectoryJunction(string junctionPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo);
        if (process is null)
            return false;

        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(junctionPath);
    }

    private static string GetShortPathOrFallback(string path)
    {
        var buffer = new StringBuilder(1024);
        var len = GetShortPathName(path, buffer, (uint)buffer.Capacity);
        if (len > 0 && len < buffer.Capacity)
        {
            return buffer.ToString();
        }

        return path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    private static void RunVerifyReleaseOutputScript(string repoRoot, string releaseDir)
    {
        var scriptPath = Path.Combine(repoRoot, "Scripts", "verify_release_output.ps1");
        Assert.That(File.Exists(scriptPath), Is.True, $"Missing {scriptPath}");

        var startInfo = new ProcessStartInfo
        {
            FileName = GetPowerShellPath(),
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -RepoRoot \"{repoRoot}\" -ReleaseDir \"{releaseDir}\" -Mode Build",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start PowerShell host.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var output = new StringBuilder()
            .Append(stdoutTask.GetAwaiter().GetResult())
            .Append(stderrTask.GetAwaiter().GetResult())
            .ToString();

        Assert.That(process.ExitCode, Is.EqualTo(0),
            $"verify_release_output.ps1 failed with exit code {process.ExitCode}:{Environment.NewLine}{output}");
    }

    private static void ValidateOutputDirectoryDirect(string outputDir, string configurationLabel)
    {
        var files = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories);
        var errors = new List<string>();

        foreach (var deadDll in DeadDependencies)
        {
            var hits = files
                .Where(f => string.Equals(Path.GetFileName(f), deadDll, StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetRelativePath(outputDir, f))
                .ToList();
            if (hits.Count > 0)
            {
                errors.Add($"{configurationLabel}: dead dependency '{deadDll}' found at: {string.Join(", ", hits)}");
            }
        }

        foreach (var winrtDll in WinRtAssemblies)
        {
            var hits = files
                .Where(f => string.Equals(Path.GetFileName(f), winrtDll, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (hits.Count != 1)
            {
                var relHits = hits.Select(f => Path.GetRelativePath(outputDir, f));
                errors.Add($"{configurationLabel}: WinRT assembly '{winrtDll}' must exist exactly once in '{ExpectedWinRtRelativeDirectory}', found {hits.Count}: {string.Join(", ", relHits)}");
            }
            else
            {
                var relDir = Path.GetRelativePath(outputDir, Path.GetDirectoryName(hits[0])!);
                if (!string.Equals(relDir, ExpectedWinRtRelativeDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{configurationLabel}: WinRT assembly '{winrtDll}' must reside in '{ExpectedWinRtRelativeDirectory}', found in '{relDir}'.");
                }
            }
        }

        var langFiles = files
            .Where(f => string.Equals(Path.GetExtension(f), ".xaml", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "Languages", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (langFiles.Count == 0)
        {
            errors.Add($"{configurationLabel}: no Languages\\*.xaml files found under '{outputDir}'.");
        }
        else
        {
            var nonBilingual = langFiles
                .Where(f =>
                {
                    var name = Path.GetFileName(f);
                    return !string.Equals(name, "en.xaml", StringComparison.OrdinalIgnoreCase) &&
                           !string.Equals(name, "zh-cn.xaml", StringComparison.OrdinalIgnoreCase);
                })
                .Select(f => Path.GetRelativePath(outputDir, f))
                .ToList();
            if (nonBilingual.Count > 0)
            {
                errors.Add($"{configurationLabel}: unexpected language XAML files: {string.Join(", ", nonBilingual)}");
            }
        }

        Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors));
    }

    private static string GetPowerShellPath()
    {
        var systemPowerShell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        return File.Exists(systemPowerShell) ? systemPowerShell : "pwsh";
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Flow.Launcher.sln")) &&
                File.Exists(Path.Combine(directory.FullName, "Scripts", "flowlauncher.nuspec")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root from the test directory.");
    }
}
