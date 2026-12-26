using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows.Documents;
using System.Windows.Input;
using Flow.Launcher.Converters;
using Flow.Launcher.Helper;
using Flow.Launcher.Infrastructure.UserSettings;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
public class HighlightAndImeTests
{
    [Test]
    public void BuildSegments_CoalescesAdjacentCharactersIntoMinimalRuns()
    {
        // "Flow.Launcher.exe" with indices 5,6,7,8 ("Laun") and 14,15,16 ("exe")
        const string text = "Flow.Launcher.exe";
        var segments = HighlightTextConverter.BuildSegments(text, [5, 6, 7, 8, 14, 15, 16, 6, -1, 999]);

        Assert.That(segments, Is.EqualTo(new[]
        {
            (0, 5, false),
            (5, 4, true),
            (9, 5, false),
            (14, 3, true)
        }));
    }

    [Test]
    public void BuildSegments_WhenIndicesAreOutOfRange_ReturnsSingleUnhighlightedSegment()
    {
        var segments = HighlightTextConverter.BuildSegments("report.pdf", [-5, 42]);

        Assert.That(segments, Is.EqualTo(new[] { (0, 10, false) }));
    }

    [Test]
    public void BuildSegments_LongTextOver256Chars_UsesSetPathAndCoalescesCorrectly()
    {
        var text = new string('a', 300);
        var indices = Enumerable.Range(100, 10).Concat(Enumerable.Range(280, 5)).ToArray();

        var segments = HighlightTextConverter.BuildSegments(text, indices);

        Assert.That(segments, Is.EqualTo(new[]
        {
            (0, 100, false),
            (100, 10, true),
            (110, 170, false),
            (280, 5, true),
            (285, 15, false)
        }));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Convert_ProducesCoalescedRunCountInsteadOfPerCharacterRuns()
    {
        var converter = new HighlightTextConverter();
        var text = @"C:\Users\Developer\Documents\QuarterlyReport2026.pdf";
        var indices = Enumerable.Range(29, 9).ToList(); // "Quarterly"

        var inline = converter.Convert([text, indices], typeof(Inline), null, System.Globalization.CultureInfo.InvariantCulture);

        Assert.That(inline, Is.InstanceOf<Span>());
        var span = (Span)inline;
        Assert.That(span.Inlines.Count, Is.EqualTo(3), "Expected 3 coalesced runs instead of 52 single-character runs.");
    }

    [Test]
    public void DefaultSettings_ForZhCn_EnablesPinyinByDefault()
    {
        var settings = new Settings();

        Assert.Multiple(() =>
        {
            Assert.That(settings.Language, Is.EqualTo("zh-cn"));
            Assert.That(settings.ShouldUsePinyin, Is.True);
        });
    }

    [Test]
    public void MainWindow_ShouldDeferQueryForIme_MatchesCompositionFlag()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MainWindow.ShouldDeferQueryForIme(true), Is.True);
            Assert.That(MainWindow.ShouldDeferQueryForIme(false), Is.False);
        });
    }

    [TestCase("zh-cn", true)]
    [TestCase("zh-tw", true)]
    [TestCase("en", false)]
    [TestCase("ja", false)]
    [TestCase("de", false)]
    public void Settings_ShouldUsePinyin_DefaultsByLanguage(string language, bool expected)
    {
        var settings = new Settings { Language = language };

        Assert.That(settings.ShouldUsePinyin, Is.EqualTo(expected));
    }

    [Test]
    public void Settings_ShouldUsePinyin_PreservesExplicitJsonOverridesInBothKeyOrders()
    {
        var enWithOverride = JsonSerializer.Deserialize<Settings>("{\"Language\":\"en\",\"ShouldUsePinyin\":true}");
        var zhWithOverride = JsonSerializer.Deserialize<Settings>("{\"Language\":\"zh-cn\",\"ShouldUsePinyin\":false}");
        var zhWithOverrideFirst = JsonSerializer.Deserialize<Settings>("{\"ShouldUsePinyin\":false,\"Language\":\"zh-cn\"}");
        var enDefault = JsonSerializer.Deserialize<Settings>("{\"Language\":\"en\"}");

        Assert.Multiple(() =>
        {
            Assert.That(enWithOverride.ShouldUsePinyin, Is.True);
            Assert.That(zhWithOverride.ShouldUsePinyin, Is.False);
            Assert.That(zhWithOverrideFirst.ShouldUsePinyin, Is.False);
            Assert.That(enDefault.ShouldUsePinyin, Is.False);
            Assert.That(Settings.IsChineseLanguage("system", "zh-CN"), Is.True);
            Assert.That(Settings.IsChineseLanguage("system", "en-US"), Is.False);
        });
    }

    [Test]
    public void ImeCompositionTracker_CommitFlow_QueriesOnceWithoutPrematurePinyinQuery()
    {
        var tracker = new ImeCompositionTracker();

        tracker.OnPreviewTextInputStart("n");
        tracker.OnPreviewTextInputUpdate("ni");
        var textChangedDuringComp = tracker.OnTextChanged();
        tracker.OnPreviewTextInput();
        var textChangedOnCommit = tracker.OnTextChanged();
        var textInputNeedsSyncAfterChanged = tracker.OnTextInput("你", "你");

        Assert.Multiple(() =>
        {
            Assert.That(textChangedDuringComp, Is.False);
            Assert.That(textChangedOnCommit, Is.True);
            Assert.That(textInputNeedsSyncAfterChanged, Is.False);
            Assert.That(tracker.IsComposing, Is.False);
        });
    }

    [Test]
    public void ImeCompositionTracker_RawAsciiCommitWithoutTextChanged_SyncsOnTextInput()
    {
        var tracker = new ImeCompositionTracker();

        tracker.OnPreviewTextInputStart("n");
        tracker.OnPreviewTextInputUpdate("ni");
        tracker.OnPreviewTextInput();
        var shouldSync = tracker.OnTextInput("ni", "");

        Assert.Multiple(() =>
        {
            Assert.That(shouldSync, Is.True);
            Assert.That(tracker.IsComposing, Is.False);
            Assert.That(tracker.PendingSyncAfterCommit, Is.False);
        });
    }

    [Test]
    public void ImeCompositionTracker_SilentImeTermination_RecoversFromWmEndEscapeAndEmptyBox()
    {
        var tracker = new ImeCompositionTracker();

        tracker.OnPreviewTextInputStart("n");
        var staleGeneration = tracker.Generation;
        tracker.OnPreviewTextInputUpdate("");
        // New IME session begins before the queued callback runs.
        tracker.OnPreviewTextInputStart("w");
        var syncedStale = tracker.OnCompositionEndedExternally("你", "", staleGeneration);
        Assert.Multiple(() =>
        {
            Assert.That(syncedStale, Is.False);
            Assert.That(tracker.IsComposing, Is.True);
        });

        tracker.OnPreviewTextInputStart("n");
        var syncedOnWmEnd = tracker.OnCompositionEndedExternally("你", "");
        Assert.Multiple(() =>
        {
            Assert.That(syncedOnWmEnd, Is.True);
            Assert.That(tracker.IsComposing, Is.False);
        });

        tracker.OnPreviewTextInputStart("n");
        Assert.That(tracker.ShouldIgnoreKeyDown(Key.Escape, "n"), Is.False);
        Assert.That(tracker.IsComposing, Is.False);

        tracker.OnPreviewTextInputStart("n");
        Assert.That(tracker.ShouldIgnoreKeyDown(Key.Down, ""), Is.False);
        Assert.That(tracker.IsComposing, Is.False);

        tracker.OnPreviewTextInputStart("n");
        Assert.That(tracker.ShouldIgnoreKeyDown(Key.Down, "n"), Is.True);
        tracker.Reset();
        Assert.That(tracker.IsComposing, Is.False);
    }
}
