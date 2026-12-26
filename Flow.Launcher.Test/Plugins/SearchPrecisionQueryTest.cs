using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using NUnit.Framework;

namespace Flow.Launcher.Test.Plugins;

public class SearchPrecisionQueryTest
{
    [Test]
    public void Parse_RemovesControlsButKeepsProviderFilters()
    {
        var query = SearchPrecisionQuery.Parse("edge ext:exe match:exact case:");

        Assert.That(query.ProviderSearch, Is.EqualTo("edge ext:exe"));
        Assert.That(query.MatchText, Is.EqualTo("edge"));
        Assert.That(query.Mode, Is.EqualTo(NameMatchMode.Exact));
        Assert.That(query.CaseSensitive, Is.True);
        Assert.That(query.Extensions, Is.EqualTo(new[] { "exe" }));
    }

    [Test]
    public void Parse_UsesOnlyRecursivePathSearchBodyForName()
    {
        var query = SearchPrecisionQuery.Parse(@"C:\Program Files\>edge ext:exe exact:");

        Assert.That(query.ProviderSearch, Is.EqualTo(@"C:\Program Files\>edge ext:exe"));
        Assert.That(query.MatchText, Is.EqualTo("edge"));
    }

    [Test]
    public void Parse_DoesNotSplitNameOnComparisonOperator()
    {
        var query = SearchPrecisionQuery.Parse("report size:>1mb match:exact");

        Assert.That(query.MatchText, Is.EqualTo("report"));
        Assert.That(query.WindowsIndexSearch, Is.EqualTo("report"));
    }

    [Test]
    public void Parse_SplitsOnScopeEvenWhenBodyHasComparison()
    {
        var query = SearchPrecisionQuery.Parse(@"C:\Docs\>report size:>1mb exact:");

        Assert.That(query.MatchText, Is.EqualTo("report"));
    }

    [Test]
    public void Parse_KeepsContentFilterForProviderButNotForNameMatching()
    {
        var query = SearchPrecisionQuery.Parse("report ext:pdf content:\"季度 报价\" match:exact");

        Assert.That(query.ProviderSearch, Is.EqualTo("report ext:pdf content:\"季度 报价\""));
        Assert.That(query.MatchText, Is.EqualTo("report"));
        Assert.That(query.WindowsIndexSearch, Is.EqualTo("report"));
    }

    [TestCase(@"C:\Program Files\Microsoft\Edge.exe", true)]
    [TestCase(@"C:\Program Files\Microsoft\msedge.exe", false)]
    [TestCase(@"C:\Program Files\Microsoft\edge-helper.exe", false)]
    public void Exact_WithExtensionFilter_MatchesFullComposedName(string path, bool expected)
    {
        var query = SearchPrecisionQuery.Parse("edge ext:exe match:exact");
        var result = new SearchResult { FullPath = path, Type = ResultType.File };

        Assert.That(SearchPrecisionMatcher.IsMatch(result, query), Is.EqualTo(expected));
    }

    [TestCase(@"C:\Apps\Edge.exe", true)]
    [TestCase(@"C:\Apps\edge.exe", false)]
    [TestCase(@"C:\Apps\Edge.EXE", false)]
    public void CaseSensitive_AppliesToTheNameTerm(string path, bool expected)
    {
        var query = SearchPrecisionQuery.Parse("Edge ext:exe case:");
        var result = new SearchResult { FullPath = path, Type = ResultType.File };

        Assert.That(SearchPrecisionMatcher.IsMatch(result, query), Is.EqualTo(expected));
    }

    [TestCase(@"C:\Apps\Studio-Visual.exe", true)]
    [TestCase(@"C:\Apps\studio-Visual.exe", false)]
    public void CaseSensitive_PreservesNormalAndTermSemantics(string path, bool expected)
    {
        var query = SearchPrecisionQuery.Parse("Visual Studio ext:exe case:");
        var result = new SearchResult { FullPath = path, Type = ResultType.File };

        Assert.That(SearchPrecisionMatcher.IsMatch(result, query), Is.EqualTo(expected));
    }

    [TestCase("prefix", @"C:\Apps\edge-helper.exe", true)]
    [TestCase("prefix", @"C:\Apps\my-edge.exe", false)]
    [TestCase("suffix", @"C:\Apps\my-edge.exe", true)]
    [TestCase("word", @"C:\Apps\new-edge-tool.exe", true)]
    [TestCase("word", @"C:\Apps\knowledge.exe", false)]
    public void NameModes_FilterTheFilenameStem(string mode, string path, bool expected)
    {
        var query = SearchPrecisionQuery.Parse($"edge ext:exe match:{mode}");
        var result = new SearchResult { FullPath = path, Type = ResultType.File };

        Assert.That(SearchPrecisionMatcher.IsMatch(result, query), Is.EqualTo(expected));
    }

    [Test]
    public void Parse_ExtractsWindowsIndexSearchAndTypeFlags()
    {
        var fileQuery = SearchPrecisionQuery.Parse("report file: ext:pdf dm:today");
        Assert.That(fileQuery.WindowsIndexSearch, Is.EqualTo("report"));
        Assert.That(fileQuery.RequestedFilesOnly, Is.True);
        Assert.That(fileQuery.RequestedFoldersOnly, Is.False);

        var folderQuery = SearchPrecisionQuery.Parse("projects folder:");
        Assert.That(folderQuery.WindowsIndexSearch, Is.EqualTo("projects"));
        Assert.That(folderQuery.RequestedFilesOnly, Is.False);
        Assert.That(folderQuery.RequestedFoldersOnly, Is.True);
    }

    [Test]
    public void IsMatch_WhenEnforcingTypeAndExtensions_FiltersFileFolderAndExtension()
    {
        var query = SearchPrecisionQuery.Parse("report ext:pdf");

        Assert.That(
            SearchPrecisionMatcher.IsMatch(
                new SearchResult { FullPath = @"C:\Docs\report.pdf", Type = ResultType.File },
                query,
                enforceTypeAndExtensions: true),
            Is.True);
        Assert.That(
            SearchPrecisionMatcher.IsMatch(
                new SearchResult { FullPath = @"C:\Docs\report.txt", Type = ResultType.File },
                query,
                enforceTypeAndExtensions: true),
            Is.False);
        Assert.That(
            SearchPrecisionMatcher.IsMatch(
                new SearchResult { FullPath = @"C:\Docs\report.pdf", Type = ResultType.Folder },
                query,
                enforceTypeAndExtensions: true),
            Is.False);
    }

    [Test]
    public void Parse_NonRecursivePathWithFilterChip_ExtractsFilenameAndStructuredFlags()
    {
        var query = SearchPrecisionQuery.Parse(@"C:\Docs\report ext:pdf exact:");

        Assert.That(query.MatchText, Is.EqualTo("report"));
        Assert.That(query.WindowsIndexSearch, Is.EqualTo("report"));
        Assert.That(query.Extensions, Is.EqualTo(new[] { "pdf" }));
        Assert.That(query.HasStructuredFilters, Is.True);
        Assert.That(query.Mode, Is.EqualTo(NameMatchMode.Exact));
    }

    [Test]
    public void Parse_FilterOnlyQuery_HasEmptyWindowsIndexSearchAndStructuredFlag()
    {
        var query = SearchPrecisionQuery.Parse("ext:pdf");

        Assert.That(query.MatchText, Is.Empty);
        Assert.That(query.WindowsIndexSearch, Is.Empty);
        Assert.That(query.Extensions, Is.EqualTo(new[] { "pdf" }));
        Assert.That(query.HasStructuredFilters, Is.True);
        Assert.That(query.RequestedFilesOnly, Is.True);
    }

    [TestCase("edge ext:exe match:exact", true, "wfn:\"edge.exe\" ext:exe")]
    [TestCase("edge.exe ext:exe match:exact", true, "wfn:\"edge.exe\" ext:exe")]
    [TestCase("edge ext:exe;com match:exact", true, "<wfn:\"edge.exe\"|wfn:\"edge.com\"> ext:exe;com")]
    [TestCase("report ext:pdf match:prefix", true, "startwith:\"report\" ext:pdf")]
    [TestCase("report size:>1mb match:suffix", true, "endwith:\"report\" size:>1mb")]
    [TestCase("report ext:pdf;docx match:suffix", true, "<endwith:\"report.pdf\"|endwith:\"report.docx\"> ext:pdf;docx")]
    [TestCase("\"my report\" match:exact", true, "wfn:\"my report\"")]
    [TestCase("edge match:word", false, "edge")]
    [TestCase("@^edge.* match:exact", false, "@^edge.*")]
    [TestCase("edge* match:prefix", false, "edge*")]
    [TestCase("report !temp match:exact", false, "report !temp")]
    [TestCase("report !ext:tmp match:prefix", false, "report !ext:tmp")]
    [TestCase("foo | bar match:exact", false, "foo | bar")]
    [TestCase("parent:C:\\Docs report match:exact", false, "parent:C:\\Docs report")]
    [TestCase("C:\\Docs\\report match:exact", false, "C:\\Docs\\report")]
    public void BuildEverythingSearch_PushesDownCompatibleModesOnly(string input, bool expectedPushedDown, string expectedSearch)
    {
        var query = SearchPrecisionQuery.Parse(input);
        var built = query.BuildEverythingSearch(out var pushedDown);

        Assert.Multiple(() =>
        {
            Assert.That(pushedDown, Is.EqualTo(expectedPushedDown));
            Assert.That(built, Is.EqualTo(expectedSearch));
        });
    }

    [Test]
    public void BuildEverythingSearch_PrefixWithFullPathSearchEnabled_FallsBackWithoutPushdown()
    {
        var query = SearchPrecisionQuery.Parse("report ext:pdf match:prefix");
        var built = query.BuildEverythingSearch(out var pushedDown, isFullPathSearch: true);

        Assert.Multiple(() =>
        {
            Assert.That(pushedDown, Is.False);
            Assert.That(built, Is.EqualTo("report ext:pdf"));
        });
    }
}
