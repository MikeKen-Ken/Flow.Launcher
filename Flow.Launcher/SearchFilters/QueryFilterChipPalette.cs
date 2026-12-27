using System.Windows.Media;

namespace Flow.Launcher.SearchFilters;

internal readonly record struct QueryFilterChipBrushes(
    SolidColorBrush Fill,
    SolidColorBrush FillHover,
    SolidColorBrush Text,
    SolidColorBrush Stroke,
    SolidColorBrush SelectedFill,
    SolidColorBrush SelectedText,
    SolidColorBrush PanelFill,
    SolidColorBrush PanelStroke,
    SolidColorBrush FieldFill,
    SolidColorBrush BadgeFill,
    SolidColorBrush BadgeText);

internal static class QueryFilterChipPalette
{
    private const double MinAaContrast = 4.5;
    private static readonly Color FallbackDarkSurface = Color.FromRgb(0x2F, 0x2F, 0x2F);
    private static readonly Color FallbackAccent = Color.FromRgb(0x00, 0x78, 0xD4);
    private static readonly Color DarkInk = Color.FromRgb(0x1A, 0x1A, 0x1A);

    internal static QueryFilterChipBrushes Create(Color text, Color surface, Color accent)
    {
        surface = Opaque(surface);
        text = Opaque(text);
        accent = Opaque(accent.A == 0 ? FallbackAccent : accent);

        var darkTheme = IsDarkSurface(surface);
        var toward = darkTheme ? Colors.White : Colors.Black;
        var stepToward = darkTheme && Luminance(surface) > 0.04 ? Colors.Black : toward;

        var fill = Mix(surface, stepToward, darkTheme ? 0.20 : 0.10);
        var fillHover = Mix(surface, stepToward, darkTheme ? 0.28 : 0.16);
        var stroke = Mix(fill, toward, darkTheme ? 0.22 : 0.18);
        var panel = Mix(surface, stepToward, darkTheme ? 0.10 : 0.04);
        var panelStroke = Mix(panel, toward, darkTheme ? 0.28 : 0.16);
        var field = Mix(panel, Colors.Black, darkTheme ? 0.18 : 0.04);

        var targetInk = darkTheme ? Colors.White : DarkInk;
        var inkClampTarget = darkTheme ? Colors.Black : Colors.White;
        fill = NudgeForContrast(fill, inkClampTarget, targetInk, 4.7);
        fillHover = NudgeForContrast(fillHover, inkClampTarget, targetInk, 4.7);
        panel = NudgeForContrast(panel, inkClampTarget, targetInk, 4.7);
        field = NudgeForContrast(field, inkClampTarget, targetInk, 4.7);

        var baseChipText = darkTheme ? Mix(text, Colors.White, 0.45) : Mix(text, Colors.Black, 0.12);
        var chipText = EnsureTextContrast(baseChipText, targetInk, fill, fillHover, panel, field);

        var (selectedFill, selectedText) = ResolveSelectedColors(accent);
        var badgeBase = selectedText == Colors.White
            ? (Luminance(selectedFill) < 0.04
                ? Mix(selectedFill, Colors.White, 0.16)
                : Mix(selectedFill, Colors.Black, 0.32))
            : (Luminance(selectedFill) > 0.85
                ? Mix(selectedFill, Colors.Black, 0.16)
                : Mix(selectedFill, Colors.White, 0.38));
        var (badgeFill, badgeText) = ResolveSelectedColors(badgeBase);

        return new QueryFilterChipBrushes(
            Brush(fill),
            Brush(fillHover),
            Brush(chipText),
            Brush(stroke),
            Brush(selectedFill),
            Brush(selectedText),
            Brush(panel),
            Brush(panelStroke),
            Brush(field),
            Brush(badgeFill),
            Brush(badgeText));
    }

    internal static Color FallbackSurface => FallbackDarkSurface;

    internal static Color FallbackAccentColor => FallbackAccent;

    internal static bool IsDarkSurface(Color surface) => Luminance(Opaque(surface)) < 0.25;

    internal static double ContrastRatio(Color a, Color b)
    {
        var l1 = Luminance(a);
        var l2 = Luminance(b);
        var light = l1 > l2 ? l1 : l2;
        var dark = l1 > l2 ? l2 : l1;
        return (light + 0.05) / (dark + 0.05);
    }

    private static Color ContrastingText(Color background) =>
        ContrastRatio(DarkInk, background) >= ContrastRatio(Colors.White, background)
            ? DarkInk
            : Colors.White;

    private static (Color SelectedFill, Color SelectedText) ResolveSelectedColors(Color accent)
    {
        var crWhite = ContrastRatio(Colors.White, accent);
        var crDark = ContrastRatio(DarkInk, accent);
        if (crWhite >= MinAaContrast || crDark >= MinAaContrast)
        {
            return crWhite >= crDark ? (accent, Colors.White) : (accent, DarkInk);
        }

        var useWhite = crWhite >= crDark;
        var targetText = useWhite ? Colors.White : DarkInk;
        var nudgeToward = useWhite ? Colors.Black : Colors.White;
        var nudged = NudgeForContrast(accent, nudgeToward, targetText, MinAaContrast);
        return (nudged, targetText);
    }

    private static Color EnsureTextContrast(
        Color baseText,
        Color targetInk,
        Color fill,
        Color fillHover,
        Color panel,
        Color field)
    {
        if (MeetsAll(baseText, fill, fillHover, panel, field))
        {
            return baseText;
        }

        var low = 0.0;
        var high = 1.0;
        var best = targetInk;

        for (var i = 0; i < 20; i++)
        {
            var mid = (low + high) * 0.5;
            var candidate = Mix(baseText, targetInk, mid);
            if (MeetsAll(candidate, fill, fillHover, panel, field))
            {
                best = candidate;
                high = mid;
            }
            else
            {
                low = mid;
            }
        }

        return best;
    }

    private static bool MeetsAll(Color text, Color fill, Color fillHover, Color panel, Color field) =>
        ContrastRatio(text, fill) >= MinAaContrast
        && ContrastRatio(text, fillHover) >= MinAaContrast
        && ContrastRatio(text, panel) >= MinAaContrast
        && ContrastRatio(text, field) >= MinAaContrast;

    private static Color NudgeForContrast(Color baseColor, Color toward, Color text, double minContrast)
    {
        if (ContrastRatio(text, baseColor) >= minContrast)
        {
            return baseColor;
        }

        var low = 0.0;
        var high = 1.0;
        var best = toward;

        for (var i = 0; i < 20; i++)
        {
            var mid = (low + high) * 0.5;
            var candidate = Mix(baseColor, toward, mid);
            if (ContrastRatio(text, candidate) >= minContrast)
            {
                best = candidate;
                high = mid;
            }
            else
            {
                low = mid;
            }
        }

        return best;
    }

    private static Color Opaque(Color color) => Color.FromRgb(color.R, color.G, color.B);

    private static Color Mix(Color from, Color to, double amount)
    {
        amount = amount < 0 ? 0 : amount > 1 ? 1 : amount;
        return Color.FromRgb(
            MixChannel(from.R, to.R, amount),
            MixChannel(from.G, to.G, amount),
            MixChannel(from.B, to.B, amount));
    }

    private static byte MixChannel(byte from, byte to, double amount) =>
        (byte)(from + (((int)to - from) * amount));

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var srgb = value / 255d;
            return srgb <= 0.03928 ? srgb / 12.92 : System.Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        if (brush.CanFreeze)
        {
            brush.Freeze();
        }

        return brush;
    }
}
