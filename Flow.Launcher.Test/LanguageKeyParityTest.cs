using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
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
            if (File.Exists(Path.Combine(languages, "en.xaml")) && File.Exists(Path.Combine(languages, "zh-cn.xaml")))
            {
                yield return Path.GetRelativePath(repoRoot, languages);
            }
        }
    }

    [TestCaseSource(nameof(LanguageFolderCases))]
    public void ZhCn_ContainsEveryKeyFromEnglish(string relativeFolder)
    {
        var folder = Path.Combine(FindRepoRoot(), relativeFolder);
        var englishKeys = ReadKeys(Path.Combine(folder, "en.xaml"));
        var chineseKeys = ReadKeys(Path.Combine(folder, "zh-cn.xaml")).ToHashSet(StringComparer.Ordinal);

        var missing = englishKeys.Where(key => !chineseKeys.Contains(key)).ToList();

        Assert.That(
            missing,
            Is.Empty,
            $"{relativeFolder}{Path.DirectorySeparatorChar}zh-cn.xaml is missing {missing.Count} key(s) from en.xaml:{Environment.NewLine}  "
            + string.Join(Environment.NewLine + "  ", missing));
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
