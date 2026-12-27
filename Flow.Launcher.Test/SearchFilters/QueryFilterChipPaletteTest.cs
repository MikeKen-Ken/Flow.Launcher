using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.SearchFilters;
using NUnit.Framework;

namespace Flow.Launcher.Test.SearchFilters;

public class QueryFilterChipPaletteTest
{
    [Test]
    public void DarkThemePalette_KeepsLightTextReadableOnElevatedFill()
    {
        var palette = QueryFilterChipPalette.Create(
            Color.FromRgb(0xE3, 0xE0, 0xE3),
            Color.FromRgb(0x2F, 0x2F, 0x2F),
            Color.FromRgb(0x00, 0x78, 0xD4));

        Assert.That(palette.Fill.Color.A, Is.EqualTo((byte)255));
        Assert.That(
            QueryFilterChipPalette.ContrastRatio(palette.Text.Color, palette.Fill.Color),
            Is.GreaterThanOrEqualTo(4.5));
        Assert.That(palette.Fill.Color, Is.Not.EqualTo(Color.FromRgb(0x2F, 0x2F, 0x2F)));
    }

    [Test]
    public void LightThemePalette_KeepsDarkTextReadableOnElevatedFill()
    {
        var palette = QueryFilterChipPalette.Create(
            Color.FromRgb(0x1A, 0x1A, 0x1A),
            Color.FromRgb(0xF3, 0xF3, 0xF3),
            Color.FromRgb(0x00, 0x78, 0xD4));

        Assert.That(
            QueryFilterChipPalette.ContrastRatio(palette.Text.Color, palette.Fill.Color),
            Is.GreaterThanOrEqualTo(4.5));
        Assert.That(QueryFilterChipPalette.ContrastRatio(palette.SelectedText.Color, palette.SelectedFill.Color),
            Is.GreaterThanOrEqualTo(4.5));
    }

    [Test]
    public void DarkSurface_WithPinkAndLeagueThemeText_UsesSurfacePolarityAndMeetsAa()
    {
        // Dark surface with bright pink/gold text (e.g. Pink or League-inspired dark theme)
        // must be classified as dark from surface luminance, not misclassified as light from text luminance.
        var darkSurface = Color.FromRgb(0x20, 0x20, 0x20);
        var pinkText = Color.FromRgb(0xF5, 0x9A, 0xB8);
        var leagueGoldText = Color.FromRgb(0xC8, 0xAA, 0x6E);

        Assert.That(QueryFilterChipPalette.IsDarkSurface(darkSurface), Is.True);
        Assert.That(QueryFilterChipPalette.IsDarkSurface(Color.FromRgb(0xF3, 0xF3, 0xF3)), Is.False);

        foreach (var text in new[] { pinkText, leagueGoldText })
        {
            var palette = QueryFilterChipPalette.Create(text, darkSurface, Color.FromRgb(0xEC, 0x48, 0x99));
            Assert.Multiple(() =>
            {
                Assert.That(QueryFilterChipPalette.IsDarkSurface(palette.Fill.Color), Is.True);
                Assert.That(QueryFilterChipPalette.ContrastRatio(palette.Text.Color, palette.Fill.Color), Is.GreaterThanOrEqualTo(4.5));
                Assert.That(QueryFilterChipPalette.ContrastRatio(palette.Text.Color, palette.FillHover.Color), Is.GreaterThanOrEqualTo(4.5));
                Assert.That(QueryFilterChipPalette.ContrastRatio(palette.Text.Color, palette.PanelFill.Color), Is.GreaterThanOrEqualTo(4.5));
                Assert.That(QueryFilterChipPalette.ContrastRatio(palette.Text.Color, palette.FieldFill.Color), Is.GreaterThanOrEqualTo(4.5));
            });
        }
    }

    [Test]
    public void AllWindows11AccentColors_GuaranteeAaContrastForSelectedAndBadge()
    {
        var win11Accents = new[]
        {
            Color.FromRgb(0xFF, 0xB9, 0x00), // Yellow gold
            Color.FromRgb(0xFF, 0x8C, 0x00), // Gold
            Color.FromRgb(0xF7, 0x63, 0x0C), // Orange bright
            Color.FromRgb(0xCA, 0x50, 0x10), // Orange
            Color.FromRgb(0xDA, 0x3B, 0x01), // Rust
            Color.FromRgb(0xEF, 0x69, 0x50), // Pale rust
            Color.FromRgb(0xD1, 0x34, 0x38), // Brick red
            Color.FromRgb(0xFF, 0x43, 0x43), // Mod red
            Color.FromRgb(0xE7, 0x48, 0x56), // Red
            Color.FromRgb(0xE8, 0x11, 0x23), // Crimson
            Color.FromRgb(0xEA, 0x00, 0x5E), // Rose bright
            Color.FromRgb(0xC3, 0x00, 0x52), // Rose
            Color.FromRgb(0xE3, 0x00, 0x8C), // Plum light
            Color.FromRgb(0xBF, 0x00, 0x77), // Plum
            Color.FromRgb(0xC2, 0x39, 0xB3), // Orchid light
            Color.FromRgb(0x9A, 0x00, 0x89), // Orchid
            Color.FromRgb(0x00, 0x78, 0xD4), // Windows Blue
            Color.FromRgb(0x00, 0x63, 0xB1), // Navy blue
            Color.FromRgb(0x8E, 0x8C, 0xD8), // Purple shadow
            Color.FromRgb(0x6B, 0x69, 0xD6), // Purple shadow dark
            Color.FromRgb(0x87, 0x64, 0xB8), // Iris pastel
            Color.FromRgb(0x74, 0x4D, 0xA9), // Iris spring
            Color.FromRgb(0xB1, 0x46, 0xC2), // Violet red light
            Color.FromRgb(0x88, 0x17, 0x98), // Violet red
            Color.FromRgb(0x00, 0x99, 0xBC), // Cool blue bright
            Color.FromRgb(0x2D, 0x7D, 0x9A), // Cool blue
            Color.FromRgb(0x00, 0xB7, 0xC3), // Seafoam
            Color.FromRgb(0x03, 0x83, 0x87), // Seafoam teal
            Color.FromRgb(0x00, 0xB2, 0x94), // Mint light
            Color.FromRgb(0x01, 0x85, 0x74), // Mint dark
            Color.FromRgb(0x00, 0xCC, 0x6A), // Turf green
            Color.FromRgb(0x10, 0x89, 0x3E), // Sport green
            Color.FromRgb(0x7A, 0x75, 0x74), // Gray
            Color.FromRgb(0x5D, 0x5A, 0x58), // Gray brown
            Color.FromRgb(0x68, 0x76, 0x8A), // Steel blue
            Color.FromRgb(0x51, 0x5C, 0x6B), // Metal blue
            Color.FromRgb(0x4C, 0x4A, 0x48), // Storm
            Color.FromRgb(0x84, 0x75, 0x45), // Camouflage
        };

        var surfaces = new[]
        {
            (Text: Color.FromRgb(0xF3, 0xF3, 0xF3), Surface: Color.FromRgb(0x20, 0x20, 0x20)),
            (Text: Color.FromRgb(0x1A, 0x1A, 0x1A), Surface: Color.FromRgb(0xF3, 0xF3, 0xF3))
        };

        foreach (var (text, surface) in surfaces)
        {
            foreach (var accent in win11Accents)
            {
                var palette = QueryFilterChipPalette.Create(text, surface, accent);
                Assert.Multiple(() =>
                {
                    Assert.That(
                        QueryFilterChipPalette.ContrastRatio(palette.SelectedText.Color, palette.SelectedFill.Color),
                        Is.GreaterThanOrEqualTo(4.5),
                        $"Selected contrast failed for accent {accent} on surface {surface}");
                    Assert.That(
                        QueryFilterChipPalette.ContrastRatio(palette.BadgeText.Color, palette.BadgeFill.Color),
                        Is.GreaterThanOrEqualTo(4.5),
                        $"Badge contrast failed for accent {accent} on surface {surface}");
                });
            }
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void BlurTransparentSurface_ResolvesPreviewStyleAndSystemBgMismatchAndUpdatesOnThemeChanged()
    {
        var vm = new QueryFilterBarViewModel(new Settings(), () => string.Empty, _ => { });
        var bar = new QueryFilterBar { DataContext = vm, Width = 720, Height = 120 };
        var hostBorder = new Border { Background = Brushes.Transparent, Child = bar };
        var window = new Window
        {
            Content = hostBorder,
            Background = Brushes.Transparent,
            Width = 800,
            Height = 200,
            ShowInTaskbar = false
        };

        try
        {
            var lightSurface = Color.FromRgb(0xF5, 0xF5, 0xF5);
            var darkSurface = Color.FromRgb(0x21, 0x21, 0x21);

            var previewLightStyle = new Style(typeof(Border));
            previewLightStyle.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(lightSurface)));
            window.Resources["PreviewWindowBorderStyle"] = previewLightStyle;
            window.Resources["DarkBG"] = darkSurface;
            window.Resources["LightBG"] = lightSurface;
            window.Resources["SystemBG"] = "Dark";

            window.Show();
            bar.RefreshPalette();

            Assert.Multiple(() =>
            {
                Assert.That(bar.FindSurfaceColor(), Is.EqualTo(lightSurface));
                Assert.That(bar.BadgeFill, Is.TypeOf<SolidColorBrush>());
                Assert.That(bar.BadgeText, Is.TypeOf<SolidColorBrush>());
                Assert.That(
                    QueryFilterChipPalette.ContrastRatio(((SolidColorBrush)bar.BadgeText).Color, ((SolidColorBrush)bar.BadgeFill).Color),
                    Is.GreaterThanOrEqualTo(4.5));
            });

            // Remove PreviewWindowBorderStyle: blur OS-mismatch (LightBG/DarkBG + SystemBG) must resolve cleanly.
            window.Resources.Remove("PreviewWindowBorderStyle");
            window.Resources["SystemBG"] = "Light";
            Assert.That(bar.FindSurfaceColor(), Is.EqualTo(lightSurface));

            window.Resources["SystemBG"] = "Dark";
            Assert.That(bar.FindSurfaceColor(), Is.EqualTo(darkSurface));

            // Simulate Theme.ThemeChanged handler updating the palette on the live bar.
            var beforeFill = ((SolidColorBrush)bar.ChipFill).Color;
            var onFlowThemeChanged = typeof(QueryFilterBar).GetMethod(
                "OnFlowThemeChanged",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(typeof(Theme).GetEvent(nameof(Theme.ThemeChanged)), Is.Not.Null);
            onFlowThemeChanged?.Invoke(bar, [null, EventArgs.Empty]);
            var afterFill = ((SolidColorBrush)bar.ChipFill).Color;
            Assert.That(afterFill, Is.Not.EqualTo(beforeFill));
        }
        finally
        {
            window.Close();
        }
    }
}
