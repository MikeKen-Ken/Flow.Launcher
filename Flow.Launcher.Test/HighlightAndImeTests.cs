using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Flow.Launcher.Converters;
using Flow.Launcher.Helper;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.ViewModel;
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

    [Test]
    [Apartment(ApartmentState.STA)]
    public void HighlightTextConverter_SupportsArrayReadOnlyListAndLongText()
    {
        var converter = new HighlightTextConverter();
        int[] shortArray = [5, 6, 7, 8];
        var shortInline = converter.Convert(["Flow.Launcher.exe", shortArray], typeof(Inline), null, System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(shortInline, Is.InstanceOf<Span>());
        Assert.That(((Span)shortInline).Inlines.Count, Is.EqualTo(3));

        var longText = new string('z', 300);
        int[] longArray = [10, 11, 290, 291, 292];
        var longInline = converter.Convert([longText, longArray], typeof(Inline), null, System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(longInline, Is.InstanceOf<Span>());
        Assert.That(((Span)longInline).Inlines.Count, Is.EqualTo(5));
    }

    [Test]
    public void HighlightTextConverter_TryCollectSegments_AllocatesZeroBytesAndGuardsOverflow()
    {
        const string shortText = "Flow.Launcher.exe";
        int[] shortIndices = [5, 6, 7, 8, 14, 15, 16];
        var longText = new string('a', 300);
        int[] longIndices = [100, 101, 102, 280, 281];
        Span<(int Start, int Length, bool IsHighlighted)> buffer = stackalloc (int, int, bool)[16];
        Span<(int Start, int Length, bool IsHighlighted)> tinyBuffer = stackalloc (int, int, bool)[2];

        Assert.That(HighlightTextConverter.TryCollectSegments(shortText, shortIndices, tinyBuffer, out _), Is.False);
        Assert.That(HighlightTextConverter.TryCollectSegments(shortText, [], Span<(int, int, bool)>.Empty, out _), Is.False);

        for (var i = 0; i < 64; i++)
        {
            _ = HighlightTextConverter.TryCollectSegments(shortText, shortIndices, buffer, out _);
            _ = HighlightTextConverter.TryCollectSegments(longText, longIndices, buffer, out _);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var ok1 = HighlightTextConverter.TryCollectSegments(shortText, shortIndices, buffer, out var shortCount);
            var ok2 = HighlightTextConverter.TryCollectSegments(longText, longIndices, buffer, out var longCount);
            if (!ok1 || !ok2 || shortCount != 4 || longCount != 5)
                Assert.Fail($"Unexpected segment counts: {ok1}/{shortCount}, {ok2}/{longCount}");
        }
        var alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(alloc, Is.EqualTo(0), $"TryCollectSegments must allocate 0 B after warmup, got {alloc} B.");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void FormattedTextProperty_TransitionsBetweenSpanPlainRunAndNullCleanly()
    {
        var textBlock = new TextBlock();
        var span = new Span();
        span.Inlines.Add(new Run("Fl"));
        span.Inlines.Add(new Run("ow"));

        textBlock.SetValue(ResultsViewModel.FormattedTextProperty, span);
        Assert.That(textBlock.Inlines.Count, Is.EqualTo(1));

        textBlock.SetValue(ResultsViewModel.FormattedTextProperty, new Run("PlainTitle"));
        Assert.That(textBlock.Text, Is.EqualTo("PlainTitle"));

        var span2 = new Span();
        span2.Inlines.Add(new Run("New"));
        textBlock.SetValue(ResultsViewModel.FormattedTextProperty, span2);
        Assert.That(textBlock.Inlines.Count, Is.EqualTo(1));

        textBlock.SetValue(ResultsViewModel.FormattedTextProperty, null);
        Assert.Multiple(() =>
        {
            Assert.That(textBlock.Text, Is.Empty);
            Assert.That(textBlock.Inlines.Count, Is.EqualTo(0));
        });
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void ResultListBox_SharesConvertersAtListBoxLevelAndRemovesRedundantTitleTextBinding()
    {
        var listBox = new ResultListBox();
        Assert.Multiple(() =>
        {
            Assert.That(listBox.Resources["HighlightTextConverter"], Is.InstanceOf<HighlightTextConverter>());
            Assert.That(listBox.Resources["OrdinalConverter"], Is.InstanceOf<OrdinalConverter>());
            Assert.That(listBox.Resources["OpenResultHotkeyVisibilityConverter"], Is.InstanceOf<OpenResultHotkeyVisibilityConverter>());
        });

        var xamlPath = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "Flow.Launcher", "ResultListBox.xaml"));
        var xaml = File.ReadAllText(xamlPath);
        Assert.Multiple(() =>
        {
            Assert.That(xaml, Does.Not.Contain("Text=\"{Binding Result.Title}\""));
            Assert.That(xaml, Does.Not.Contain("<Grid.Resources>"));
        });
    }

    [Test]
    public void MainWindow_ShouldHideAfterDeactivated_HandlesSyncAndDelayedFocusStates()
    {
        Assert.Multiple(() =>
        {
            // UseAnimation=false: WM_ACTIVATE(WA_INACTIVE) runs before WM_KILLFOCUS clears IsKeyboardFocusWithin.
            Assert.That(MainWindow.ShouldHideAfterDeactivated(
                isDialogJumpWindowUnderDialog: false,
                hideOnLostFocusSuspension: 0,
                mainWindowVisibilityStatus: true,
                hideWhenDeactivated: true,
                externalPreviewVisible: false,
                isActive: false,
                isKeyboardFocusWithin: true,
                waitedForAnimationDelay: false), Is.True);

            // UseAnimation=true after delay with focus lost.
            Assert.That(MainWindow.ShouldHideAfterDeactivated(
                isDialogJumpWindowUnderDialog: false,
                hideOnLostFocusSuspension: 0,
                mainWindowVisibilityStatus: true,
                hideWhenDeactivated: true,
                externalPreviewVisible: false,
                isActive: false,
                isKeyboardFocusWithin: false,
                waitedForAnimationDelay: true), Is.True);

            // UseAnimation=true after delay when focus returned inside.
            Assert.That(MainWindow.ShouldHideAfterDeactivated(
                isDialogJumpWindowUnderDialog: false,
                hideOnLostFocusSuspension: 0,
                mainWindowVisibilityStatus: true,
                hideWhenDeactivated: true,
                externalPreviewVisible: false,
                isActive: false,
                isKeyboardFocusWithin: true,
                waitedForAnimationDelay: true), Is.False);

            // Guards that always suppress hide.
            Assert.That(MainWindow.ShouldHideAfterDeactivated(false, 0, true, true, false, isActive: true, isKeyboardFocusWithin: false, waitedForAnimationDelay: false), Is.False);
            Assert.That(MainWindow.ShouldHideAfterDeactivated(false, 0, true, true, false, isActive: true, isKeyboardFocusWithin: false, waitedForAnimationDelay: true), Is.False);
            Assert.That(MainWindow.ShouldHideAfterDeactivated(false, 1, true, true, false, isActive: false, isKeyboardFocusWithin: false, waitedForAnimationDelay: false), Is.False);
            Assert.That(MainWindow.ShouldHideAfterDeactivated(true, 0, true, true, false, isActive: false, isKeyboardFocusWithin: false, waitedForAnimationDelay: false), Is.False);
            Assert.That(MainWindow.ShouldHideAfterDeactivated(false, 0, false, true, false, isActive: false, isKeyboardFocusWithin: false, waitedForAnimationDelay: false), Is.False);
            Assert.That(MainWindow.ShouldHideAfterDeactivated(false, 0, true, false, false, isActive: false, isKeyboardFocusWithin: false, waitedForAnimationDelay: false), Is.False);
            Assert.That(MainWindow.ShouldHideAfterDeactivated(false, 0, true, true, true, isActive: false, isKeyboardFocusWithin: false, waitedForAnimationDelay: false), Is.False);
        });
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void MainWindow_ShouldHideAfterDeactivated_RealWpfDeactivationWithoutAnimationDelayStillHides()
    {
        var launcherWindow = new Window
        {
            Width = 200,
            Height = 100,
            Left = -2000,
            Top = -2000,
            ShowInTaskbar = false,
            ShowActivated = true
        };
        var textBox = new TextBox();
        launcherWindow.Content = textBox;

        var otherWindow = new Window
        {
            Width = 200,
            Height = 100,
            Left = -2000,
            Top = -1800,
            ShowInTaskbar = false,
            ShowActivated = true
        };

        var deactivatedFired = false;
        bool observedIsActive = true;
        bool observedIsKeyboardFocusWithin = false;
        bool syncShouldHide = false;
        bool delayedCaptured = false;
        bool delayedIsActive = true;
        bool delayedIsKeyboardFocusWithin = true;
        bool delayedShouldHide = false;

        DispatcherTimer delayTimer = null;
        DispatcherTimer timeoutTimer = null;

        launcherWindow.Deactivated += (_, _) =>
        {
            if (deactivatedFired)
                return;

            deactivatedFired = true;
            observedIsActive = launcherWindow.IsActive;
            observedIsKeyboardFocusWithin = launcherWindow.IsKeyboardFocusWithin;
            syncShouldHide = MainWindow.ShouldHideAfterDeactivated(
                isDialogJumpWindowUnderDialog: false,
                hideOnLostFocusSuspension: 0,
                mainWindowVisibilityStatus: true,
                hideWhenDeactivated: true,
                externalPreviewVisible: false,
                isActive: observedIsActive,
                isKeyboardFocusWithin: observedIsKeyboardFocusWithin,
                waitedForAnimationDelay: false);
        };

        launcherWindow.ContentRendered += (_, _) =>
        {
            launcherWindow.Activate();
            textBox.Focus();
            Keyboard.Focus(textBox);

            otherWindow.Show();
            otherWindow.Activate();

            delayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            delayTimer.Tick += (_, _) =>
            {
                delayTimer.Stop();
                timeoutTimer?.Stop();
                delayedCaptured = true;
                delayedIsActive = launcherWindow.IsActive;
                delayedIsKeyboardFocusWithin = launcherWindow.IsKeyboardFocusWithin;
                delayedShouldHide = MainWindow.ShouldHideAfterDeactivated(
                    isDialogJumpWindowUnderDialog: false,
                    hideOnLostFocusSuspension: 0,
                    mainWindowVisibilityStatus: true,
                    hideWhenDeactivated: true,
                    externalPreviewVisible: false,
                    isActive: delayedIsActive,
                    isKeyboardFocusWithin: delayedIsKeyboardFocusWithin,
                    waitedForAnimationDelay: true);
                otherWindow.Close();
                launcherWindow.Close();
            };
            delayTimer.Start();
        };

        timeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timeoutTimer.Tick += (_, _) =>
        {
            timeoutTimer.Stop();
            delayTimer?.Stop();
            otherWindow.Close();
            launcherWindow.Close();
        };
        timeoutTimer.Start();

        try
        {
            launcherWindow.ShowDialog();
        }
        finally
        {
            timeoutTimer?.Stop();
            delayTimer?.Stop();
            if (otherWindow.IsLoaded)
                otherWindow.Close();
            if (launcherWindow.IsLoaded)
                launcherWindow.Close();
        }

        Assert.Multiple(() =>
        {
            Assert.That(deactivatedFired, Is.True, "Expected real WPF Deactivated event to fire.");
            Assert.That(delayedCaptured, Is.True, "Expected delayed deactivation check to complete before timeout.");
            Assert.That(observedIsActive, Is.False);
            Assert.That(syncShouldHide, Is.True,
                $"Expected sync hide when UseAnimation is false (IsActive={observedIsActive}, IsKeyboardFocusWithin={observedIsKeyboardFocusWithin}).");
            Assert.That(delayedShouldHide, Is.True,
                $"Expected delayed hide after focus leaves window (IsActive={delayedIsActive}, IsKeyboardFocusWithin={delayedIsKeyboardFocusWithin}).");
        });
    }
}
