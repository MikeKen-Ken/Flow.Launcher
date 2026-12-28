using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Core.Plugin.JsonRPCV2Models;
using Flow.Launcher.Infrastructure;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
[Category("ReliabilityGate")]
public partial class ReliabilityAndSecurityGateTests
{
    private const string ForkGitHubPrefix = "https://github.com/MikeKen-Ken/Flow.Launcher";
    private const string UpstreamRepoSlug = "Flow-Launcher/Flow.Launcher";

    private static readonly string[] ProductionRoots =
    [
        "Flow.Launcher",
        "Flow.Launcher.Core",
        "Flow.Launcher.Infrastructure",
        "Flow.Launcher.Plugin",
        "Plugins"
    ];

    private static readonly HashSet<string> LegacyUnguardedAsyncVoidAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "Flow.Launcher/App.xaml.cs::OnStartup",
        "Flow.Launcher/MainWindow.xaml.cs::OnClosing",
        "Flow.Launcher/MainWindow.xaml.cs::OnDeactivated",
        "Flow.Launcher/MainWindow.xaml.cs::OnContextMenusForSettingsClick",
        "Flow.Launcher/Msg.xaml.cs::Show",
        "Flow.Launcher/MsgWithButton.xaml.cs::Show",
        "Flow.Launcher/PublicAPIInstance.cs::CopyToClipboard",
        "Flow.Launcher/ViewModel/MainViewModel.cs::ResetDialogJump",
        "Plugins/Flow.Launcher.Plugin.Program/Views/ProgramSetting.xaml.cs::ReIndexing",
        "Plugins/Flow.Launcher.Plugin.Program/Views/ProgramSetting.xaml.cs::EditProgramSource",
        "Plugins/Flow.Launcher.Plugin.Program/Views/ProgramSetting.xaml.cs::btnLoadAllProgramSource_OnClick",
        "Plugins/Flow.Launcher.Plugin.Program/Views/ProgramSetting.xaml.cs::btnProgramSourceStatus_OnClick",
        "Plugins/Flow.Launcher.Plugin.Program/Views/ProgramSetting.xaml.cs::btnDeleteProgramSource_OnClick",
    };

    private static readonly Dictionary<string, int> LegacySpinWaitFileCounts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Flow.Launcher/ViewModel/MainViewModel.cs"] = 1,
        ["Flow.Launcher.Infrastructure/DialogJump/Models/WindowsDialog.cs"] = 2,
    };

    private static readonly Dictionary<string, int> LegacyBareProcessStartFileCounts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Flow.Launcher.Infrastructure/Win32Helper.cs"] = 1,
        ["Plugins/Flow.Launcher.Plugin.Explorer/Search/Everything/EverythingDownloadHelper.cs"] = 1,
        ["Plugins/Flow.Launcher.Plugin.Explorer/Search/Everything/EverythingSearchManager.cs"] = 1,
        ["Plugins/Flow.Launcher.Plugin.Explorer/ViewModels/SettingsViewModel.cs"] = 1,
    };

    private const int ExpectedTotalStaticProcessStartCount = 23;

    private static readonly string[] ForbiddenJsonRpcMethods =
    [
        "ShellRun",
        "OpenUrl",
        "OpenWebUrl",
        "OpenAppUri",
        "OpenDirectory",
        "UninstallPluginAsync",
        "InstallPlugin",
        "InstallPluginAsync",
        "UpdatePluginAsync",
        "RestartApp",
        "ReloadAllPluginData",
        "ReloadAllPluginDataAsync",
        "SaveAppAllSettings",
        "HttpGetStringAsync",
        "HttpGetStreamAsync",
        "HttpDownloadAsync",
        "AddActionKeyword",
        "RemoveActionKeyword",
    ];

    [GeneratedRegex(@"\basync\s+void\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>{};]*>\s*)?\(", RegexOptions.Compiled)]
    private static partial Regex AsyncVoidMethodRegex();

    [GeneratedRegex(@"\btry\b", RegexOptions.Compiled)]
    private static partial Regex TryKeywordRegex();

    [GeneratedRegex(@"\bawait\b", RegexOptions.Compiled)]
    private static partial Regex AwaitKeywordRegex();

    [GeneratedRegex(@"\bSpinWait\s*\.\s*SpinUntil\s*\(", RegexOptions.Compiled)]
    private static partial Regex SpinWaitSpinUntilRegex();

    [GeneratedRegex(@"(?<![.\w])(?:System\s*\.\s*Diagnostics\s*\.\s*)?Process\s*\.\s*Start\s*\(", RegexOptions.Compiled)]
    private static partial Regex StaticProcessStartRegex();

    [GeneratedRegex(@"\b(?:SecurityProtocolType|SslProtocols)\s*\.\s*(?:Tls11|Tls(?!1[23]\b))\b", RegexOptions.Compiled)]
    private static partial Regex DeprecatedTlsRegex();

    [GeneratedRegex(@"SingleInstance\s*<\s*App\s*>\s*\.\s*Cleanup\s*\(", RegexOptions.Compiled)]
    private static partial Regex SingleInstanceCleanupCallRegex();

    [Test]
    public void ProductionAsyncVoid_RequiresExceptionGuardOrLegacyAllowlist()
    {
        var repoRoot = FindRepoRoot();
        var violations = new List<string>();
        var unguardedAllowlistedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (relPath, content) in EnumerateProductionCSharpFiles(repoRoot))
        {
            var stripped = StripCommentsAndStrings(content);
            foreach (Match match in AsyncVoidMethodRegex().Matches(stripped))
            {
                var methodName = match.Groups[1].Value;
                var key = $"{relPath}::{methodName}";
                var line = GetLineNumber(stripped, match.Index);

                var openParenIndex = match.Index + match.Length - 1;
                var closeParenIndex = FindMatchingParen(stripped, openParenIndex);
                if (closeParenIndex < 0)
                {
                    violations.Add($"{relPath}:{line} ({methodName}): failed to parse parameter list.");
                    continue;
                }

                var bodyStartTokenIndex = SkipWhitespace(stripped, closeParenIndex + 1);
                // Skip generic constraints if any (`where T : ...`)
                while (bodyStartTokenIndex < stripped.Length &&
                       IsWordAt(stripped, bodyStartTokenIndex, "where"))
                {
                    while (bodyStartTokenIndex < stripped.Length &&
                           stripped[bodyStartTokenIndex] != '{' &&
                           stripped[bodyStartTokenIndex] != ';' &&
                           !(stripped[bodyStartTokenIndex] == '=' &&
                             bodyStartTokenIndex + 1 < stripped.Length &&
                             stripped[bodyStartTokenIndex + 1] == '>'))
                    {
                        bodyStartTokenIndex++;
                    }
                    bodyStartTokenIndex = SkipWhitespace(stripped, bodyStartTokenIndex);
                }

                if (bodyStartTokenIndex >= stripped.Length)
                {
                    violations.Add($"{relPath}:{line} ({methodName}): unexpected EOF after async void signature.");
                    continue;
                }

                // Interface / partial declaration without body (`async void Foo();`)
                if (stripped[bodyStartTokenIndex] == ';')
                    continue;

                var isGuarded = false;
                if (stripped[bodyStartTokenIndex] == '{')
                {
                    var bodyEndIndex = FindMatchingBrace(stripped, bodyStartTokenIndex);
                    if (bodyEndIndex < 0)
                    {
                        violations.Add($"{relPath}:{line} ({methodName}): unmatched method body brace.");
                        continue;
                    }

                    isGuarded = IsMethodBodyExceptionGuarded(stripped, bodyStartTokenIndex, bodyEndIndex);
                }
                else
                {
                    // Expression-bodied async void (`=> ...;`) has no try/catch block.
                    isGuarded = false;
                }

                if (isGuarded)
                    continue;

                if (LegacyUnguardedAsyncVoidAllowlist.Contains(key))
                {
                    unguardedAllowlistedSeen.Add(key);
                }
                else
                {
                    violations.Add(
                        $"{relPath}:{line} ({key}): unguarded async void method (all await expressions must be covered by try/catch, and no new legacy exceptions are allowed).");
                }
            }
        }

        Assert.That(violations, Is.Empty, string.Join(Environment.NewLine, violations));
    }

    [Test]
    public void ProductionCode_ForbidsSpinWaitInAsyncAndNewSpinWaitSites()
    {
        var repoRoot = FindRepoRoot();
        var asyncViolations = new List<string>();
        var actualCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var (relPath, content) in EnumerateProductionCSharpFiles(repoRoot))
        {
            var stripped = StripCommentsAndStrings(content);
            var matches = SpinWaitSpinUntilRegex().Matches(stripped);
            if (matches.Count == 0)
                continue;

            actualCounts[relPath] = matches.Count;

            var callableSpans = ParseBraceBlockCallableAsyncStates(stripped);
            foreach (Match match in matches)
            {
                if (IsInsideAsyncCallable(stripped, callableSpans, match.Index))
                {
                    var line = GetLineNumber(stripped, match.Index);
                    asyncViolations.Add($"{relPath}:{line}: SpinWait.SpinUntil is forbidden inside async methods or async lambdas.");
                }
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(asyncViolations, Is.Empty, string.Join(Environment.NewLine, asyncViolations));

            foreach (var (file, count) in actualCounts)
            {
                Assert.That(LegacySpinWaitFileCounts.TryGetValue(file, out var expected), Is.True,
                    $"New SpinWait.SpinUntil site detected in '{file}' (count={count}). Only frozen legacy sites are allowed.");
                Assert.That(count, Is.EqualTo(expected),
                    $"SpinWait.SpinUntil count changed in '{file}': expected {expected}, actual {count}.");
            }

            foreach (var (expectedFile, expectedCount) in LegacySpinWaitFileCounts)
            {
                Assert.That(actualCounts.TryGetValue(expectedFile, out var actualCount) ? actualCount : 0, Is.EqualTo(expectedCount),
                    $"Frozen SpinWait.SpinUntil baseline mismatch for '{expectedFile}': expected {expectedCount}.");
            }
        });
    }

    [Test]
    public void ProductionCode_ForbidsNewUndisposedProcessStart()
    {
        var repoRoot = FindRepoRoot();
        var totalOccurrences = 0;
        var bareCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var unexpectedBareCalls = new List<string>();

        foreach (var (relPath, content) in EnumerateProductionCSharpFiles(repoRoot))
        {
            var stripped = StripCommentsAndStrings(content);
            var matches = StaticProcessStartRegex().Matches(stripped);
            if (matches.Count == 0)
                continue;

            totalOccurrences += matches.Count;

            foreach (Match match in matches)
            {
                if (IsProcessStartSafelyHandled(stripped, match.Index, match.Length))
                    continue;

                bareCounts[relPath] = bareCounts.TryGetValue(relPath, out var existing) ? existing + 1 : 1;

                if (!LegacyBareProcessStartFileCounts.ContainsKey(relPath))
                {
                    var line = GetLineNumber(stripped, match.Index);
                    unexpectedBareCalls.Add($"{relPath}:{line}: undisposed Process.Start(...) call is forbidden.");
                }
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(unexpectedBareCalls, Is.Empty, string.Join(Environment.NewLine, unexpectedBareCalls));
            Assert.That(bareCounts.Count, Is.EqualTo(LegacyBareProcessStartFileCounts.Count),
                $"Expected exactly {LegacyBareProcessStartFileCounts.Count} legacy bare Process.Start files, found {bareCounts.Count}: {string.Join(", ", bareCounts.Keys)}");

            foreach (var (expectedFile, expectedCount) in LegacyBareProcessStartFileCounts)
            {
                Assert.That(bareCounts.TryGetValue(expectedFile, out var actualCount) ? actualCount : 0, Is.EqualTo(expectedCount),
                    $"Legacy bare Process.Start count mismatch in '{expectedFile}': expected {expectedCount}.");
            }

            Assert.That(totalOccurrences, Is.EqualTo(ExpectedTotalStaticProcessStartCount),
                $"Total static Process.Start(...) occurrences baseline mismatch: expected {ExpectedTotalStaticProcessStartCount}, got {totalOccurrences}.");
        });
    }

    [Test]
    public void BundledPlugins_ProtectedFromUpstreamOverride_AndForkUrlsIntact()
    {
        var repoRoot = FindRepoRoot();
        var pluginsDir = Path.Combine(repoRoot, "Plugins");
        var manifestPaths = Directory.GetFiles(pluginsDir, "plugin.json", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.That(manifestPaths, Has.Count.EqualTo(5),
            $"Expected 5 bundled plugin manifests under Plugins/, found {manifestPaths.Count}.");

        var manifestIds = new List<(string File, string Id)>();
        foreach (var manifestPath in manifestPaths)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var id = doc.RootElement.GetProperty("ID").GetString();
            Assert.That(id, Is.Not.Null.And.Not.Empty, $"Missing ID in {manifestPath}");
            manifestIds.Add((Path.GetRelativePath(repoRoot, manifestPath), id!));
        }

        var appXamlCsPath = Path.Combine(repoRoot, "Flow.Launcher", "App.xaml.cs");
        var updaterCsPath = Path.Combine(repoRoot, "Flow.Launcher.Core", "Updater.cs");
        var appCommentsStripped = StripCommentsOnly(File.ReadAllText(appXamlCsPath));
        var updaterCommentsStripped = StripCommentsOnly(File.ReadAllText(updaterCsPath));
        var appCodeStripped = StripCommentsAndStrings(File.ReadAllText(appXamlCsPath));

        Assert.Multiple(() =>
        {
            foreach (var (file, id) in manifestIds)
            {
                Assert.That(PluginManager.BundledPluginIds.Contains(id), Is.True,
                    $"Bundled plugin {file} ID '{id}' is missing from PluginManager.BundledPluginIds.");
                Assert.That(PluginManager.IsBundledPluginId(id), Is.True,
                    $"PluginManager.IsBundledPluginId('{id}') returned false for bundled plugin {file}.");
            }

            Assert.That(Constant.GitHub, Does.StartWith(ForkGitHubPrefix),
                "Constant.GitHub must point to the MikeKen-Ken/Flow.Launcher fork.");
            Assert.That(Constant.GitHub, Does.Not.Contain(UpstreamRepoSlug).IgnoreCase);

            Assert.That(Constant.IssuesUrl, Does.StartWith(ForkGitHubPrefix),
                "Constant.IssuesUrl must point to the MikeKen-Ken/Flow.Launcher fork.");
            Assert.That(Constant.IssuesUrl, Does.Not.Contain(UpstreamRepoSlug).IgnoreCase);

            var settingsRepo = Properties.Settings.Default.GithubRepo;
            Assert.That(settingsRepo, Does.StartWith(ForkGitHubPrefix),
                "Properties.Settings.Default.GithubRepo must point to the MikeKen-Ken/Flow.Launcher fork.");
            Assert.That(settingsRepo, Does.Not.Contain(UpstreamRepoSlug).IgnoreCase);

            Assert.That(appCommentsStripped, Does.Not.Contain(UpstreamRepoSlug).IgnoreCase,
                "Flow.Launcher/App.xaml.cs must not hardcode upstream Flow-Launcher/Flow.Launcher.");
            Assert.That(updaterCommentsStripped, Does.Not.Contain(UpstreamRepoSlug).IgnoreCase,
                "Flow.Launcher.Core/Updater.cs must not hardcode upstream Flow-Launcher/Flow.Launcher.");
            Assert.That(SingleInstanceCleanupCallRegex().IsMatch(appCodeStripped), Is.True,
                "Flow.Launcher/App.xaml.cs must call SingleInstance<App>.Cleanup() on shutdown/disposal.");
        });
    }

    [Test]
    public void ProductionCode_ForbidsDeprecatedTls10AndTls11()
    {
        var repoRoot = FindRepoRoot();
        var violations = new List<string>();

        foreach (var (relPath, content) in EnumerateProductionCSharpFiles(repoRoot))
        {
            var stripped = StripCommentsAndStrings(content);
            foreach (Match match in DeprecatedTlsRegex().Matches(stripped))
            {
                var line = GetLineNumber(stripped, match.Index);
                violations.Add($"{relPath}:{line}: deprecated TLS 1.0/1.1 reference '{match.Value}' is forbidden.");
            }
        }

        Assert.That(violations, Is.Empty, string.Join(Environment.NewLine, violations));
    }

    [Test]
    public void JsonRpcSecurityBoundary_AllowlistAndV2PublicApiAligned()
    {
        var allowlist = JsonRPCPluginBase.AllowedApiMethods;
        Assert.That(allowlist, Is.Not.Null.And.Not.Empty);

        var forbiddenInAllowlist = ForbiddenJsonRpcMethods
            .Where(allowlist.Contains)
            .ToList();

        var v2PublicMethods = typeof(JsonRPCPublicAPI)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var unapprovedV2Methods = v2PublicMethods
            .Where(name => !allowlist.Contains(name))
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(forbiddenInAllowlist, Is.Empty,
                $"JsonRPCPluginBase.AllowedApiMethods must not allow dangerous methods: {string.Join(", ", forbiddenInAllowlist)}");
            Assert.That(v2PublicMethods, Is.Not.Empty,
                "JsonRPCPublicAPI must expose allowlisted public API methods.");
            Assert.That(unapprovedV2Methods, Is.Empty,
                $"JsonRPCPublicAPI exposes public methods not in JsonRPCPluginBase.AllowedApiMethods: {string.Join(", ", unapprovedV2Methods)}");
        });
    }

    #region Lexical & Structural Helpers

    private static IEnumerable<(string RelativePath, string Content)> EnumerateProductionCSharpFiles(string repoRoot)
    {
        foreach (var root in ProductionRoots)
        {
            var rootPath = Path.Combine(repoRoot, root);
            if (!Directory.Exists(rootPath))
                continue;

            foreach (var file in Directory.EnumerateFiles(rootPath, "*.cs", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var normalized = file.Replace('/', '\\');
                if (normalized.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Contains("\\Test\\", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Contains("\\Tests\\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relPath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                yield return (relPath, File.ReadAllText(file));
            }
        }
    }

    private enum StringScanMode
    {
        Code,
        NormalString,
        VerbatimString,
        InterpolatedNormal,
        InterpolatedVerbatim,
        RawString
    }

    private readonly struct InterpolationFrame
    {
        public StringScanMode Mode { get; init; }
        public int DollarCount { get; init; }
        public int QuoteCount { get; init; }
        public int BraceDepth { get; init; }
    }

    /// <summary>
    /// Replaces C# comments and string/character literal contents with spaces while preserving
    /// line breaks and keeping code inside string interpolation expressions (<c>{...}</c>) intact.
    /// Supports <c>//</c>, <c>/*...*/</c>, <c>'c'</c>, <c>"..."</c>, <c>@"..."</c>, <c>$"..."</c>,
    /// <c>$@"..."</c>, <c>@$"..."</c>, and raw string literals (<c>"""..."""</c>, <c>$"""..."""</c>).
    /// </summary>
    private static string StripCommentsAndStrings(string source) =>
        StripLexicalTokens(source, stripStrings: true);

    private static string StripCommentsOnly(string source) =>
        StripLexicalTokens(source, stripStrings: false);

    private static string StripLexicalTokens(string source, bool stripStrings)
    {
        var sb = new StringBuilder(source.Length);
        var stack = new Stack<InterpolationFrame>();
        var i = 0;

        while (i < source.Length)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';

            // 1. Line comment
            if (c == '/' && next == '/')
            {
                sb.Append(' ').Append(' ');
                i += 2;
                while (i < source.Length && source[i] != '\n')
                {
                    sb.Append(source[i] == '\r' ? '\r' : ' ');
                    i++;
                }
                continue;
            }

            // 2. Block comment
            if (c == '/' && next == '*')
            {
                sb.Append(' ').Append(' ');
                i += 2;
                while (i < source.Length)
                {
                    if (source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')
                    {
                        sb.Append(' ').Append(' ');
                        i += 2;
                        break;
                    }
                    sb.Append(source[i] is '\n' or '\r' ? source[i] : ' ');
                    i++;
                }
                continue;
            }

            // 3. Raw / interpolated / verbatim / normal string literal starts
            if (TryStartStringLiteral(source, i, sb, stripStrings, out var newIndex, out var frame))
            {
                i = newIndex;
                if (frame.Mode == StringScanMode.Code)
                    continue;

                if (frame.Mode is StringScanMode.NormalString or StringScanMode.VerbatimString)
                {
                    i = ConsumeNonInterpolatedString(source, i, frame, sb, stripStrings);
                    continue;
                }

                // Interpolated string: consume literal segment until first interpolation hole or end
                i = ConsumeInterpolatedStringSegment(source, i, frame, sb, stack, stripStrings);
                continue;
            }

            // 4. Character literal
            if (c == '\'')
            {
                sb.Append(stripStrings ? ' ' : '\'');
                i++;
                while (i < source.Length)
                {
                    var ch = source[i];
                    if (ch == '\\' && i + 1 < source.Length)
                    {
                        if (stripStrings)
                            sb.Append(' ').Append(' ');
                        else
                            sb.Append(ch).Append(source[i + 1]);
                        i += 2;
                        continue;
                    }
                    sb.Append(stripStrings ? (ch is '\n' or '\r' ? ch : ' ') : ch);
                    i++;
                    if (ch == '\'')
                        break;
                }
                continue;
            }

            // 5. Track braces inside active interpolation hole
            if (stack.Count > 0)
            {
                var top = stack.Pop();
                if (c == '{')
                {
                    stack.Push(top with { BraceDepth = top.BraceDepth + 1 });
                    sb.Append(c);
                    i++;
                    continue;
                }

                if (c == '}')
                {
                    if (top.BraceDepth > 0)
                    {
                        stack.Push(top with { BraceDepth = top.BraceDepth - 1 });
                        sb.Append(c);
                        i++;
                        continue;
                    }

                    // Closing brace of the interpolation hole (for raw interpolated strings, consume DollarCount '}')
                    var closingNeeded = top.Mode == StringScanMode.RawString ? top.DollarCount : 1;
                    var avail = CountRun(source, i, '}');
                    if (avail >= closingNeeded)
                    {
                        AppendToken(sb, source, i, closingNeeded, stripStrings);
                        i = ConsumeInterpolatedStringSegment(source, i + closingNeeded, top, sb, stack, stripStrings);
                        continue;
                    }

                    stack.Push(top);
                }
                else
                {
                    stack.Push(top);
                }
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static bool TryStartStringLiteral(
        string source,
        int i,
        StringBuilder sb,
        bool stripStrings,
        out int nextIndex,
        out InterpolationFrame frame)
    {
        nextIndex = i;
        frame = default;

        var c = source[i];
        if (c == '"')
        {
            var quotes = CountRun(source, i, '"');
            if (quotes >= 3)
            {
                AppendToken(sb, source, i, quotes, stripStrings);
                nextIndex = i + quotes;
                frame = new InterpolationFrame { Mode = StringScanMode.RawString, DollarCount = 0, QuoteCount = quotes };
                return true;
            }

            AppendToken(sb, source, i, 1, stripStrings);
            nextIndex = i + 1;
            frame = new InterpolationFrame { Mode = StringScanMode.NormalString, DollarCount = 0, QuoteCount = 1 };
            return true;
        }

        if (c == '@')
        {
            if (i + 1 < source.Length && source[i + 1] == '"')
            {
                AppendToken(sb, source, i, 2, stripStrings);
                nextIndex = i + 2;
                frame = new InterpolationFrame { Mode = StringScanMode.VerbatimString, DollarCount = 0, QuoteCount = 1 };
                return true;
            }

            if (i + 2 < source.Length && source[i + 1] == '$' && source[i + 2] == '"')
            {
                AppendToken(sb, source, i, 3, stripStrings);
                nextIndex = i + 3;
                frame = new InterpolationFrame { Mode = StringScanMode.InterpolatedVerbatim, DollarCount = 1, QuoteCount = 1 };
                return true;
            }

            return false;
        }

        if (c == '$')
        {
            var dollars = CountRun(source, i, '$');
            var afterDollars = i + dollars;
            if (afterDollars >= source.Length)
                return false;

            if (dollars == 1 && source[afterDollars] == '@' && afterDollars + 1 < source.Length && source[afterDollars + 1] == '"')
            {
                AppendToken(sb, source, i, 3, stripStrings);
                nextIndex = afterDollars + 2;
                frame = new InterpolationFrame { Mode = StringScanMode.InterpolatedVerbatim, DollarCount = 1, QuoteCount = 1 };
                return true;
            }

            if (source[afterDollars] == '"')
            {
                var quotes = CountRun(source, afterDollars, '"');
                if (quotes >= 3)
                {
                    AppendToken(sb, source, i, dollars + quotes, stripStrings);
                    nextIndex = afterDollars + quotes;
                    frame = new InterpolationFrame { Mode = StringScanMode.RawString, DollarCount = dollars, QuoteCount = quotes };
                    return true;
                }

                if (dollars == 1)
                {
                    AppendToken(sb, source, i, 2, stripStrings);
                    nextIndex = afterDollars + 1;
                    frame = new InterpolationFrame { Mode = StringScanMode.InterpolatedNormal, DollarCount = 1, QuoteCount = 1 };
                    return true;
                }
            }
        }

        return false;
    }

    private static int ConsumeNonInterpolatedString(string source, int i, InterpolationFrame frame, StringBuilder sb, bool stripStrings)
    {
        if (frame.Mode == StringScanMode.RawString)
        {
            while (i < source.Length)
            {
                if (source[i] == '"')
                {
                    var run = CountRun(source, i, '"');
                    if (run >= frame.QuoteCount)
                    {
                        AppendToken(sb, source, i, frame.QuoteCount, stripStrings);
                        return i + frame.QuoteCount;
                    }
                    AppendToken(sb, source, i, run, stripStrings);
                    i += run;
                    continue;
                }

                sb.Append(stripStrings ? (source[i] is '\n' or '\r' ? source[i] : ' ') : source[i]);
                i++;
            }

            return i;
        }

        if (frame.Mode == StringScanMode.VerbatimString)
        {
            while (i < source.Length)
            {
                var ch = source[i];
                if (ch == '"')
                {
                    if (i + 1 < source.Length && source[i + 1] == '"')
                    {
                        AppendToken(sb, source, i, 2, stripStrings);
                        i += 2;
                        continue;
                    }

                    AppendToken(sb, source, i, 1, stripStrings);
                    return i + 1;
                }

                sb.Append(stripStrings ? (ch is '\n' or '\r' ? ch : ' ') : ch);
                i++;
            }

            return i;
        }

        // NormalString
        while (i < source.Length)
        {
            var ch = source[i];
            if (ch == '\\' && i + 1 < source.Length)
            {
                AppendToken(sb, source, i, 2, stripStrings);
                i += 2;
                continue;
            }

            sb.Append(stripStrings ? (ch is '\n' or '\r' ? ch : ' ') : ch);
            i++;
            if (ch == '"')
                break;
        }

        return i;
    }

    private static int ConsumeInterpolatedStringSegment(
        string source,
        int i,
        InterpolationFrame frame,
        StringBuilder sb,
        Stack<InterpolationFrame> stack,
        bool stripStrings)
    {
        if (frame.Mode == StringScanMode.RawString)
        {
            while (i < source.Length)
            {
                if (source[i] == '"')
                {
                    var run = CountRun(source, i, '"');
                    if (run >= frame.QuoteCount)
                    {
                        AppendToken(sb, source, i, frame.QuoteCount, stripStrings);
                        return i + frame.QuoteCount;
                    }
                    AppendToken(sb, source, i, run, stripStrings);
                    i += run;
                    continue;
                }

                if (source[i] == '{')
                {
                    var braces = CountRun(source, i, '{');
                    if (braces >= frame.DollarCount)
                    {
                        // Literal braces are braces - DollarCount; the last DollarCount braces open the hole.
                        AppendToken(sb, source, i, braces, stripStrings);
                        stack.Push(frame with { BraceDepth = 0 });
                        return i + braces;
                    }

                    AppendToken(sb, source, i, braces, stripStrings);
                    i += braces;
                    continue;
                }

                sb.Append(stripStrings ? (source[i] is '\n' or '\r' ? source[i] : ' ') : source[i]);
                i++;
            }

            return i;
        }

        var isVerbatim = frame.Mode == StringScanMode.InterpolatedVerbatim;
        while (i < source.Length)
        {
            var ch = source[i];
            if (!isVerbatim && ch == '\\' && i + 1 < source.Length)
            {
                AppendToken(sb, source, i, 2, stripStrings);
                i += 2;
                continue;
            }

            if (isVerbatim && ch == '"' && i + 1 < source.Length && source[i + 1] == '"')
            {
                AppendToken(sb, source, i, 2, stripStrings);
                i += 2;
                continue;
            }

            if (ch == '"')
            {
                AppendToken(sb, source, i, 1, stripStrings);
                return i + 1;
            }

            if (ch == '{')
            {
                if (i + 1 < source.Length && source[i + 1] == '{')
                {
                    AppendToken(sb, source, i, 2, stripStrings);
                    i += 2;
                    continue;
                }

                AppendToken(sb, source, i, 1, stripStrings);
                stack.Push(frame with { BraceDepth = 0 });
                return i + 1;
            }

            if (ch == '}' && i + 1 < source.Length && source[i + 1] == '}')
            {
                AppendToken(sb, source, i, 2, stripStrings);
                i += 2;
                continue;
            }

            sb.Append(stripStrings ? (ch is '\n' or '\r' ? ch : ' ') : ch);
            i++;
        }

        return i;
    }

    private static int CountRun(string s, int index, char target)
    {
        var count = 0;
        while (index + count < s.Length && s[index + count] == target)
            count++;
        return count;
    }

    private static void AppendToken(StringBuilder sb, string source, int start, int count, bool stripStrings)
    {
        if (!stripStrings)
        {
            sb.Append(source, start, count);
            return;
        }

        for (var k = 0; k < count; k++)
            sb.Append(' ');
    }

    private static bool IsMethodBodyExceptionGuarded(string stripped, int bodyStartBrace, int bodyEndBrace)
    {
        var bodySlice = stripped.Substring(bodyStartBrace, bodyEndBrace - bodyStartBrace + 1);
        var guardedTrySpans = new List<(int Start, int End)>();

        foreach (Match tryMatch in TryKeywordRegex().Matches(bodySlice))
        {
            var absTryPos = bodyStartBrace + tryMatch.Index;
            var tryBlockStart = SkipWhitespace(stripped, absTryPos + tryMatch.Length);
            if (tryBlockStart > bodyEndBrace || stripped[tryBlockStart] != '{')
                continue;

            var tryBlockEnd = FindMatchingBrace(stripped, tryBlockStart);
            if (tryBlockEnd < 0 || tryBlockEnd > bodyEndBrace)
                continue;

            var afterTry = SkipWhitespace(stripped, tryBlockEnd + 1);
            if (afterTry <= bodyEndBrace && IsWordAt(stripped, afterTry, "catch"))
            {
                guardedTrySpans.Add((tryBlockStart, tryBlockEnd));
            }
        }

        if (guardedTrySpans.Count == 0)
            return false;

        foreach (Match awaitMatch in AwaitKeywordRegex().Matches(bodySlice))
        {
            var absAwaitPos = bodyStartBrace + awaitMatch.Index;
            var covered = guardedTrySpans.Any(span => absAwaitPos > span.Start && absAwaitPos < span.End);
            if (!covered)
                return false;
        }

        return true;
    }

    private readonly struct CallableBlockSpan
    {
        public int Start { get; init; }
        public int End { get; init; }
        public bool IsAsync { get; init; }
    }

    private static List<CallableBlockSpan> ParseBraceBlockCallableAsyncStates(string stripped)
    {
        var spans = new List<CallableBlockSpan>();
        var stack = new Stack<(int Start, bool IsCallable, bool IsAsync)>();

        for (var i = 0; i < stripped.Length; i++)
        {
            var c = stripped[i];
            if (c == '{')
            {
                var enclosingAsync = stack.Count > 0 && stack.Peek().IsAsync;
                var (isCallable, isAsync) = ClassifyBraceHeader(stripped, i, enclosingAsync);
                stack.Push((i, isCallable, isAsync));
            }
            else if (c == '}' && stack.Count > 0)
            {
                var frame = stack.Pop();
                if (frame.IsCallable)
                {
                    spans.Add(new CallableBlockSpan
                    {
                        Start = frame.Start,
                        End = i,
                        IsAsync = frame.IsAsync
                    });
                }
            }
        }

        return spans;
    }

    private static (bool IsCallable, bool IsAsync) ClassifyBraceHeader(string stripped, int openBraceIndex, bool enclosingAsync)
    {
        // Walk backwards to previous statement/block delimiter at paren/brace depth 0
        var parenDepth = 0;
        var braceDepth = 0;
        var bracketDepth = 0;
        var headerStart = 0;

        for (var j = openBraceIndex - 1; j >= 0; j--)
        {
            var ch = stripped[j];
            if (ch == ')') parenDepth++;
            else if (ch == '(')
            {
                if (parenDepth > 0) parenDepth--;
                else { headerStart = j + 1; break; }
            }
            else if (ch == ']') bracketDepth++;
            else if (ch == '[')
            {
                if (bracketDepth > 0) bracketDepth--;
                else { headerStart = j + 1; break; }
            }
            else if (ch == '}') braceDepth++;
            else if (ch == '{')
            {
                if (braceDepth > 0) braceDepth--;
                else { headerStart = j + 1; break; }
            }
            else if ((ch == ';' || ch == ',') && parenDepth == 0 && braceDepth == 0 && bracketDepth == 0)
            {
                headerStart = j + 1;
                break;
            }
        }

        var header = stripped[headerStart..openBraceIndex].Trim();
        if (header.Length == 0)
            return (false, enclosingAsync);

        // Lambda block (`... => {`)
        if (header.EndsWith("=>", StringComparison.Ordinal))
        {
            var lambdaPrefix = header[..^2].Trim();
            // Look after '=' if assigned: `Func<Task> f = async () =>`
            var eqIdx = LastTopLevelEquals(lambdaPrefix);
            if (eqIdx >= 0)
                lambdaPrefix = lambdaPrefix[(eqIdx + 1)..].Trim();

            var isAsyncLambda = Regex.IsMatch(lambdaPrefix, @"\basync\b");
            return (true, isAsyncLambda);
        }

        // Control-flow or object initializer blocks are not new callables
        if (Regex.IsMatch(header, @"^(?:await\s+)?(?:if|else|for|foreach|while|do|switch|try|catch|finally|using|lock|checked|unchecked|unsafe|fixed)\b") ||
            Regex.IsMatch(header, @"\bnew\b"))
        {
            return (false, enclosingAsync);
        }

        // Type or namespace declaration
        if (Regex.IsMatch(header, @"\b(?:namespace|class|struct|interface|record|enum)\b"))
        {
            return (false, false);
        }

        // Method, local function, or constructor (`...(...)` / `...(...) where ...`) or property accessor (`get`/`set`/`init`)
        if (Regex.IsMatch(header, @"\)\s*(?:where\b[\s\S]*)?$") || Regex.IsMatch(header, @"\b(?:get|set|init|add|remove)$"))
        {
            var methodSigPrefix = header;
            var firstParen = FindFirstTopLevelParen(header);
            if (firstParen >= 0)
                methodSigPrefix = header[..firstParen];

            var isAsyncMethod = Regex.IsMatch(methodSigPrefix, @"\basync\b");
            return (true, isAsyncMethod);
        }

        return (false, enclosingAsync);
    }

    private static bool IsInsideAsyncCallable(string stripped, List<CallableBlockSpan> callableSpans, int position)
    {
        CallableBlockSpan? innermost = null;
        foreach (var span in callableSpans)
        {
            if (position > span.Start && position < span.End)
            {
                if (innermost == null || (span.End - span.Start) < (innermost.Value.End - innermost.Value.Start))
                    innermost = span;
            }
        }

        // Also catch expression-bodied single-line async lambdas (`Task.Run(async () => SpinWait.SpinUntil(...))`)
        var searchFloor = innermost?.Start ?? 0;
        var prefixStart = searchFloor;
        var parenDepth = 0;
        var braceDepth = 0;
        for (var j = position - 1; j >= searchFloor; j--)
        {
            var ch = stripped[j];
            if (ch == ')') parenDepth++;
            else if (ch == '(')
            {
                if (parenDepth > 0) parenDepth--;
                else { prefixStart = j + 1; break; }
            }
            else if (ch == '}') braceDepth++;
            else if (ch == '{')
            {
                if (braceDepth > 0) braceDepth--;
                else { prefixStart = j + 1; break; }
            }
            else if ((ch == ';' || ch == ',') && parenDepth == 0 && braceDepth == 0)
            {
                prefixStart = j + 1;
                break;
            }
        }

        var localExprPrefix = stripped[prefixStart..position];
        if (Regex.IsMatch(localExprPrefix, @"\basync\b[^;{}=]*=>"))
            return true;

        return innermost?.IsAsync ?? false;
    }

    private static bool IsProcessStartSafelyHandled(string stripped, int matchIndex, int matchLength)
    {
        var openParen = matchIndex + matchLength - 1;
        var closeParen = FindMatchingParen(stripped, openParen);
        if (closeParen < 0)
            return false;

        // Pattern 2: immediate ?.Dispose() or .Dispose()
        var afterCall = stripped[(closeParen + 1)..];
        if (Regex.IsMatch(afterCall, @"^\s*\??\.\s*Dispose\s*\(\s*\)"))
            return true;

        // Walk backward to statement start at paren/brace depth 0
        var parenDepth = 0;
        var braceDepth = 0;
        var stmtStart = 0;
        for (var j = matchIndex - 1; j >= 0; j--)
        {
            var ch = stripped[j];
            if (ch == ')') parenDepth++;
            else if (ch == '(')
            {
                if (parenDepth > 0) parenDepth--;
            }
            else if (ch == '}')
            {
                if (parenDepth == 0 && braceDepth == 0)
                {
                    stmtStart = j + 1;
                    break;
                }
                braceDepth++;
            }
            else if (ch == '{')
            {
                if (braceDepth > 0) braceDepth--;
                else
                {
                    stmtStart = j + 1;
                    break;
                }
            }
            else if (ch == ';' && parenDepth == 0 && braceDepth == 0)
            {
                stmtStart = j + 1;
                break;
            }
        }

        // Walk forward to statement end ';'
        parenDepth = 0;
        braceDepth = 0;
        var stmtEnd = stripped.Length;
        for (var j = closeParen + 1; j < stripped.Length; j++)
        {
            var ch = stripped[j];
            if (ch == '(') parenDepth++;
            else if (ch == ')') { if (parenDepth > 0) parenDepth--; }
            else if (ch == '{') braceDepth++;
            else if (ch == '}') { if (braceDepth > 0) braceDepth--; }
            else if (ch == ';' && parenDepth == 0 && braceDepth == 0)
            {
                stmtEnd = j;
                break;
            }
        }

        var stmtPrefix = stripped[stmtStart..matchIndex].TrimStart();

        // Pattern 1: using var ... = Process.Start(...) or using (... Process.Start(...))
        if (Regex.IsMatch(stmtPrefix, @"^(?:await\s+)?using\b"))
            return true;

        // Pattern 3: direct return Process.Start(...)
        if (Regex.IsMatch(stmtPrefix, @"^return\b") &&
            !stmtPrefix.Contains("=>", StringComparison.Ordinal))
        {
            return true;
        }

        // Pattern 4: StartAndDisposeProcess(..., ... => Process.Start(...))
        if (Regex.IsMatch(stmtPrefix, @"\bStartAndDisposeProcess\s*\("))
            return true;

        // Pattern 2 fallback: statement ends with ?.Dispose() / .Dispose()
        var stmtTail = stripped[(closeParen + 1)..stmtEnd];
        if (Regex.IsMatch(stmtTail, @"^\s*\??\.\s*Dispose\s*\(\s*\)\s*$"))
            return true;

        // Pattern 5: var proc = Process.Start(...); ... ClientProcess = proc; (or using (proc))
        var assignMatch = Regex.Match(stmtPrefix, @"^(?:var|Process\??)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*$");
        if (assignMatch.Success)
        {
            var varName = Regex.Escape(assignMatch.Groups[1].Value);
            var enclosingBraceStart = FindEnclosingOpenBrace(stripped, stmtStart);
            var enclosingBraceEnd = enclosingBraceStart >= 0 ? FindMatchingBrace(stripped, enclosingBraceStart) : stripped.Length - 1;
            if (enclosingBraceEnd > stmtEnd)
            {
                var restOfBlock = stripped[stmtEnd..enclosingBraceEnd];
                if (Regex.IsMatch(restOfBlock, $@"\bClientProcess\s*=\s*{varName}\s*;") ||
                    Regex.IsMatch(restOfBlock, $@"\busing\s*\(\s*{varName}\s*\)"))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int FindEnclosingOpenBrace(string text, int index)
    {
        var depth = 0;
        for (var i = index - 1; i >= 0; i--)
        {
            if (text[i] == '}') depth++;
            else if (text[i] == '{')
            {
                if (depth == 0) return i;
                depth--;
            }
        }
        return -1;
    }

    private static int LastTopLevelEquals(string s)
    {
        var paren = 0;
        for (var i = s.Length - 1; i >= 0; i--)
        {
            var c = s[i];
            if (c == ')') paren++;
            else if (c == '(') paren--;
            else if (c == '=' && paren == 0)
            {
                var prev = i > 0 ? s[i - 1] : '\0';
                var next = i + 1 < s.Length ? s[i + 1] : '\0';
                if (prev is not ('=' or '!' or '<' or '>') && next is not ('=' or '>'))
                    return i;
            }
        }
        return -1;
    }

    private static int FindFirstTopLevelParen(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '(')
                return i;
        }
        return -1;
    }

    private static int FindMatchingParen(string text, int openParenIndex)
    {
        var depth = 0;
        for (var i = openParenIndex; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static int FindMatchingBrace(string text, int openBraceIndex)
    {
        var depth = 0;
        for (var i = openBraceIndex; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
        return index;
    }

    private static bool IsWordAt(string text, int index, string word)
    {
        if (index < 0 || index + word.Length > text.Length)
            return false;

        if (!text.AsSpan(index, word.Length).SequenceEqual(word.AsSpan()))
            return false;

        var after = index + word.Length;
        return after >= text.Length || (!char.IsLetterOrDigit(text[after]) && text[after] != '_');
    }

    private static int GetLineNumber(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\n')
                line++;
        }
        return line;
    }

    private static string FindRepoRoot()
    {
        var start = TestContext.CurrentContext?.TestDirectory;
        if (string.IsNullOrEmpty(start))
            start = AppContext.BaseDirectory;

        var dir = new DirectoryInfo(start);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flow.Launcher.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate Flow.Launcher.sln above {start}");
    }

    #endregion
}
