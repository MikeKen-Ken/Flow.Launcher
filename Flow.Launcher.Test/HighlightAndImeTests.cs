using System.Linq;
using System.Threading;
using System.Windows.Documents;
using Flow.Launcher.Converters;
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
}
