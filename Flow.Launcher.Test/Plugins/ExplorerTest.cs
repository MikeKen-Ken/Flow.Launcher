using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Explorer;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.DirectoryInfo;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using Flow.Launcher.Plugin.Explorer.Search.WindowsIndex;
using Flow.Launcher.Plugin.SharedCommands;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using static Flow.Launcher.Plugin.Explorer.Search.SearchManager;

namespace Flow.Launcher.Test.Plugins
{
    /// <summary>
    /// These tests require the use of CSearchManager class from Microsoft.Search.Interop.
    /// Windows Search service needs to be running to complete the tests
    /// </summary>
    [TestFixture]
    public class ExplorerTest
    {
        private bool PreviousLocationExistsReturnsTrue(string dummyString) => true;

        private bool PreviousLocationNotExistReturnsFalse(string dummyString) => false;

        [SupportedOSPlatform("windows7.0")]
        [TestCase("C:\\SomeFolder\\", "directory='file:C:\\SomeFolder\\'")]
        public void GivenWindowsIndexSearch_WhenProvidedFolderPath_ThenQueryWhereRestrictionsShouldUseDirectoryString(string path, string expectedString)
        {
            // When
            var folderPath = path;
            var result = QueryConstructor.TopLevelDirectoryConstraint(folderPath);

            // Then
            ClassicAssert.IsTrue(result == expectedString,
                $"Expected QueryWhereRestrictions string: {expectedString}{Environment.NewLine} " +
                $"Actual: {result}{Environment.NewLine}");
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase("C:\\", $"SELECT TOP 100 System.FileName, System.ItemUrl, System.ItemType FROM SystemIndex WHERE directory='file:C:\\' ORDER BY {QueryConstructor.OrderIdentifier}")]
        [TestCase("C:\\SomeFolder\\", $"SELECT TOP 100 System.FileName, System.ItemUrl, System.ItemType FROM SystemIndex WHERE directory='file:C:\\SomeFolder\\' ORDER BY {QueryConstructor.OrderIdentifier}")]
        public void GivenWindowsIndexSearch_WhenSearchTypeIsTopLevelDirectorySearch_ThenQueryShouldUseExpectedString(string folderPath, string expectedString)
        {
            // Given
            var queryConstructor = new QueryConstructor(new Settings());

            //When            
            var queryString = queryConstructor.Directory(folderPath);

            // Then
            ClassicAssert.IsTrue(queryString.Replace("  ", " ") == expectedString.Replace("  ", " "),
                $"Expected string: {expectedString}{Environment.NewLine} " +
                $"Actual string was: {queryString}{Environment.NewLine}");
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase("C:\\SomeFolder", "flow.launcher.sln", "SELECT TOP 100 System.FileName, System.ItemUrl, System.ItemType" +
                                                         " FROM SystemIndex WHERE directory='file:C:\\SomeFolder'" +
                                                         " AND (System.FileName LIKE 'flow.launcher.sln%' OR CONTAINS(System.FileName,'\"flow.launcher.sln*\"'))" +
                                                         $" ORDER BY {QueryConstructor.OrderIdentifier}")]
        public void GivenWindowsIndexSearchTopLevelDirectory_WhenSearchingForSpecificItem_ThenQueryShouldUseExpectedString(
            string folderPath, string userSearchString, string expectedString)
        {
            // Given
            var queryConstructor = new QueryConstructor(new Settings());

            //When            
            var queryString = queryConstructor.Directory(folderPath, userSearchString);

            // Then
            ClassicAssert.AreEqual(expectedString, queryString);
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase("scope='file:'")]
        public void GivenWindowsIndexSearch_WhenSearchAllFoldersAndFiles_ThenQueryWhereRestrictionsShouldUseScopeString(string expectedString)
        {
            //When
            const string resultString = QueryConstructor.RestrictionsForAllFilesAndFoldersSearch;

            // Then
            ClassicAssert.AreEqual(expectedString, resultString);
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase("flow.launcher.sln", "SELECT TOP 100 \"System.FileName\", \"System.ItemUrl\", \"System.ItemType\" " +
                                       "FROM \"SystemIndex\" WHERE (System.FileName LIKE 'flow.launcher.sln%' " +
                                       $"OR CONTAINS(System.FileName,'\"flow.launcher.sln*\"',1033)) AND scope='file:' ORDER BY {QueryConstructor.OrderIdentifier}")]
        [TestCase("", $"SELECT TOP 100 \"System.FileName\", \"System.ItemUrl\", \"System.ItemType\" FROM \"SystemIndex\" WHERE WorkId IS NOT NULL AND scope='file:' ORDER BY {QueryConstructor.OrderIdentifier}")]
        public void GivenWindowsIndexSearch_WhenSearchAllFoldersAndFiles_ThenQueryShouldUseExpectedString(
            string userSearchString, string expectedString)
        {
            // Given
            var queryConstructor = new QueryConstructor(new Settings());
            var baseQuery = queryConstructor.CreateBaseQuery();

            // The system running this test could have a different content locale than the hard-coded 1033 LCID en-US.
            var queryContentLocale = baseQuery.QueryContentLocale;
            expectedString = expectedString.Replace("1033", queryContentLocale.ToString(CultureInfo.InvariantCulture));

            // When
            var resultString = queryConstructor.FilesAndFolders(userSearchString);

            // Then
            ClassicAssert.AreEqual(expectedString, resultString);
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase(@"some words", @"FREETEXT('some words')")]
        public void GivenWindowsIndexSearch_WhenQueryWhereRestrictionsIsForFileContentSearch_ThenShouldReturnFreeTextString(
            string querySearchString, string expectedString)
        {
            // Given
            _ = new QueryConstructor(new Settings());

            //When
            var resultString = QueryConstructor.RestrictionsForFileContentSearch(querySearchString);

            // Then
            ClassicAssert.IsTrue(resultString == expectedString,
                $"Expected QueryWhereRestrictions string: {expectedString}{Environment.NewLine} " +
                $"Actual string was: {resultString}{Environment.NewLine}");
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase("some words", "SELECT TOP 100 System.FileName, System.ItemUrl, System.ItemType " +
                                $"FROM SystemIndex WHERE FREETEXT('some words') AND scope='file:' ORDER BY {QueryConstructor.OrderIdentifier}")]
        public void GivenWindowsIndexSearch_WhenSearchForFileContent_ThenQueryShouldUseExpectedString(
            string userSearchString, string expectedString)
        {
            // Given
            var queryConstructor = new QueryConstructor(new Settings());

            //When
            var resultString = queryConstructor.FileContent(userSearchString);

            // Then
            ClassicAssert.IsTrue(resultString == expectedString,
                $"Expected query string: {expectedString}{Environment.NewLine} " +
                $"Actual string was: {resultString}{Environment.NewLine}");
        }

        public static void GivenQuery_WhenActionKeywordForFileContentSearchExists_ThenFileContentSearchRequiredShouldReturnTrue()
        {
            // Given
            var query = new Query
            {
                ActionKeyword = "doc:", Search = "search term"
            };

            var searchManager = new SearchManager(new Settings(), new PluginInitContext());

            // When
            var result = searchManager.IsFileContentSearch(query.ActionKeyword);

            // Then
            ClassicAssert.IsTrue(result,
                $"Expected True for file content search. {Environment.NewLine} " +
                $"Actual result was: {result}{Environment.NewLine}");
        }

        [TestCase(@"c:\\", false)]
        [TestCase(@"i:\", true)]
        [TestCase(@"\c:\", false)]
        [TestCase(@"cc:\", false)]
        [TestCase(@"\\\SomeNetworkLocation\", false)]
        [TestCase(@"\\SomeNetworkLocation\", true)]
        [TestCase("RandomFile", false)]
        [TestCase(@"c:\>*", true)]
        [TestCase(@"c:\>", true)]
        [TestCase(@"c:\SomeLocation\SomeOtherLocation\>", true)]
        [TestCase(@"c:\SomeLocation\SomeOtherLocation", true)]
        [TestCase(@"c:\SomeLocation\SomeOtherLocation\SomeFile.exe", true)]
        [TestCase(@"\\SomeNetworkLocation\SomeFile.exe", true)]

        public void WhenGivenQuerySearchString_ThenShouldIndicateIfIsLocationPathString(string querySearchString, bool expectedResult)
        {
            // When, Given
            var result = FilesFolders.IsLocationPathString(querySearchString);

            //Then
            ClassicAssert.IsTrue(result == expectedResult,
                $"Expected query search string check result is: {expectedResult} {Environment.NewLine} " +
                $"Actual check result is {result} {Environment.NewLine}");

        }

        [TestCase(@"C:\SomeFolder\SomeApp", true, @"C:\SomeFolder\")]
        [TestCase(@"C:\SomeFolder\SomeApp\SomeFile", true, @"C:\SomeFolder\SomeApp\")]
        [TestCase(@"C:\NonExistentFolder\SomeApp", false, "")]
        public void GivenAPartialPath_WhenPreviousLevelDirectoryExists_ThenShouldReturnThePreviousDirectoryPathString(
            string path, bool previousDirectoryExists, string expectedString)
        {
            // When
            Func<string, bool> previousLocationExists = null;
            if (previousDirectoryExists)
            {
                previousLocationExists = PreviousLocationExistsReturnsTrue;
            }
            else
            {
                previousLocationExists = PreviousLocationNotExistReturnsFalse;
            }

            // Given
            var previousDirectoryPath = FilesFolders.GetPreviousExistingDirectory(previousLocationExists, path);

            //Then
            ClassicAssert.IsTrue(previousDirectoryPath == expectedString,
                $"Expected path string: {expectedString} {Environment.NewLine} " +
                $"Actual path string is {previousDirectoryPath} {Environment.NewLine}");
        }

        [TestCase(@"C:\NonExistentFolder\SomeApp", @"C:\NonExistentFolder\")]
        [TestCase(@"C:\NonExistentFolder\SomeApp\", @"C:\NonExistentFolder\SomeApp\")]
        public void WhenGivenAPath_ThenShouldReturnThePreviousDirectoryPathIfIncompleteOrOriginalString(
            string path, string expectedString)
        {
            var returnedPath = FilesFolders.ReturnPreviousDirectoryIfIncompleteString(path);

            //Then
            ClassicAssert.IsTrue(returnedPath == expectedString,
                $"Expected path string: {expectedString} {Environment.NewLine} " +
                $"Actual path string is {returnedPath} {Environment.NewLine}");
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase("c:\\SomeFolder", "scope='file:c:\\SomeFolder'")]
        [TestCase("c:\\OtherFolder", "scope='file:c:\\OtherFolder'")]
        public void GivenFilePath_WhenSearchPatternHotKeyIsSearchAll_ThenQueryWhereRestrictionsShouldUseScopeString(string path, string expectedString)
        {
            //When
            var resultString = QueryConstructor.RecursiveDirectoryConstraint(path);

            // Then
            ClassicAssert.AreEqual(expectedString, resultString);
        }

        [SupportedOSPlatform("windows7.0")]
        [TestCase("c:\\somefolder\\>somefile", "*somefile*")]
        [TestCase("c:\\somefolder\\somefile", "somefile*")]
        [TestCase("c:\\somefolder\\", "*")]
        public void GivenDirectoryInfoSearch_WhenSearchPatternHotKeyIsSearchAll_ThenSearchCriteriaShouldUseCriteriaString(string path, string expectedString)
        {

            //When
            var resultString = DirectoryInfoSearch.ConstructSearchCriteria(path);

            // Then
            ClassicAssert.AreEqual(expectedString, resultString);
        }

        [TestCase("c:\\somefolder\\someotherfolder", ResultType.Folder, "irrelevant", false, true, "c:\\somefolder\\someotherfolder\\")]
        [TestCase("c:\\somefolder\\someotherfolder\\", ResultType.Folder, "irrelevant", true, true, "c:\\somefolder\\someotherfolder\\")]
        [TestCase("c:\\somefolder\\someotherfolder", ResultType.Folder, "irrelevant", true, false, "p c:\\somefolder\\someotherfolder\\")]
        [TestCase("c:\\somefolder\\someotherfolder\\", ResultType.Folder, "irrelevant", false, false, "c:\\somefolder\\someotherfolder\\")]
        [TestCase("c:\\somefolder\\someotherfolder", ResultType.Folder, "p", true, false, "p c:\\somefolder\\someotherfolder\\")]
        [TestCase("c:\\somefolder\\someotherfolder", ResultType.Folder, "", true, true, "c:\\somefolder\\someotherfolder\\")]
        public void GivenFolderResult_WhenGetPath_ThenPathShouldBeExpectedString(
            string path, 
            ResultType type, 
            string actionKeyword,
            bool pathSearchKeywordEnabled, 
            bool searchActionKeywordEnabled,
            string expectedResult)
        {
            // Given
            var settings = new Settings() 
            {
                PathSearchKeywordEnabled = pathSearchKeywordEnabled,
                PathSearchActionKeyword = "p",
                SearchActionKeywordEnabled = searchActionKeywordEnabled,
                SearchActionKeyword = Query.GlobalPluginWildcardSign
            };
            ResultManager.Init(new PluginInitContext(), settings);
            
            // When
            var result = ResultManager.GetPathWithActionKeyword(path, type, actionKeyword);

            // Then
            ClassicAssert.AreEqual(result, expectedResult);
        }

        [TestCase("c:\\somefolder\\somefile", ResultType.File, "irrelevant", false, true, "e c:\\somefolder\\somefile")]
        [TestCase("c:\\somefolder\\somefile", ResultType.File, "p", true, false, "p c:\\somefolder\\somefile")]
        [TestCase("c:\\somefolder\\somefile", ResultType.File, "e", true, true, "e c:\\somefolder\\somefile")]
        [TestCase("c:\\somefolder\\somefile", ResultType.File, "irrelevant", false, false, "e c:\\somefolder\\somefile")]
        public void GivenFileResult_WhenGetPath_ThenPathShouldBeExpectedString(
            string path,
            ResultType type,
            string actionKeyword,
            bool pathSearchKeywordEnabled,
            bool searchActionKeywordEnabled,
            string expectedResult)
        {
            // Given
            var settings = new Settings()
            {
                PathSearchKeywordEnabled = pathSearchKeywordEnabled,
                PathSearchActionKeyword = "p",
                SearchActionKeywordEnabled = searchActionKeywordEnabled,
                SearchActionKeyword = "e"
            };
            ResultManager.Init(new PluginInitContext(), settings);

            // When
            var result = ResultManager.GetPathWithActionKeyword(path, type, actionKeyword);

            // Then
            ClassicAssert.AreEqual(result, expectedResult);
        }

        [TestCase("somefolder", "c:\\somefolder\\", ResultType.Folder, "q", false, false, "q somefolder")]
        [TestCase("somefolder", "c:\\somefolder\\", ResultType.Folder, "i", true, false, "p c:\\somefolder\\")]
        [TestCase("somefolder", "c:\\somefolder\\", ResultType.Folder, "irrelevant", true, true, "c:\\somefolder\\")]
        public void GivenQueryWithFolderTypeResult_WhenGetAutoComplete_ThenResultShouldBeExpectedString(
            string title,
            string path,
            ResultType resultType,
            string actionKeyword,
            bool pathSearchKeywordEnabled,
            bool searchActionKeywordEnabled,
            string expectedResult)
        {
            // Given
            var query = new Query() { ActionKeyword = actionKeyword };
            var settings = new Settings()
            {
                PathSearchKeywordEnabled = pathSearchKeywordEnabled,
                PathSearchActionKeyword = "p",
                SearchActionKeywordEnabled = searchActionKeywordEnabled,
                SearchActionKeyword = Query.GlobalPluginWildcardSign,
                QuickAccessActionKeyword = "q",
                IndexSearchActionKeyword = "i"
            };
            ResultManager.Init(new PluginInitContext(), settings);

            // When
            var result = ResultManager.GetAutoCompleteText(title, query, path, resultType);

            // Then
            ClassicAssert.AreEqual(result, expectedResult);
        }

        [TestCase("somefile", "c:\\somefolder\\somefile", ResultType.File, "q", false, false, "q somefile")]
        [TestCase("somefile", "c:\\somefolder\\somefile", ResultType.File, "i", true, false, "p c:\\somefolder\\somefile")]
        [TestCase("somefile", "c:\\somefolder\\somefile", ResultType.File, "irrelevant", true, true, "c:\\somefolder\\somefile")]
        public void GivenQueryWithFileTypeResult_WhenGetAutoComplete_ThenResultShouldBeExpectedString(
            string title,
            string path,
            ResultType resultType,
            string actionKeyword,
            bool pathSearchKeywordEnabled,
            bool searchActionKeywordEnabled,
            string expectedResult)
        {
            // Given
            var query = new Query() { ActionKeyword = actionKeyword };
            var settings = new Settings()
            {
                QuickAccessActionKeyword = "q",
                IndexSearchActionKeyword = "i",
                PathSearchActionKeyword = "p",
                PathSearchKeywordEnabled = pathSearchKeywordEnabled,
                SearchActionKeywordEnabled = searchActionKeywordEnabled,
                SearchActionKeyword = Query.GlobalPluginWildcardSign
            };
            ResultManager.Init(new PluginInitContext(), settings);

            // When
            var result = ResultManager.GetAutoCompleteText(title, query, path, resultType);

            // Then
            ClassicAssert.AreEqual(result, expectedResult);
        }

        [TestCase(@"c:\foo", @"c:\foo", true)]
        [TestCase(@"C:\Foo\", @"c:\foo\", true)]
        [TestCase(@"c:\foo", @"c:\foo\", false)]
        public void GivenTwoPaths_WhenCompared_ThenShouldBeExpectedSameOrDifferent(string path1, string path2, bool expectedResult)
        {
            // Given
            var comparator = PathEqualityComparator.Instance;
            var result1 = new Result
            {
                Title = Path.GetFileName(path1),
                SubTitle = path1
            };
            var result2 = new Result
            {
                Title = Path.GetFileName(path2),
                SubTitle = path2
            };

            // When, Then
            ClassicAssert.AreEqual(expectedResult, comparator.Equals(result1, result2));
        }

        [TestCase(@"c:\foo\", @"c:\foo\")]
        [TestCase(@"C:\Foo\", @"c:\foo\")]
        public void GivenTwoPaths_WhenComparedHasCode_ThenShouldBeSame(string path1, string path2)
        {
            // Given
            var comparator = PathEqualityComparator.Instance;
            var result1 = new Result
            {
                Title = Path.GetFileName(path1),
                SubTitle = path1
            };
            var result2 = new Result
            {
                Title = Path.GetFileName(path2),
                SubTitle = path2
            };

            var hash1 = comparator.GetHashCode(result1);
            var hash2 = comparator.GetHashCode(result2);

            // When, Then
            ClassicAssert.IsTrue(hash1 == hash2);
        }

        [TestCase(@"%appdata%", true)]
        [TestCase(@"%appdata%\123", true)]
        [TestCase(@"c:\foo %appdata%\", false)]
        [TestCase(@"c:\users\%USERNAME%\downloads", true)]
        [TestCase(@"c:\downloads", false)]
        [TestCase(@"%", false)]
        [TestCase(@"%%", false)]
        [TestCase(@"%bla%blabla%", false)]
        public void GivenPath_WhenHavingEnvironmentVariableOrNot_ThenShouldBeExpected(string path, bool expectedResult)
        {
            // When
            var result = EnvironmentVariables.HasEnvironmentVar(path);

            // Then
            ClassicAssert.AreEqual(result, expectedResult);
        }

        [Test]
        public void GivenNonHomeFolderPaths_WhenCheckedWithIsHomeFolderPath_ThenShouldReturnFalse()
        {
            // Given
            var nonHomeFolders = new[]
            {
                @"C:\SomeRandomFolder",
                @"C:\Windows\System32",
                @"C:\Program Files",
            };

            // When, Then
            foreach (var folder in nonHomeFolders)
            {
                ClassicAssert.IsFalse(ResultManager.IsHomeFolderPath(folder),
                    $"Expected '{folder}' to NOT be recognized as a home folder");
            }
        }

        [Test]
        public void GivenPathsInsideHomeDirectories_WhenCheckedWithIsHomeFolderPath_ThenShouldReturnTrue()
{
            var desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            
            if (string.IsNullOrEmpty(desktopPath))
            {
                Assert.Ignore("Desktop special folder path is unavailable in this environment.");
            }

            var homeFolderVariants = new[]
            {
                Path.Combine(desktopPath, "dummy_desktop_file"),
                Path.Combine(desktopPath, "dummy_desktop_folder") + "\\\\",
                desktopPath + "\\\\dummy_desktop_folder\\\\",
                Path.Combine(desktopPath, "dummy_desktop_folder", "dummy_desktop_file"),
            };

            foreach (var path in homeFolderVariants)
            {
                ClassicAssert.IsTrue(ResultManager.IsHomeFolderPath(path),
                    $"Expected '{path}' to be recognized as inside a home folder");
            }
        }

        [SupportedOSPlatform("windows7.0")]
        [Test]
        public void GivenWindowsIndexDirectorySearch_WhenFilterChipOnly_ThenPushesItemTypeWithoutFileNameLike()
        {
            var queryConstructor = new QueryConstructor(new Settings());
            var precisionQuery = SearchPrecisionQuery.Parse(@"C:\Docs\>ext:pdf");

            var sql = queryConstructor.Directory(@"C:\Docs", precisionQuery, recursive: true);

            Assert.That(sql, Does.Contain("scope='file:C:\\Docs'"));
            Assert.That(sql, Does.Contain("AND (System.ItemType = '.pdf')"));
            Assert.That(sql, Does.Not.Contain("ext:pdf"));
            Assert.That(sql, Does.Not.Contain("System.FileName LIKE"));
        }

        [SupportedOSPlatform("windows7.0")]
        [Test]
        public void GivenWindowsIndexDirectorySearch_WhenFolderChipAndMultiTerms_ThenSplitsTermsAndFiltersDirectory()
        {
            var queryConstructor = new QueryConstructor(new Settings());
            var precisionQuery = SearchPrecisionQuery.Parse(@"C:\Docs\>alpha beta folder: match:exact");

            var sql = queryConstructor.Directory(@"C:\Docs", precisionQuery, recursive: true);

            Assert.That(sql, Does.Contain("SELECT TOP 800 "));
            Assert.That(sql, Does.Contain("AND (System.FileName LIKE 'alpha%' OR CONTAINS(System.FileName,'\"alpha*\"'))"));
            Assert.That(sql, Does.Contain("AND (System.FileName LIKE 'beta%' OR CONTAINS(System.FileName,'\"beta*\"'))"));
            Assert.That(sql, Does.Contain("AND System.ItemType = 'Directory'"));
            Assert.That(sql, Does.Not.Contain("folder:"));
        }

        [SupportedOSPlatform("windows7.0")]
        [Test]
        public void GivenWindowsIndexGlobalSearch_WhenFilterChipOnly_ThenUsesWildcardAndItemTypeConstraint()
        {
            var queryConstructor = new QueryConstructor(new Settings());
            var precisionQuery = SearchPrecisionQuery.Parse("ext:pdf;docx");

            var sql = queryConstructor.FilesAndFolders(precisionQuery);

            Assert.That(sql, Does.Contain("WorkId IS NOT NULL"));
            Assert.That(sql, Does.Contain("AND scope='file:'"));
            Assert.That(sql, Does.Contain("AND (System.ItemType = '.pdf' OR System.ItemType = '.docx')"));
            Assert.That(sql, Does.Not.Contain("ext:pdf"));
        }

        [SupportedOSPlatform("windows7.0")]
        [Test]
        public void GivenWindowsIndexDirectorySearch_WhenQuotedPhraseWithExtension_ThenPreservesPhraseWithoutSplitting()
        {
            var queryConstructor = new QueryConstructor(new Settings());
            var precisionQuery = SearchPrecisionQuery.Parse(@"C:\Docs\>""my report"" ext:pdf");

            var sql = queryConstructor.Directory(@"C:\Docs", precisionQuery, recursive: true);

            Assert.That(sql, Does.Contain("System.FileName LIKE 'my report%'"));
            Assert.That(sql, Does.Contain("CONTAINS(System.FileName,'\"my report*\"')"));
            Assert.That(sql, Does.Contain("AND (System.ItemType = '.pdf')"));
            Assert.That(sql, Does.Not.Contain("LIKE '\"my%'"));
            Assert.That(sql, Does.Not.Contain("ext:pdf"));
        }

        [SupportedOSPlatform("windows7.0")]
        [Test]
        public void GivenWindowsIndexFileContentSearch_WhenFilterTokensPresent_ThenStripsFiltersFromFreetextAndPushesItemType()
        {
            var queryConstructor = new QueryConstructor(new Settings());
            var pdfQuery = SearchPrecisionQuery.Parse("budget ext:pdf");
            var folderQuery = SearchPrecisionQuery.Parse("budget folder:");

            var pdfSql = queryConstructor.FileContent(pdfQuery);
            var folderSql = queryConstructor.FileContent(folderQuery);

            Assert.Multiple(() =>
            {
                Assert.That(pdfSql, Does.Contain("FREETEXT('budget')"));
                Assert.That(pdfSql, Does.Contain("AND (System.ItemType = '.pdf')"));
                Assert.That(pdfSql, Does.Not.Contain("ext:pdf"));
                Assert.That(folderSql, Does.Contain("FREETEXT('budget')"));
                Assert.That(folderSql, Does.Contain("AND System.ItemType = 'Directory'"));
                Assert.That(folderSql, Does.Not.Contain("folder:"));
            });
        }

        [SupportedOSPlatform("windows7.0")]
        [Test]
        public void GivenWindowsIndexQueries_WhenExclusionsConfigured_ThenOversamplesTopCount()
        {
            var settingsWithExcludedExt = new Settings { ExcludedFileTypes = "tmp" };
            var settingsWithExcludedDir = new Settings();
            settingsWithExcludedDir.IndexSearchExcludedSubdirectoryPaths.Add(new Flow.Launcher.Plugin.Explorer.Search.QuickAccessLinks.AccessLink { Path = @"C:\Skip" });

            var query = SearchPrecisionQuery.Parse("report");
            var dirSql = new QueryConstructor(settingsWithExcludedExt).Directory(@"C:\Docs", query, recursive: true);
            var globalSql = new QueryConstructor(settingsWithExcludedDir).FilesAndFolders(query);
            var contentSql = new QueryConstructor(settingsWithExcludedExt).FileContent(query);

            // MaxResult > 1000 must not throw ArgumentException in Math.Clamp.
            var highLimitSettings = new Settings { MaxResult = 1500, ExcludedFileTypes = "tmp" };
            var highLimitSql = new QueryConstructor(highLimitSettings).FilesAndFolders(query);

            Assert.Multiple(() =>
            {
                Assert.That(dirSql, Does.Contain("SELECT TOP 100 "));
                Assert.That(globalSql, Does.Contain("SELECT TOP 800 "));
                Assert.That(contentSql, Does.Contain("SELECT TOP 800 "));
                Assert.That(highLimitSql, Does.Contain("SELECT TOP 1500 "));
            });
        }

        [Test]
        [Apartment(System.Threading.ApartmentState.STA)]
        public void PreviewPanel_HostedDescriptor_ReusesSingleHostAcrossResultsDefaultAndLegacyPanels()
        {
            var run = () =>
            {
                var previousContext = Flow.Launcher.Plugin.Explorer.Main.Context;
                var loadCalls = 0;
                var fakeImage = new System.Windows.Media.DrawingImage();
                fakeImage.Freeze();
                var api = new Moq.Mock<IPublicAPI>();
                api.Setup(a => a.GetTranslation(Moq.It.IsAny<string>())).Returns((string key) => key);
                api.Setup(a => a.FuzzySearch(Moq.It.IsAny<string>(), Moq.It.IsAny<string>()))
                    .Returns(new Flow.Launcher.Plugin.SharedModels.MatchResult(true, Flow.Launcher.Plugin.SharedModels.SearchPrecisionScore.Regular));
                api.Setup(a => a.LoadImageAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<bool>(), Moq.It.IsAny<bool>()))
                    .Returns((string _, bool _, bool _) =>
                    {
                        System.Threading.Interlocked.Increment(ref loadCalls);
                        return System.Threading.Tasks.ValueTask.FromResult<System.Windows.Media.ImageSource>(fakeImage);
                    });
                var context = new PluginInitContext { API = api.Object };
                Flow.Launcher.Plugin.Explorer.Main.Context = context;
                var settings = new Settings();
                ResultManager.Init(context, settings);
                Flow.Launcher.Plugin.Explorer.Views.PreviewPanel.ResetHostForTests();

                try
                {
                    var query = new Query { ActionKeyword = string.Empty, Search = "doc" };
                    var resultA = ResultManager.CreateFileResult(@"C:\Docs\alpha.txt", query);
                    var resultB = ResultManager.CreateFileResult(@"C:\Docs\beta.pdf", query);
                    var resultC = ResultManager.CreateFolderResult("gamma", @"C:\Docs\gamma", @"C:\Docs\gamma", query);
                    var defaultResult = new Result { Title = "plain-default" };
                    var legacyControl = new System.Windows.Controls.UserControl();
                    var legacyResult = new Result
                    {
                        Title = "legacy-custom",
                        PreviewPanel = new Lazy<System.Windows.Controls.UserControl>(() => legacyControl)
                    };

                    Assert.Multiple(() =>
                    {
                        Assert.That(resultA.PreviewPanel, Is.Null);
                        Assert.That(resultB.PreviewPanel, Is.Null);
                        Assert.That(resultC.PreviewPanel, Is.Null);
                        Assert.That(resultA.HostedPreview, Is.Not.Null);
                        Assert.That(resultB.HostedPreview, Is.Not.Null);
                        Assert.That(resultC.HostedPreview, Is.Not.Null);
                    });

                    var mainVm = (Flow.Launcher.ViewModel.MainViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Flow.Launcher.ViewModel.MainViewModel));
                    var appSettings = new Flow.Launcher.Infrastructure.UserSettings.Settings();
                    mainVm.ResultAreaColumn = 1; // ResultAreaColumnPreviewShown

                    mainVm.PreviewSelectedItem = new Flow.Launcher.ViewModel.ResultViewModel(resultA, appSettings);
                    var hostA = (Flow.Launcher.Plugin.Explorer.Views.PreviewPanel)mainVm.CustomizedPreviewControl;
                    Assert.That(hostA.FilePath, Is.EqualTo(@"C:\Docs\alpha.txt"));

                    mainVm.PreviewSelectedItem = new Flow.Launcher.ViewModel.ResultViewModel(resultB, appSettings);
                    var hostB = (Flow.Launcher.Plugin.Explorer.Views.PreviewPanel)mainVm.CustomizedPreviewControl;
                    Assert.That(hostB, Is.SameAs(hostA));
                    Assert.That(hostB.FilePath, Is.EqualTo(@"C:\Docs\beta.pdf"));

                    mainVm.PreviewSelectedItem = new Flow.Launcher.ViewModel.ResultViewModel(resultC, appSettings);
                    var hostC = (Flow.Launcher.Plugin.Explorer.Views.PreviewPanel)mainVm.CustomizedPreviewControl;
                    Assert.That(hostC, Is.SameAs(hostA));
                    Assert.That(hostC.FilePath, Is.EqualTo(@"C:\Docs\gamma"));

                    mainVm.PreviewSelectedItem = new Flow.Launcher.ViewModel.ResultViewModel(resultA, appSettings);
                    var hostBackToA = (Flow.Launcher.Plugin.Explorer.Views.PreviewPanel)mainVm.CustomizedPreviewControl;
                    Assert.That(hostBackToA, Is.SameAs(hostA));
                    Assert.That(hostBackToA.FilePath, Is.EqualTo(@"C:\Docs\alpha.txt"));
                    Assert.That(hostBackToA.FileName, Is.EqualTo("alpha.txt"));

                    // Wait for image load on A before switching away.
                    var deadline = Environment.TickCount64 + 2000;
                    while (hostBackToA.PreviewImage == null && Environment.TickCount64 < deadline)
                    {
                        hostBackToA.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.Background);
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.That(hostBackToA.PreviewImage, Is.SameAs(fakeImage));

                    // Switch to default preview -> unbinds host and clears PreviewImage.
                    mainVm.PreviewSelectedItem = new Flow.Launcher.ViewModel.ResultViewModel(defaultResult, appSettings);
                    Assert.Multiple(() =>
                    {
                        Assert.That(mainVm.CustomizedPreviewControl, Is.Null);
                        Assert.That(hostA.PreviewImage, Is.Null);
                    });

                    // Switch to legacy Lazy<UserControl> preview -> remains compatible.
                    mainVm.PreviewSelectedItem = new Flow.Launcher.ViewModel.ResultViewModel(legacyResult, appSettings);
                    Assert.That(mainVm.CustomizedPreviewControl, Is.SameAs(legacyControl));

                    // Reopen hosted preview on A -> reuses same host and reloads PreviewImage.
                    var loadsBeforeReopen = loadCalls;
                    mainVm.PreviewSelectedItem = new Flow.Launcher.ViewModel.ResultViewModel(resultA, appSettings);
                    var hostReopened = (Flow.Launcher.Plugin.Explorer.Views.PreviewPanel)mainVm.CustomizedPreviewControl;
                    deadline = Environment.TickCount64 + 2000;
                    while (hostReopened.PreviewImage == null && Environment.TickCount64 < deadline)
                    {
                        hostReopened.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.Background);
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.Multiple(() =>
                    {
                        Assert.That(hostReopened, Is.SameAs(hostA));
                        Assert.That(loadCalls, Is.GreaterThan(loadsBeforeReopen));
                        Assert.That(hostReopened.PreviewImage, Is.SameAs(fakeImage));
                    });

                    // Closing preview unbinds host and clears PreviewImage.
                    mainVm.ResultAreaColumn = 3; // ResultAreaColumnPreviewHidden
                    Assert.Multiple(() =>
                    {
                        Assert.That(mainVm.CustomizedPreviewControl, Is.Null);
                        Assert.That(hostA.PreviewImage, Is.Null);
                    });
                }
                finally
                {
                    Flow.Launcher.Plugin.Explorer.Views.PreviewPanel.ResetHostForTests();
                    Flow.Launcher.Plugin.Explorer.Main.Context = previousContext;
                }
            };

            if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            {
#pragma warning disable VSTHRD001
                dispatcher.Invoke(run);
#pragma warning restore VSTHRD001
            }
            else
            {
                run();
            }
        }

        [Test]
        public void ResultManager_DisplayMoreInformationInToolTip_EvaluatesLazilyOnResolve()
        {
            var previousContext = Flow.Launcher.Plugin.Explorer.Main.Context;
            var tempDir = Path.Combine(Path.GetTempPath(), $"fl-lazy-tt-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var tempFile = Path.Combine(tempDir, "sample.txt");
            File.WriteAllText(tempFile, "hello tooltip");

            var api = new Moq.Mock<IPublicAPI>();
            api.Setup(a => a.GetTranslation(Moq.It.IsAny<string>())).Returns((string key) => key);
            api.Setup(a => a.FuzzySearch(Moq.It.IsAny<string>(), Moq.It.IsAny<string>()))
                .Returns(new Flow.Launcher.Plugin.SharedModels.MatchResult(true, Flow.Launcher.Plugin.SharedModels.SearchPrecisionScore.Regular));
            var context = new PluginInitContext { API = api.Object };
            Flow.Launcher.Plugin.Explorer.Main.Context = context;
            ResultManager.Init(context, new Settings { DisplayMoreInformationInToolTip = true });
            ResultManager.ClearTooltipCache();

            try
            {
                var query = new Query { ActionKeyword = string.Empty, Search = "sample" };
                var fileResult = ResultManager.CreateFileResult(tempFile, query);
                var folderResult = ResultManager.CreateFolderResult("temp", tempDir, tempDir, query);

                Assert.Multiple(() =>
                {
                    Assert.That(fileResult.SubTitleToolTip, Is.EqualTo(tempFile));
                    Assert.That(fileResult.SubTitleToolTipProvider, Is.Not.Null);
                    Assert.That(folderResult.SubTitleToolTip, Is.EqualTo(tempDir));
                    Assert.That(folderResult.SubTitleToolTipProvider, Is.Not.Null);
                });

                var appSettings = new Flow.Launcher.Infrastructure.UserSettings.Settings();
                var fileVm = new Flow.Launcher.ViewModel.ResultViewModel(fileResult, appSettings);
                Assert.That(fileVm.ShowSubTitleToolTip, Is.EqualTo(tempFile));

                var changed = false;
                fileVm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(fileVm.ShowSubTitleToolTip))
                        changed = true;
                };

                fileVm.ResolveSubTitleToolTip();
                Assert.Multiple(() =>
                {
                    Assert.That(changed, Is.True);
                    Assert.That(fileVm.ShowSubTitleToolTip, Is.Not.EqualTo(tempFile));
                });

                // Provider exception must be caught safely and fall back to SubTitleToolTip.
                var throwingVm = new Flow.Launcher.ViewModel.ResultViewModel(new Result
                {
                    Title = "boom",
                    SubTitle = "sub",
                    SubTitleToolTip = "fallback-tip",
                    SubTitleToolTipProvider = () => throw new IOException("slow share failed")
                }, appSettings);
                Assert.DoesNotThrow(throwingVm.ResolveSubTitleToolTip);
                Assert.That(throwingVm.ShowSubTitleToolTip, Is.EqualTo("fallback-tip"));
            }
            finally
            {
                ResultManager.ClearTooltipCache();
                Flow.Launcher.Plugin.Explorer.Main.Context = previousContext;
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }
    }
}
