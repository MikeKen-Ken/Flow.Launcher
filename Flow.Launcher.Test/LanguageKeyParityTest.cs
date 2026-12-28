using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.SettingPages.ViewModels;
using NUnit.Framework;

namespace Flow.Launcher.Test;

public class LanguageKeyParityTest
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static IEnumerable<string> LanguageFolderCases()
    {
        var repoRoot = FindRepoRoot();
        yield return Path.Combine("Flow.Launcher", "Languages");

        var pluginsRoot = Path.Combine(repoRoot, "Plugins");
        if (!Directory.Exists(pluginsRoot))
        {
            yield break;
        }

        foreach (var pluginDirectory in Directory.GetDirectories(pluginsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var languages = Path.Combine(pluginDirectory, "Languages");
            if (Directory.Exists(languages))
            {
                yield return Path.GetRelativePath(repoRoot, languages);
            }
        }
    }

    [Test]
    public void AvailableLanguages_IsStrictlyBilingualEnglishAndSimplifiedChinese()
    {
        var available = AvailableLanguages.GetAvailableLanguages();
        Assert.Multiple(() =>
        {
            Assert.That(available, Has.Count.EqualTo(2),
                $"Expected strictly 2 bilingual languages (en, zh-cn), got: {string.Join(", ", available.Select(l => l.LanguageCode))}");
            Assert.That(available.Select(l => l.LanguageCode), Is.EqualTo(new[] { "en", "zh-cn" }));
        });
    }

    [TestCaseSource(nameof(LanguageFolderCases))]
    public void LanguageFolder_ContainsOnlyEnglishAndSimplifiedChinese_WithZeroDiff(string relativeFolder)
    {
        var folder = Path.Combine(FindRepoRoot(), relativeFolder);
        var xamlFiles = Directory.GetFiles(folder, "*.xaml", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.That(xamlFiles, Is.EqualTo(new[] { "en.xaml", "zh-cn.xaml" }),
            $"{relativeFolder} must contain strictly en.xaml and zh-cn.xaml.");

        var englishKeys = ReadKeys(Path.Combine(folder, "en.xaml"));
        var chineseKeys = ReadKeys(Path.Combine(folder, "zh-cn.xaml"));

        var englishSet = englishKeys.ToHashSet(StringComparer.Ordinal);
        var chineseSet = chineseKeys.ToHashSet(StringComparer.Ordinal);

        var duplicateEn = englishKeys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var duplicateZh = chineseKeys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var missingInZh = englishKeys.Where(key => !chineseSet.Contains(key)).ToList();
        var extraInZh = chineseKeys.Where(key => !englishSet.Contains(key)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(duplicateEn, Is.Empty, $"{relativeFolder}\\en.xaml has duplicate keys: {string.Join(", ", duplicateEn)}");
            Assert.That(duplicateZh, Is.Empty, $"{relativeFolder}\\zh-cn.xaml has duplicate keys: {string.Join(", ", duplicateZh)}");
            Assert.That(missingInZh, Is.Empty,
                $"{relativeFolder}\\zh-cn.xaml is missing {missingInZh.Count} key(s) from en.xaml:{Environment.NewLine}  "
                + string.Join(Environment.NewLine + "  ", missingInZh));
            Assert.That(extraInZh, Is.Empty,
                $"{relativeFolder}\\zh-cn.xaml has {extraInZh.Count} extra key(s) not in en.xaml:{Environment.NewLine}  "
                + string.Join(Environment.NewLine + "  ", extraInZh));
        });
    }

    [Test]
    public void MainEnglishLanguageFile_HasZeroUnreferencedDeadKeys()
    {
        var repoRoot = FindRepoRoot();
        var enPath = Path.Combine(repoRoot, "Flow.Launcher", "Languages", "en.xaml");
        var englishKeys = ReadKeys(enPath);

        var searchRoots = new[]
        {
            Path.Combine(repoRoot, "Flow.Launcher"),
            Path.Combine(repoRoot, "Flow.Launcher.Core"),
            Path.Combine(repoRoot, "Flow.Launcher.Infrastructure"),
            Path.Combine(repoRoot, "Flow.Launcher.Plugin"),
            Path.Combine(repoRoot, "Plugins")
        };

        var sourceTexts = new List<string>();
        foreach (var root in searchRoots)
        {
            if (!Directory.Exists(root))
                continue;

            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    !file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var normalized = file.Replace('/', '\\');
                if (normalized.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Contains("\\Languages\\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                sourceTexts.Add(File.ReadAllText(file));
            }
        }

        var combinedSource = string.Join('\n', sourceTexts);
        var dynamicKeys = BuildDynamicEnumKeys();

        var deadKeys = englishKeys
            .Where(key => !dynamicKeys.Contains(key) && !combinedSource.Contains(key, StringComparison.Ordinal))
            .ToList();

        Assert.That(deadKeys, Is.Empty,
            $"Flow.Launcher/Languages/en.xaml contains {deadKeys.Count} unreferenced dead key(s):{Environment.NewLine}  "
            + string.Join(Environment.NewLine + "  ", deadKeys));
    }

    private static HashSet<string> BuildDynamicEnumKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);

        void AddEnumKeys<TEnum>(string prefix) where TEnum : struct, Enum
        {
            foreach (var name in Enum.GetNames<TEnum>())
            {
                keys.Add($"{prefix}{name}");
            }
        }

        AddEnumKeys<SearchWindowScreens>("SearchWindowScreen");
        AddEnumKeys<SearchWindowAligns>("SearchWindowAlign");
        AddEnumKeys<SearchPrecisionScore>("SearchPrecision");
        AddEnumKeys<LastQueryMode>("LastQuery");
        AddEnumKeys<DoublePinyinSchemas>("DoublePinyinSchemas");
        AddEnumKeys<DialogJumpWindowPositions>("DialogJumpWindowPosition");
        AddEnumKeys<DialogJumpResultBehaviours>("DialogJumpResultBehaviour");
        AddEnumKeys<DialogJumpFileResultBehaviours>("DialogJumpFileResultBehaviour");
        AddEnumKeys<PluginStoreSortMode>("PluginStoreSortMode");
        AddEnumKeys<DisplayMode>("DisplayMode");
        AddEnumKeys<ColorSchemes>("ColorScheme");
        AddEnumKeys<CodeHighlightThemes>("CodeHighlightTheme");
        AddEnumKeys<AnimationSpeeds>("AnimationSpeed");
        AddEnumKeys<BackdropTypes>("BackdropTypes");
        AddEnumKeys<LOGLEVEL>("LogLevel");

        return keys;
    }

    private static List<string> ReadKeys(string path)
    {
        Assert.That(File.Exists(path), Is.True, $"Language file not found: {path}");

        var document = XDocument.Load(path);
        Assert.That(document.Root, Is.Not.Null, $"Language file has no root element: {path}");
        return document.Root
            .Elements()
            .Select(element => (string)element.Attribute(XamlNamespace + "Key"))
            .Where(key => !string.IsNullOrEmpty(key))
            .ToList();
    }

    private static string FindRepoRoot()
    {
        // TestCaseSource runs during discovery, so fall back to the assembly location if TestDirectory is unavailable.
        var start = TestContext.CurrentContext?.TestDirectory;
        if (string.IsNullOrEmpty(start))
        {
            start = AppContext.BaseDirectory;
        }

        var directory = new DirectoryInfo(start);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Flow.Launcher.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate Flow.Launcher.sln above {start}");
    }
}
