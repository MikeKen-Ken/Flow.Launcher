using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Flow.Launcher.Converters;

public class RoundedIconClipConverter : IMultiValueConverter
{
    private static readonly Lock _cacheLock = new();
    private static readonly Dictionary<long, EllipseGeometry> _geometryCache = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [double width, bool isRounded] ||
            !isRounded ||
            width <= 0 ||
            double.IsNaN(width) ||
            double.IsInfinity(width))
        {
            return null;
        }

        // Quantize to 0.01 px so DPI scaling variations stay bounded in cache.
        var key = (long)Math.Round(width * 100.0);
        if (key <= 0)
            return null;

        lock (_cacheLock)
        {
            if (_geometryCache.TryGetValue(key, out var cached))
                return cached;

            var radius = (key / 100.0) / 2.0;
            var geometry = new EllipseGeometry(new Point(radius, radius), radius, radius);
            geometry.Freeze();

            if (_geometryCache.Count >= 256)
                _geometryCache.Clear();

            _geometryCache[key] = geometry;
            return geometry;
        }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
