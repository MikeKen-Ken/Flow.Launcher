using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Linq;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Helper;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Resources.Controls;
using Flow.Launcher.SearchFilters;
using iNKORE.UI.WPF.Modern;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
[Category("ThemeContrastGate")]
public partial class ThemeContrastGateTests
{
    private static readonly XNamespace PresNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Color[] LightBackdrops =
    [
        Color.FromRgb(0xFF, 0xFF, 0xFF),
        Color.FromRgb(0xF3, 0xF3, 0xF3),
        Color.FromRgb(0xDC, 0xE4, 0xEC)
    ];

    private static readonly Color[] DarkBackdrops =
    [
        Color.FromRgb(0x00, 0x00, 0x00),
        Color.FromRgb(0x1A, 0x1A, 0x1A),
        Color.FromRgb(0x20, 0x20, 0x20)
    ];

    private static readonly (string Name, Color Color)[] Win11Accents =
    [
        ("Blue", Color.FromRgb(0x00, 0x78, 0xD4)),
        ("Teal", Color.FromRgb(0x00, 0xB7, 0xC3)),
        ("Amber", Color.FromRgb(0xFF, 0xB9, 0x00)),
        ("Coral", Color.FromRgb(0xFF, 0x8C, 0x00)),
        ("Rose", Color.FromRgb(0xE7, 0x48, 0x56)),
        ("Mint", Color.FromRgb(0x00, 0xCC, 0x6A)),
        ("Lavender", Color.FromRgb(0x87, 0x64, 0xB8)),
        ("Silver", Color.FromRgb(0xC8, 0xC8, 0xC8))
    ];

    [GeneratedRegex(@"#(?:[0-9A-Fa-f]{2})?808080\b", RegexOptions.Compiled)]
    private static partial Regex HardcodedGray808080Regex();

    [GeneratedRegex(@"^\{(?:DynamicResource|StaticResource)\s+([^\s\}]+)\}$", RegexOptions.Compiled)]
    private static partial Regex ResourceRefRegex();

    [GeneratedRegex(@"^\{[^:]+:DynamicColor\s+([^\s\}]+)\}$", RegexOptions.Compiled)]
    private static partial Regex DynamicColorRefRegex();

    [Test]
    public void BuiltInThemes_CountMetadataHighlightStyleAndZeroDuplicateSetters_Valid()
    {
        var repoRoot = FindRepoRoot();
        var themesDir = Path.Combine(repoRoot, "Flow.Launcher", "Themes");
        var basePath = Path.Combine(themesDir, "Base.xaml");
        var lightPath = Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Light.xaml");
        var darkPath = Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Dark.xaml");

        var themeFiles = Directory.GetFiles(themesDir, "*.xaml", SearchOption.TopDirectoryOnly)
            .Where(p => !string.Equals(Path.GetFileName(p), "Base.xaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.That(themeFiles.Count, Is.InRange(4, 6),
            $"Expected 4–6 built-in themes in Flow.Launcher/Themes, found {themeFiles.Count}: {string.Join(", ", themeFiles.Select(Path.GetFileName))}");

        var filesToCheckDuplicates = new List<string> { basePath, lightPath, darkPath };
        filesToCheckDuplicates.AddRange(themeFiles);

        var errors = new List<string>();

        foreach (var file in filesToCheckDuplicates)
        {
            var doc = XDocument.Load(file);
            CheckDuplicateSetters(Path.GetFileName(file), doc, errors);
        }

        foreach (var themeFile in themeFiles)
        {
            var fileName = Path.GetFileName(themeFile);
            using (var reader = XmlReader.Create(themeFile))
            {
                reader.MoveToContent();
                // Rewind to verify leading metadata comment exists before root element.
            }

            using var commentReader = XmlReader.Create(themeFile);
            string headerComment = null;
            while (commentReader.Read())
            {
                if (commentReader.NodeType == XmlNodeType.XmlDeclaration || commentReader.NodeType == XmlNodeType.Whitespace)
                    continue;
                if (commentReader.NodeType == XmlNodeType.Comment)
                {
                    headerComment = commentReader.Value;
                    break;
                }
                break;
            }

            if (string.IsNullOrWhiteSpace(headerComment) ||
                !headerComment.Contains("Name:", StringComparison.OrdinalIgnoreCase) ||
                !headerComment.Contains("IsDark:", StringComparison.OrdinalIgnoreCase) ||
                !headerComment.Contains("HasBlur:", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{fileName}: missing valid XML header comment with Name:, IsDark:, and HasBlur:.");
            }

            var doc = XDocument.Load(themeFile);
            var highlightStyle = doc.Descendants(PresNs + "Style")
                .FirstOrDefault(s => s.Attribute(XNs + "Key")?.Value == "HighlightStyle");
            if (highlightStyle == null)
            {
                errors.Add($"{fileName}: missing HighlightStyle.");
            }
            else
            {
                var weight = highlightStyle.Elements(PresNs + "Setter")
                    .FirstOrDefault(s => s.Attribute("Property")?.Value == "Inline.FontWeight")
                    ?.Attribute("Value")?.Value;
                if (weight is not ("Bold" or "SemiBold"))
                {
                    errors.Add($"{fileName}: HighlightStyle Inline.FontWeight must be Bold or SemiBold (found '{weight ?? "<null>"}').");
                }
            }
        }

        Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors));
    }

    [Test]
    public void AllBuiltInThemes_CoreUiPairs_PassWcagAaWithTrueAlphaCompositing()
    {
        var repoRoot = FindRepoRoot();
        var themesDir = Path.Combine(repoRoot, "Flow.Launcher", "Themes");
        var baseDict = ParsedDictionary.Load(Path.Combine(themesDir, "Base.xaml"));
        var lightDict = ParsedDictionary.Load(Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Light.xaml"));
        var darkDict = ParsedDictionary.Load(Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Dark.xaml"));
        var templateDoc = XDocument.Load(Path.Combine(repoRoot, "Flow.Launcher", "Resources", "CustomControlTemplate.xaml"));

        var themeFiles = Directory.GetFiles(themesDir, "*.xaml", SearchOption.TopDirectoryOnly)
            .Where(p => !string.Equals(Path.GetFileName(p), "Base.xaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.That(themeFiles.Count, Is.InRange(4, 6));

        var failures = new List<string>();

        foreach (var themeFile in themeFiles)
        {
            var themeName = Path.GetFileName(themeFile);
            var themeDict = ParsedDictionary.Load(themeFile);
            var systemBg = themeDict.GetString("SystemBG") ?? "Auto";
            var hasBlur = string.Equals(themeDict.GetString("ThemeBlurEnabled"), "True", StringComparison.OrdinalIgnoreCase);

            var schemes = systemBg.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                ? new[] { true, false }
                : new[] { systemBg.Equals("Dark", StringComparison.OrdinalIgnoreCase) };

            foreach (var isDark in schemes)
            {
                var schemeDict = isDark ? darkDict : lightDict;
                // Real WPF MergedDictionaries precedence in Flow.Launcher:
                // App.xaml ThemeResources (Light/Dark) -> Theme's MergedDictionaries (Base.xaml) -> Theme.xaml
                var stack = new DictionaryStack(schemeDict, baseDict, themeDict);
                var schemeLabel = isDark ? "Dark" : "Light";

                var bgKey = isDark ? "DarkBG" : "LightBG";
                var rawSurface = stack.TryResolveColor(bgKey)
                    ?? stack.TryResolveStyleSetterColor("WindowBorderStyle", "Background")
                    ?? throw new AssertionException($"{themeName} ({schemeLabel}): could not resolve window surface color.");

                var candidateSurfaces = new List<(string Label, Color Color)>
                {
                    ("Solid", Opaque(rawSurface))
                };

                if (hasBlur && rawSurface.A < 255)
                {
                    var backdrops = isDark ? DarkBackdrops : LightBackdrops;
                    foreach (var backdrop in backdrops)
                    {
                        candidateSurfaces.Add(($"AcrylicOver({backdrop})", CompositeOver(rawSurface, backdrop)));
                    }
                }

                foreach (var (surfaceLabel, surfaceBg) in candidateSurfaces)
                {
                    var context = $"{themeName} [{schemeLabel}/{surfaceLabel}]";

                    // Core text & query controls on window surface
                    CheckStyleForegroundContrast(stack, "QueryBoxStyle", "Foreground", surfaceBg, $"{context} QueryBox", failures);
                    CheckStyleForegroundContrast(stack, "QuerySuggestionBoxStyle", "Foreground", surfaceBg, $"{context} QuerySuggestionBox", failures);
                    CheckStyleForegroundContrast(stack, "ItemTitleStyle", "Foreground", surfaceBg, $"{context} ItemTitle", failures);
                    CheckStyleForegroundContrast(stack, "ItemSubTitleStyle", "Foreground", surfaceBg, $"{context} ItemSubTitle", failures);
                    CheckStyleForegroundContrast(stack, "ClockBox", "Foreground", surfaceBg, $"{context} ClockBox", failures);
                    CheckStyleForegroundContrast(stack, "DateBox", "Foreground", surfaceBg, $"{context} DateBox", failures);
                    CheckStyleForegroundContrast(stack, "PreviewItemTitleStyle", "Foreground", surfaceBg, $"{context} PreviewItemTitle", failures);
                    CheckStyleForegroundContrast(stack, "PreviewItemSubTitleStyle", "Foreground", surfaceBg, $"{context} PreviewItemSubTitle", failures);

                    // Selected row background & selected text controls
                    var selectedRawBg = stack.TryResolveColor("ItemSelectedBackgroundColor")
                        ?? throw new AssertionException($"{context}: missing ItemSelectedBackgroundColor.");
                    var selectedRowBg = CompositeOver(selectedRawBg, surfaceBg);

                    CheckStyleForegroundContrast(stack, "ItemTitleSelectedStyle", "Foreground", selectedRowBg, $"{context} SelectedTitle", failures);
                    CheckStyleForegroundContrast(stack, "ItemSubTitleSelectedStyle", "Foreground", selectedRowBg, $"{context} SelectedSubTitle", failures);

                    // Hotkeys (unselected & selected)
                    var hotkeyBgRaw = stack.TryResolveStyleSetterColor("ItemHotkeyBGStyle", "Background") ?? Colors.Transparent;
                    var hotkeyBg = CompositeOver(hotkeyBgRaw, surfaceBg);
                    CheckStyleForegroundContrast(stack, "ItemHotkeyStyle", "Foreground", hotkeyBg, $"{context} Hotkey", failures);

                    var hotkeySelectedBgRaw = stack.TryResolveStyleSetterColor("ItemHotkeyBGSelectedStyle", "Background") ?? Colors.Transparent;
                    var hotkeySelectedBg = CompositeOver(hotkeySelectedBgRaw, selectedRowBg);
                    CheckStyleForegroundContrast(stack, "ItemHotkeySelectedStyle", "Foreground", hotkeySelectedBg, $"{context} SelectedHotkey", failures);

                    // History Delete button & History Command
                    CheckBrushContrast(stack, "DeleteHistoryButtonForeground", surfaceBg, $"{context} DeleteHistoryButton", failures);
                    CheckBrushContrast(stack, "DeleteHistoryButtonForeground", selectedRowBg, $"{context} DeleteHistoryButton (Selected)", failures);
                    if (stack.TryResolveColor("DeleteHistoryHoverBackground") is { } deleteHoverRaw)
                    {
                        CheckBrushContrast(stack, "DeleteHistoryButtonForeground", CompositeOver(deleteHoverRaw, surfaceBg), $"{context} DeleteHistoryButton (Hover)", failures);
                    }

                    CheckBrushContrast(stack, "HistoryCommandForeground", surfaceBg, $"{context} HistoryCommand", failures);
                    CheckBrushContrast(stack, "HistoryCommandForeground", selectedRowBg, $"{context} HistoryCommand (Selected)", failures);

                    if (stack.TryResolveColor("HistoryExecuteBackground") is { } execBg)
                    {
                        CheckBrushContrast(stack, "HistoryExecuteForeground", CompositeOver(execBg, surfaceBg), $"{context} HistoryExecuteChip", failures);
                    }

                    if (stack.TryResolveColor("HistoryDestructiveBackground") is { } destrBg)
                    {
                        CheckBrushContrast(stack, "HistoryDestructiveForeground", CompositeOver(destrBg, surfaceBg), $"{context} HistoryDestructiveChip", failures);
                    }

                    // Semantic text & elevation surfaces (ActionFooter, EmptyStateArea, ContextMenuHeader)
                    CheckBrushContrast(stack, "TextPrimaryBrush", surfaceBg, $"{context} TextPrimary", failures);
                    CheckBrushContrast(stack, "TextSecondaryBrush", surfaceBg, $"{context} TextSecondary", failures);

                    if (stack.TryResolveColor("SurfaceElevationBrush") is { } elevRaw)
                    {
                        var elevBg = CompositeOver(elevRaw, surfaceBg);
                        CheckBrushContrast(stack, "TextPrimaryBrush", elevBg, $"{context} TextPrimary on SurfaceElevation", failures);
                        CheckBrushContrast(stack, "TextSecondaryBrush", elevBg, $"{context} TextSecondary on SurfaceElevation", failures);
                    }

                    // Preview Markdown text & inline/fenced code blocks
                    CheckBrushContrast(stack, "MarkdownBodyForeground", surfaceBg, $"{context} MarkdownBody", failures);
                    CheckBrushContrast(stack, "MarkdownHeadingForeground", surfaceBg, $"{context} MarkdownHeading", failures);
                    CheckBrushContrast(stack, "MarkdownAccentBrush", surfaceBg, $"{context} MarkdownAccent", failures);

                    if (stack.TryResolveColor("MarkdownCodeBackground") is { } mdCodeRaw)
                    {
                        var mdCodeBg = CompositeOver(mdCodeRaw, surfaceBg);
                        CheckBrushContrast(stack, "MarkdownCodeForeground", mdCodeBg, $"{context} MarkdownCode", failures);
                    }
                }
            }
        }

        // SettingsPaneTheme BackdropInfo (Color04B on Color01B) in Light & Dark
        foreach (var (schemeName, dict) in new[] { ("Light", lightDict), ("Dark", darkDict) })
        {
            var stack = new DictionaryStack(dict);
            var backdropInfoBg = stack.TryResolveColor("Color01B") ?? throw new AssertionException($"{schemeName}: missing Color01B");
            CheckBrushContrast(stack, "Color04B", backdropInfoBg, $"SettingsPaneTheme [{schemeName}] BackdropInfo (Color04B on Color01B)", failures);
        }

        // CodeHighlightTheme Light & Dark syntax palettes against code block backgrounds
        var lightCodeBg = lightDict.TryResolveColor("Color03B") ?? Color.FromRgb(0xE5, 0xE5, 0xE5);
        VerifyCodeHighlightThemeContrast(CodeHighlightTheme.VSCodeLight, Opaque(lightCodeBg), "VSCodeLight on Light Color03B", failures);

        var darkCodeBg = darkDict.TryResolveColor("MarkdownCodeBackground") ?? Color.FromRgb(0x1D, 0x1D, 0x1D);
        foreach (var darkSyntaxTheme in new[]
        {
            CodeHighlightTheme.VSCodeDarkPlus,
            CodeHighlightTheme.CatppuccinMacchiato,
            CodeHighlightTheme.OneDark
        })
        {
            VerifyCodeHighlightThemeContrast(darkSyntaxTheme, Opaque(darkCodeBg), $"{darkSyntaxTheme.Name} on Dark MarkdownCodeBackground", failures);
        }

        // CustomControlTemplate DocumentStyleGithubLikeDark CodeBlock / CodeSpan
        var darkDocStyle = templateDoc.Descendants(PresNs + "Style")
            .First(s => s.Attribute(XNs + "Key")?.Value == "DocumentStyleGithubLikeDark");
        foreach (var tag in new[] { "CodeBlock", "CodeSpan" })
        {
            var triggers = darkDocStyle.Descendants(PresNs + "Trigger")
                .Where(t => t.Attribute("Property")?.Value == "Tag" && t.Attribute("Value")?.Value == tag);
            foreach (var trigger in triggers)
            {
                var fgStr = trigger.Elements(PresNs + "Setter").FirstOrDefault(s => s.Attribute("Property")?.Value == "Foreground")?.Attribute("Value")?.Value;
                var bgStr = trigger.Elements(PresNs + "Setter").FirstOrDefault(s => s.Attribute("Property")?.Value == "Background")?.Attribute("Value")?.Value;
                if (fgStr != null && bgStr != null)
                {
                    var fg = (Color)ColorConverter.ConvertFromString(fgStr);
                    var bg = (Color)ColorConverter.ConvertFromString(bgStr);
                    var ratio = ContrastRatio(CompositeOver(fg, Opaque(bg)), Opaque(bg));
                    if (ratio < 4.5)
                    {
                        failures.Add($"DocumentStyleGithubLikeDark {tag}: contrast {ratio:F2}:1 < 4.5:1 ({fgStr} on {bgStr})");
                    }
                }
            }
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    [Test]
    public void QueryFilterChipPalette_AllThemesAndWin11Accents_MeetWcagAaUnderPolarityMismatch()
    {
        var repoRoot = FindRepoRoot();
        var themesDir = Path.Combine(repoRoot, "Flow.Launcher", "Themes");
        var baseDict = ParsedDictionary.Load(Path.Combine(themesDir, "Base.xaml"));
        var lightDict = ParsedDictionary.Load(Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Light.xaml"));
        var darkDict = ParsedDictionary.Load(Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Dark.xaml"));

        var themeFiles = Directory.GetFiles(themesDir, "*.xaml", SearchOption.TopDirectoryOnly)
            .Where(p => !string.Equals(Path.GetFileName(p), "Base.xaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var failures = new List<string>();

        foreach (var themeFile in themeFiles)
        {
            var themeName = Path.GetFileName(themeFile);
            var themeDict = ParsedDictionary.Load(themeFile);
            var systemBg = themeDict.GetString("SystemBG") ?? "Auto";

            var schemes = systemBg.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                ? new[] { true, false }
                : new[] { systemBg.Equals("Dark", StringComparison.OrdinalIgnoreCase) };

            foreach (var isDark in schemes)
            {
                // Intentionally test both normal and OS polarity-mismatched ColorScheme backgrounds.
                var schemeDict = isDark ? darkDict : lightDict;
                var stack = new DictionaryStack(schemeDict, baseDict, themeDict);

                var surfaceRaw = stack.TryResolveColor(isDark ? "DarkBG" : "LightBG")
                    ?? stack.TryResolveStyleSetterColor("WindowBorderStyle", "Background")
                    ?? QueryFilterChipPalette.FallbackSurface;
                var queryText = stack.TryResolveStyleSetterColor("QueryBoxStyle", "Foreground")
                    ?? (isDark ? Colors.White : Color.FromRgb(0x1B, 0x1B, 0x1B));

                // Test both raw surface and inverted polarity text to ensure QueryFilterChipPalette auto-nudges.
                var textVariants = new[]
                {
                    ("MatchedText", queryText),
                    ("MismatchedInvertedText", isDark ? Color.FromRgb(0x1B, 0x1B, 0x1B) : Colors.White)
                };

                foreach (var (textVariant, textInput) in textVariants)
                {
                    foreach (var (accentName, accent) in Win11Accents)
                    {
                        var palette = QueryFilterChipPalette.Create(textInput, surfaceRaw, accent);
                        var ctx = $"{themeName} [{(isDark ? "Dark" : "Light")}/{textVariant}/Accent={accentName}]";

                        AssertContrast(palette.Text.Color, palette.Fill.Color, $"{ctx} ChipText/ChipFill", failures);
                        AssertContrast(palette.Text.Color, palette.FillHover.Color, $"{ctx} ChipText/ChipFillHover", failures);
                        AssertContrast(palette.Text.Color, palette.PanelFill.Color, $"{ctx} ChipText/PanelFill", failures);
                        AssertContrast(palette.Text.Color, palette.FieldFill.Color, $"{ctx} ChipText/FieldFill", failures);
                        AssertContrast(palette.SelectedText.Color, palette.SelectedFill.Color, $"{ctx} SelectedText/SelectedFill", failures);
                        AssertContrast(palette.BadgeText.Color, palette.BadgeFill.Color, $"{ctx} BadgeText/BadgeFill", failures);
                    }
                }
            }
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    [Test]
    public void UiXamlFiles_ContainZeroHardcodedLegacyChromeOrPlaceholderTokens()
    {
        var repoRoot = FindRepoRoot();
        var relativePaths = new[]
        {
            Path.Combine("Flow.Launcher", "Themes", "Base.xaml"),
            Path.Combine("Flow.Launcher", "MainWindow.xaml"),
            Path.Combine("Flow.Launcher", "ResultListBox.xaml"),
            Path.Combine("Flow.Launcher", "SearchFilters", "QueryFilterBar.xaml"),
            Path.Combine("Flow.Launcher", "SearchFilters", "QueryFilterExtensionPicker.xaml"),
            Path.Combine("Flow.Launcher", "SearchFilters", "QueryFilterSizePicker.xaml"),
            Path.Combine("Flow.Launcher", "SearchFilters", "QueryFilterContentPicker.xaml"),
            Path.Combine("Flow.Launcher", "SettingPages", "Views", "SettingsPaneTheme.xaml"),
            Path.Combine("Flow.Launcher", "Msg.xaml"),
            Path.Combine("Flow.Launcher", "MsgWithButton.xaml"),
            Path.Combine("Flow.Launcher", "Resources", "CustomControlTemplate.xaml")
        };

        var bannedLiterals = new[]
        {
            "#28000000",
            "#89000000",
            "#62FFFFFF",
            "#ebebeb",
            "#8e94a4",
            "#E0E7DFDA",
            "sdfdsf",
            "fwafaw"
        };

        var violations = new List<string>();

        foreach (var relPath in relativePaths)
        {
            var fullPath = Path.Combine(repoRoot, relPath);
            Assert.That(File.Exists(fullPath), Is.True, $"Missing XAML file: {relPath}");

            var lines = File.ReadAllLines(fullPath);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var grayMatch = HardcodedGray808080Regex().Match(line);
                if (grayMatch.Success)
                {
                    violations.Add($"{relPath}:{i + 1}: forbidden hardcoded gray token '{grayMatch.Value}'");
                }

                foreach (var literal in bannedLiterals)
                {
                    if (line.Contains(literal, StringComparison.OrdinalIgnoreCase))
                    {
                        violations.Add($"{relPath}:{i + 1}: forbidden hardcoded token '{literal}'");
                    }
                }
            }
        }

        Assert.That(violations, Is.Empty, string.Join(Environment.NewLine, violations));
    }

    [Test]
    public void BaseTheme_RadiusPill_IsWpfSafeNonDistortingRadius()
    {
        var repoRoot = FindRepoRoot();
        var basePath = Path.Combine(repoRoot, "Flow.Launcher", "Themes", "Base.xaml");
        var filterBarPath = Path.Combine(repoRoot, "Flow.Launcher", "SearchFilters", "QueryFilterBar.xaml");

        var baseDoc = XDocument.Load(basePath);
        var radiusPillElement = baseDoc.Descendants(PresNs + "CornerRadius")
            .FirstOrDefault(e => e.Attribute(XNs + "Key")?.Value == "RadiusPill");

        Assert.That(radiusPillElement, Is.Not.Null, "Base.xaml must define CornerRadius x:Key=\"RadiusPill\".");

        var converter = new System.Windows.CornerRadiusConverter();
        var parsed = (System.Windows.CornerRadius)converter.ConvertFromInvariantString(radiusPillElement!.Value.Trim())!;
        Assert.Multiple(() =>
        {
            Assert.That(parsed.TopLeft, Is.InRange(8, 16), $"RadiusPill TopLeft ({parsed.TopLeft}) must stay in [8, 16] so wide WPF chips stay capsules instead of ellipses.");
            Assert.That(parsed.TopRight, Is.EqualTo(parsed.TopLeft));
            Assert.That(parsed.BottomRight, Is.EqualTo(parsed.TopLeft));
            Assert.That(parsed.BottomLeft, Is.EqualTo(parsed.TopLeft));
        });

        var filterBarDoc = XDocument.Load(filterBarPath);
        var oversizedRadii = new List<string>();
        foreach (var element in filterBarDoc.Descendants())
        {
            var attr = element.Attribute("CornerRadius")?.Value;
            if (string.IsNullOrWhiteSpace(attr) || attr.TrimStart().StartsWith('{'))
                continue;

            var radius = (System.Windows.CornerRadius)converter.ConvertFromInvariantString(attr.Trim())!;
            if (radius.TopLeft >= 50 || radius.TopRight >= 50 || radius.BottomRight >= 50 || radius.BottomLeft >= 50)
            {
                oversizedRadii.Add($"{element.Name.LocalName}: CornerRadius=\"{attr}\"");
            }
        }

        Assert.That(oversizedRadii, Is.Empty,
            $"QueryFilterBar.xaml must not contain oversized WPF CornerRadius (>= 50): {string.Join(", ", oversizedRadii)}");
    }

    [Test]
    [NonParallelizable]
    public async Task Win11Light_SystemDarkAndLightSwitch_UpdatesThemeResourcesAndSelectedBackgroundAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
        await application.Dispatcher.InvokeAsync(async () =>
        {
            var savedResources = application.Resources;
            var savedWindow = application.MainWindow;
            var savedShutdownMode = application.ShutdownMode;
            var savedAppTheme = ThemeManager.Current.ApplicationTheme;
            var currentField = typeof(ThemeResources).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic);
            var savedThemeResourcesCurrent = currentField?.GetValue(null);
            var portableDirectoryExisted = Directory.Exists(DataLocation.PortableDataPath);
            Window window = null;

            try
            {
                // Isolate from any prior test's ThemeResources singleton in the same process.
                currentField?.SetValue(null, null);
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Directory.CreateDirectory(DataLocation.PortableDataPath);

                var repoRoot = FindRepoRoot();
                var lightPath = Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Light.xaml");
                var darkPath = Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Dark.xaml");
                var themesDir = Path.Combine(Constant.ProgramDirectory, "Themes");
                var basePath = Path.Combine(themesDir, "Base.xaml");
                var win11LightPath = Path.Combine(themesDir, "Win11Light.xaml");

                var lightUri = SecurityElement.Escape(new Uri(lightPath, UriKind.Absolute).AbsoluteUri);
                var darkUri = SecurityElement.Escape(new Uri(darkPath, UriKind.Absolute).AbsoluteUri);
                var themeResourcesHost = (ResourceDictionary)XamlReader.Parse($"""
                    <ResourceDictionary
                        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:ui="http://schemas.inkore.net/lib/ui/wpf/modern">
                        <ResourceDictionary.MergedDictionaries>
                            <ui:ThemeResources>
                                <ui:ThemeResources.ThemeDictionaries>
                                    <ResourceDictionary x:Key="Light" ui:ThemeDictionary.Key="Light">
                                        <ResourceDictionary.MergedDictionaries>
                                            <ResourceDictionary Source="{lightUri}" />
                                        </ResourceDictionary.MergedDictionaries>
                                    </ResourceDictionary>
                                    <ResourceDictionary x:Key="Dark" ui:ThemeDictionary.Key="Dark">
                                        <ResourceDictionary.MergedDictionaries>
                                            <ResourceDictionary Source="{darkUri}" />
                                        </ResourceDictionary.MergedDictionaries>
                                    </ResourceDictionary>
                                </ui:ThemeResources.ThemeDictionaries>
                            </ui:ThemeResources>
                        </ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                    """);

                // Simulate App.xaml startup defaulting to Light before preloading Win11Light.xaml
                ThemeManager.Current.ApplicationTheme = ApplicationTheme.Light;

                var root = new ResourceDictionary();
                application.Resources = root;
                root.MergedDictionaries.Add(themeResourcesHost);
                root.MergedDictionaries.Add(new iNKORE.UI.WPF.Modern.Controls.XamlControlsResources());
                if (application.TryFindResource("SystemAccentColorLight1Brush") == null)
                {
                    root["SystemAccentColorLight1Brush"] = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
                }
                if (application.TryFindResource("ContentControlThemeFontFamily") == null)
                {
                    root["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI");
                }

                var preloadedWin11 = LoadWin11LightDictionary(win11LightPath, basePath);
                root.MergedDictionaries.Add(preloadedWin11);

                window = new Window
                {
                    Left = -10000,
                    Top = -10000,
                    Width = 400,
                    Height = 100,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None
                };
                application.MainWindow = window;
                window.Show();

                var settings = new Settings
                {
                    Theme = "Win11Light",
                    ColorScheme = Constant.System,
                    BackdropType = BackdropTypes.None,
                    UseDropShadowEffect = false
                };
                var theme = new Theme(Mock.Of<IPublicAPI>(), settings);

                // Switch to System Dark
                ThemeColorSchemeHelper.Apply(Constant.System, () => true);
                Assert.That(theme.ChangeTheme("Win11Light"), Is.True);
                application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);

                Assert.Multiple(() =>
                {
                    Assert.That(ThemeManager.Current.ActualApplicationTheme, Is.EqualTo(ApplicationTheme.Dark));
                    Assert.That(GetResourceColor(application, "Color05B"), Is.EqualTo(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
                    Assert.That(GetResourceColor(application, "TextPrimaryBrush"), Is.EqualTo(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
                    Assert.That(GetResourceColor(application, "HistoryCommandForeground"), Is.EqualTo(Color.FromArgb(0xFF, 0x8C, 0xCB, 0xFF)));
                    Assert.That(GetResourceColor(application, "ItemTitleSelectedForeground"), Is.EqualTo(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
                    Assert.That(GetResourceColor(application, "ItemSelectedBackgroundColor"), Is.EqualTo(Color.FromArgb(0xCC, 0x38, 0x3A, 0x40)));
                });

                // Switch to System Light
                ThemeColorSchemeHelper.Apply(Constant.System, () => false);
                await theme.RefreshFrameAsync();
                application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);

                Assert.Multiple(() =>
                {
                    Assert.That(ThemeManager.Current.ActualApplicationTheme, Is.EqualTo(ApplicationTheme.Light));
                    Assert.That(GetResourceColor(application, "Color05B"), Is.EqualTo(Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B)));
                    Assert.That(GetResourceColor(application, "ItemTitleSelectedForeground"), Is.EqualTo(Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B)));
                    Assert.That(GetResourceColor(application, "ItemSelectedBackgroundColor"), Is.EqualTo(Color.FromArgb(0xDC, 0xE4, 0xE7, 0xEC)));
                });
            }
            finally
            {
                window?.Close();
                if (currentField?.GetValue(null) != null)
                {
                    ThemeManager.Current.ApplicationTheme = savedAppTheme;
                }
                currentField?.SetValue(null, savedThemeResourcesCurrent);
                application.Resources = savedResources;
                application.MainWindow = savedWindow;
                application.ShutdownMode = savedShutdownMode;
                if (!portableDirectoryExisted && Directory.Exists(DataLocation.PortableDataPath))
                {
                    try { Directory.Delete(DataLocation.PortableDataPath, true); } catch { }
                }
            }
        }).Task.Unwrap();
#pragma warning restore VSTHRD001
    }

    private static Task<Application> GetApplicationAsync()
    {
        var current = Application.Current;
        if (current != null)
        {
            if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished ||
                !current.Dispatcher.Thread.IsAlive)
            {
                throw new InvalidOperationException(
                    "The existing WPF application dispatcher is unavailable. Run the tests in a fresh process.");
            }

            return Task.FromResult(current);
        }

        var ready = new TaskCompletionSource<Application>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ready.SetResult(application);
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    private static Color GetResourceColor(Application app, string key)
    {
        var resource = app.TryFindResource(key);
        Assert.That(resource, Is.InstanceOf<SolidColorBrush>(), $"Expected resource '{key}' to be a SolidColorBrush, got {resource?.GetType().FullName ?? "<null>"}.");
        return ((SolidColorBrush)resource).Color;
    }

    private static ResourceDictionary LoadWin11LightDictionary(string win11LightPath, string basePath)
    {
        try
        {
            return new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Win11Light.xaml", UriKind.Absolute) };
        }
        catch
        {
            var baseUri = new Uri(basePath, UriKind.Absolute).AbsoluteUri;
            var xaml = File.ReadAllText(win11LightPath)
                .Replace("pack://application:,,,/Themes/Base.xaml", baseUri, StringComparison.Ordinal);
            var dict = (ResourceDictionary)XamlReader.Parse(xaml);
            typeof(ResourceDictionary)
                .GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(dict, new Uri("pack://application:,,,/Themes/Win11Light.xaml", UriKind.Absolute));
            return dict;
        }
    }

    private static void CheckStyleForegroundContrast(
        DictionaryStack stack,
        string styleKey,
        string property,
        Color bg,
        string label,
        List<string> failures)
    {
        var fg = stack.TryResolveStyleSetterColor(styleKey, property);
        if (fg == null)
        {
            failures.Add($"{label}: missing {styleKey}.{property}");
            return;
        }

        var compositedFg = CompositeOver(fg.Value, bg);
        AssertContrast(compositedFg, bg, label, failures);
    }

    private static void CheckBrushContrast(
        DictionaryStack stack,
        string brushKey,
        Color bg,
        string label,
        List<string> failures)
    {
        var fg = stack.TryResolveColor(brushKey);
        if (fg == null)
        {
            failures.Add($"{label}: missing resource '{brushKey}'");
            return;
        }

        var compositedFg = CompositeOver(fg.Value, bg);
        AssertContrast(compositedFg, bg, label, failures);
    }

    private static void VerifyCodeHighlightThemeContrast(
        CodeHighlightTheme syntaxTheme,
        Color bg,
        string label,
        List<string> failures)
    {
        var tokens = new (string Token, Color Color)[]
        {
            (nameof(syntaxTheme.DefaultForeground), syntaxTheme.DefaultForeground),
            (nameof(syntaxTheme.Comment), syntaxTheme.Comment),
            (nameof(syntaxTheme.String), syntaxTheme.String),
            (nameof(syntaxTheme.Number), syntaxTheme.Number),
            (nameof(syntaxTheme.Keyword), syntaxTheme.Keyword),
            (nameof(syntaxTheme.ControlFlow), syntaxTheme.ControlFlow),
            (nameof(syntaxTheme.Type), syntaxTheme.Type),
            (nameof(syntaxTheme.Function), syntaxTheme.Function),
            (nameof(syntaxTheme.Variable), syntaxTheme.Variable),
            (nameof(syntaxTheme.BuiltIn), syntaxTheme.BuiltIn),
            (nameof(syntaxTheme.Punctuation), syntaxTheme.Punctuation),
            (nameof(syntaxTheme.Decorator), syntaxTheme.Decorator),
            (nameof(syntaxTheme.Error), syntaxTheme.Error)
        };

        foreach (var (token, color) in tokens)
        {
            AssertContrast(CompositeOver(color, bg), bg, $"{label} ({token})", failures);
        }
    }

    private static void AssertContrast(Color fg, Color bg, string label, List<string> failures)
    {
        var ratio = ContrastRatio(fg, bg);
        if (ratio < 4.5)
        {
            failures.Add($"{label}: contrast {ratio:F2}:1 < 4.5:1 (fg={fg}, bg={bg})");
        }
    }

    private static void CheckDuplicateSetters(string fileName, XDocument doc, List<string> errors)
    {
        foreach (var style in doc.Descendants(PresNs + "Style"))
        {
            var styleKey = style.Attribute(XNs + "Key")?.Value
                ?? style.Attribute("TargetType")?.Value
                ?? "<anonymous>";

            CheckSetterContainer(fileName, $"Style '{styleKey}'", style.Elements(PresNs + "Setter"), errors);

            foreach (var trigger in style.Descendants()
                .Where(e => e.Name == PresNs + "Trigger"
                    || e.Name == PresNs + "DataTrigger"
                    || e.Name == PresNs + "MultiTrigger"
                    || e.Name == PresNs + "MultiDataTrigger"))
            {
                var triggerSetters = trigger.Elements(PresNs + "Setter")
                    .Concat(trigger.Elements(trigger.Name + ".Setters").Elements(PresNs + "Setter"));
                CheckSetterContainer(fileName, $"Style '{styleKey}' trigger", triggerSetters, errors);
            }
        }
    }

    private static void CheckSetterContainer(
        string fileName,
        string scopeName,
        IEnumerable<XElement> setters,
        List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var setter in setters)
        {
            var prop = setter.Attribute("Property")?.Value;
            var target = setter.Attribute("TargetName")?.Value ?? string.Empty;
            if (string.IsNullOrEmpty(prop))
                continue;

            var key = $"{target}|{prop}";
            if (!seen.Add(key))
            {
                errors.Add($"{fileName}: duplicate Setter for '{prop}'{(string.IsNullOrEmpty(target) ? string.Empty : $" (TargetName={target})")} in {scopeName}");
            }
        }
    }

    private static Color CompositeOver(Color src, Color opaqueDst)
    {
        if (src.A == 255)
            return Opaque(src);
        if (src.A == 0)
            return Opaque(opaqueDst);

        var alpha = src.A / 255.0;
        var invAlpha = 1.0 - alpha;
        return Color.FromRgb(
            (byte)Math.Round(src.R * alpha + opaqueDst.R * invAlpha),
            (byte)Math.Round(src.G * alpha + opaqueDst.G * invAlpha),
            (byte)Math.Round(src.B * alpha + opaqueDst.B * invAlpha));
    }

    private static Color Opaque(Color color) => Color.FromRgb(color.R, color.G, color.B);

    private static double ContrastRatio(Color a, Color b) =>
        QueryFilterChipPalette.ContrastRatio(Opaque(a), Opaque(b));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flow.Launcher.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Flow.Launcher.sln from test directory.");
    }

    private sealed class ParsedStyle
    {
        public string BasedOnKey { get; init; }
        public Dictionary<string, string> Setters { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ParsedDictionary
    {
        public Dictionary<string, string> RawValues { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ParsedStyle> Styles { get; } = new(StringComparer.Ordinal);

        public static ParsedDictionary Load(string path)
        {
            var doc = XDocument.Load(path);
            var dict = new ParsedDictionary();
            if (doc.Root == null)
                return dict;

            foreach (var elem in doc.Root.Elements())
            {
                if (elem.Name.LocalName == "ResourceDictionary.MergedDictionaries")
                    continue;

                var key = elem.Attribute(XNs + "Key")?.Value;
                if (string.IsNullOrEmpty(key))
                    continue;

                if (elem.Name == PresNs + "Style")
                {
                    var basedOnRaw = elem.Attribute("BasedOn")?.Value;
                    var basedOnKey = ExtractResourceKey(basedOnRaw);
                    var style = new ParsedStyle { BasedOnKey = basedOnKey };

                    foreach (var setter in elem.Elements(PresNs + "Setter"))
                    {
                        var prop = setter.Attribute("Property")?.Value;
                        var val = setter.Attribute("Value")?.Value;
                        if (!string.IsNullOrEmpty(prop) && val != null)
                        {
                            style.Setters[prop] = val;
                        }
                    }

                    dict.Styles[key] = style;
                }
                else if (elem.Name == PresNs + "SolidColorBrush")
                {
                    var colorAttr = elem.Attribute("Color")?.Value;
                    if (!string.IsNullOrEmpty(colorAttr))
                    {
                        dict.RawValues[key] = colorAttr;
                    }
                    else if (!string.IsNullOrWhiteSpace(elem.Value))
                    {
                        dict.RawValues[key] = elem.Value.Trim();
                    }
                }
                else if (elem.Name == PresNs + "Color")
                {
                    dict.RawValues[key] = elem.Value.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(elem.Value))
                {
                    dict.RawValues[key] = elem.Value.Trim();
                }
            }

            return dict;
        }

        public string GetString(string key) => RawValues.TryGetValue(key, out var val) ? val : null;

        public Color? TryResolveColor(string key) => new DictionaryStack(this).TryResolveColor(key);
    }

    private sealed class DictionaryStack
    {
        private readonly ParsedDictionary[] _layers;

        public DictionaryStack(params ParsedDictionary[] layers)
        {
            _layers = layers;
        }

        public Color? TryResolveColor(string key)
        {
            var current = key;
            for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(current); depth++)
            {
                var raw = LookupRawValue(current);
                if (raw == null)
                    return null;

                var refKey = ExtractResourceKey(raw);
                if (refKey != null)
                {
                    current = refKey;
                    continue;
                }

                try
                {
                    if (ColorConverter.ConvertFromString(raw) is Color parsed)
                    {
                        return parsed;
                    }
                }
                catch
                {
                    return null;
                }

                return null;
            }

            return null;
        }

        public Color? TryResolveStyleSetterColor(string styleKey, string property)
        {
            var raw = LookupStyleSetterValue(styleKey, property);
            if (raw == null)
                return null;

            var refKey = ExtractResourceKey(raw);
            if (refKey != null)
                return TryResolveColor(refKey);

            try
            {
                if (ColorConverter.ConvertFromString(raw) is Color parsed)
                    return parsed;
            }
            catch
            {
                return null;
            }

            return null;
        }

        private string LookupRawValue(string key)
        {
            for (var i = _layers.Length - 1; i >= 0; i--)
            {
                if (_layers[i].RawValues.TryGetValue(key, out var value))
                    return value;
            }

            return null;
        }

        private ParsedStyle LookupStyle(string key)
        {
            for (var i = _layers.Length - 1; i >= 0; i--)
            {
                if (_layers[i].Styles.TryGetValue(key, out var style))
                    return style;
            }

            return null;
        }

        private string LookupStyleSetterValue(string styleKey, string property)
        {
            var currentKey = styleKey;
            var skipCurrentLayer = false;

            for (var depth = 0; depth < 12 && !string.IsNullOrEmpty(currentKey); depth++)
            {
                var style = LookupStyle(currentKey);
                if (style == null)
                    return null;

                if (!skipCurrentLayer && style.Setters.TryGetValue(property, out var value))
                    return value;

                // Handle self-referencing BasedOn="{StaticResource ClockPanel}" in Win11Light/SlimLight
                if (string.Equals(style.BasedOnKey, currentKey, StringComparison.Ordinal))
                {
                    var found = false;
                    for (var i = _layers.Length - 1; i >= 0; i--)
                    {
                        if (_layers[i].Styles.TryGetValue(currentKey, out var layerStyle))
                        {
                            if (!found)
                            {
                                found = true;
                                continue;
                            }

                            if (layerStyle.Setters.TryGetValue(property, out var baseValue))
                                return baseValue;

                            currentKey = layerStyle.BasedOnKey;
                            skipCurrentLayer = false;
                            break;
                        }
                    }

                    if (!found)
                        return null;
                    continue;
                }

                currentKey = style.BasedOnKey;
                skipCurrentLayer = false;
            }

            return null;
        }
    }

    private static string ExtractResourceKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var resMatch = ResourceRefRegex().Match(raw.Trim());
        if (resMatch.Success)
            return resMatch.Groups[1].Value;

        var dynColorMatch = DynamicColorRefRegex().Match(raw.Trim());
        if (dynColorMatch.Success)
            return dynColorMatch.Groups[1].Value;

        return null;
    }
}
