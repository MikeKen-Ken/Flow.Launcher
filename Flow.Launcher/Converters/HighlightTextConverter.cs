using System;
using System.Buffers;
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

        if (text.Length == 0)
            return new Run(string.Empty);

        if (value[1] is not IReadOnlyList<int> { Count: > 0 } highlightData)
            // No highlight data, just return the text
            return new Run(text);

        bool[] rentedMask = null;
        Span<bool> mask = text.Length <= 256
            ? stackalloc bool[text.Length]
            : (rentedMask = ArrayPool<bool>.Shared.Rent(text.Length)).AsSpan(0, text.Length);

        try
        {
            if (rentedMask != null)
            {
                mask.Clear();
            }

            if (!MarkHighlights(mask, text.Length, highlightData))
                return new Run(text);

            var highlightStyle = Application.Current?.TryFindResource("HighlightStyle") as Style;
            var span = new Span();

            var start = 0;
            var current = mask[0];
            for (var i = 1; i < text.Length; i++)
            {
                if (mask[i] != current)
                {
                    AddRun(span, text, start, i - start, current, highlightStyle);
                    start = i;
                    current = mask[i];
                }
            }

            AddRun(span, text, start, text.Length - start, current, highlightStyle);
            return span;
        }
        finally
        {
            if (rentedMask != null)
            {
                ArrayPool<bool>.Shared.Return(rentedMask);
            }
        }
    }

    /// <summary>
    /// Zero-allocation segment coalescer writing contiguous highlight runs into <paramref name="destination"/>.
    /// Returns <c>false</c> when <paramref name="destination"/> is too small to hold all coalesced segments.
    /// </summary>
    internal static bool TryCollectSegments(
        ReadOnlySpan<char> text,
        IReadOnlyList<int> highlightData,
        Span<(int Start, int Length, bool IsHighlighted)> destination,
        out int written)
    {
        written = 0;
        if (text.IsEmpty)
            return true;

        if (highlightData == null || highlightData.Count == 0)
        {
            if (destination.IsEmpty)
                return false;

            destination[0] = (0, text.Length, false);
            written = 1;
            return true;
        }

        bool[] rentedMask = null;
        Span<bool> mask = text.Length <= 256
            ? stackalloc bool[text.Length]
            : (rentedMask = ArrayPool<bool>.Shared.Rent(text.Length)).AsSpan(0, text.Length);

        try
        {
            if (rentedMask != null)
            {
                mask.Clear();
            }

            if (!MarkHighlights(mask, text.Length, highlightData))
            {
                if (destination.IsEmpty)
                    return false;

                destination[0] = (0, text.Length, false);
                written = 1;
                return true;
            }

            var start = 0;
            var current = mask[0];
            for (var i = 1; i < text.Length; i++)
            {
                if (mask[i] != current)
                {
                    if ((uint)written >= (uint)destination.Length)
                        return false;

                    destination[written++] = (start, i - start, current);
                    start = i;
                    current = mask[i];
                }
            }

            if ((uint)written >= (uint)destination.Length)
                return false;

            destination[written++] = (start, text.Length - start, current);
            return true;
        }
        finally
        {
            if (rentedMask != null)
            {
                ArrayPool<bool>.Shared.Return(rentedMask);
            }
        }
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

        bool[] rentedMask = null;
        Span<bool> mask = text.Length <= 256
            ? stackalloc bool[text.Length]
            : (rentedMask = ArrayPool<bool>.Shared.Rent(text.Length)).AsSpan(0, text.Length);

        try
        {
            if (rentedMask != null)
            {
                mask.Clear();
            }

            if (!MarkHighlights(mask, text.Length, highlightData))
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
        finally
        {
            if (rentedMask != null)
            {
                ArrayPool<bool>.Shared.Return(rentedMask);
            }
        }
    }

    private static bool MarkHighlights(Span<bool> mask, int textLength, IReadOnlyList<int> highlightData)
    {
        var anyMarked = false;
        for (var i = 0; i < highlightData.Count; i++)
        {
            var idx = highlightData[i];
            if ((uint)idx < (uint)textLength)
            {
                mask[idx] = true;
                anyMarked = true;
            }
        }

        return anyMarked;
    }

    private static void AddRun(Span span, string text, int start, int length, bool isHighlighted, Style highlightStyle)
    {
        var run = new Run(text.Substring(start, length));
        if (isHighlighted && highlightStyle != null)
        {
            run.Style = highlightStyle;
        }

        span.Inlines.Add(run);
    }

    public object[] ConvertBack(object value, Type[] targetType, object parameter, CultureInfo culture)
    {
        return new[] { DependencyProperty.UnsetValue, DependencyProperty.UnsetValue };
    }
}
