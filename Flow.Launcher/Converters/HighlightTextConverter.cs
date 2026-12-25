using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;

namespace Flow.Launcher.Converters;

public class HighlightTextConverter : IMultiValueConverter
{
    public object Convert(object[] value, Type targetType, object parameter, CultureInfo cultureInfo)
    {
        if (value.Length < 2)
            return new Run(string.Empty);

        if (value[0] is not string text)
            return new Run(string.Empty);

        if (value[1] is not List<int> { Count: > 0 } highlightData)
            // No highlight data, just return the text
            return new Run(text);

        var segments = BuildSegments(text, highlightData);
        if (segments.Count == 1 && !segments[0].IsHighlighted)
            return new Run(text);

        var highlightStyle = Application.Current?.TryFindResource("HighlightStyle") as Style;
        var span = new Span();

        foreach (var (start, length, isHighlighted) in segments)
        {
            var run = new Run(text.Substring(start, length));
            if (isHighlighted && highlightStyle != null)
            {
                run.Style = highlightStyle;
            }

            span.Inlines.Add(run);
        }

        return span;
    }

    /// <summary>
    /// Coalesces consecutive highlighted/unhighlighted characters into minimal runs in O(N + M) time.
    /// </summary>
    internal static List<(int Start, int Length, bool IsHighlighted)> BuildSegments(
        string text,
        IReadOnlyList<int> highlightData)
    {
        var segments = new List<(int Start, int Length, bool IsHighlighted)>();
        if (string.IsNullOrEmpty(text))
            return segments;

        if (highlightData == null || highlightData.Count == 0)
        {
            segments.Add((0, text.Length, false));
            return segments;
        }

        if (text.Length <= 256)
        {
            Span<bool> mask = stackalloc bool[text.Length];
            var anyMarked = false;
            for (var i = 0; i < highlightData.Count; i++)
            {
                var idx = highlightData[i];
                if ((uint)idx < (uint)text.Length)
                {
                    mask[idx] = true;
                    anyMarked = true;
                }
            }

            if (!anyMarked)
            {
                segments.Add((0, text.Length, false));
                return segments;
            }

            var start = 0;
            var current = mask[0];
            for (var i = 1; i < text.Length; i++)
            {
                if (mask[i] != current)
                {
                    segments.Add((start, i - start, current));
                    start = i;
                    current = mask[i];
                }
            }

            segments.Add((start, text.Length - start, current));
            return segments;
        }

        var highlightedSet = new HashSet<int>();
        for (var i = 0; i < highlightData.Count; i++)
        {
            var idx = highlightData[i];
            if ((uint)idx < (uint)text.Length)
            {
                highlightedSet.Add(idx);
            }
        }

        if (highlightedSet.Count == 0)
        {
            segments.Add((0, text.Length, false));
            return segments;
        }

        var segStart = 0;
        var segHighlight = highlightedSet.Contains(0);
        for (var i = 1; i < text.Length; i++)
        {
            var isHighlight = highlightedSet.Contains(i);
            if (isHighlight != segHighlight)
            {
                segments.Add((segStart, i - segStart, segHighlight));
                segStart = i;
                segHighlight = isHighlight;
            }
        }

        segments.Add((segStart, text.Length - segStart, segHighlight));
        return segments;
    }

    public object[] ConvertBack(object value, Type[] targetType, object parameter, CultureInfo culture)
    {
        return new[] { DependencyProperty.UnsetValue, DependencyProperty.UnsetValue };
    }
}
