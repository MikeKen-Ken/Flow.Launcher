using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

// For Clipping inside listbox item

namespace Flow.Launcher.Converters;

public class BorderClipConverter : IMultiValueConverter
{
    private sealed record ClipCacheEntry(
        double Width,
        double Height,
        double TopLeft,
        double TopRight,
        double BottomRight,
        double BottomLeft,
        StreamGeometry Geometry);

    private ClipCacheEntry _cache;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [double width, double height, CornerRadius radius])
        {
            return DependencyProperty.UnsetValue;
        }

        if (double.IsNaN(width) || double.IsNaN(height) || double.IsInfinity(width) || double.IsInfinity(height)
            || width < double.Epsilon || height < double.Epsilon)
        {
            return Geometry.Empty;
        }

        var cached = Volatile.Read(ref _cache);
        if (cached != null
            && cached.Width.Equals(width)
            && cached.Height.Equals(height)
            && cached.TopLeft.Equals(radius.TopLeft)
            && cached.TopRight.Equals(radius.TopRight)
            && cached.BottomRight.Equals(radius.BottomRight)
            && cached.BottomLeft.Equals(radius.BottomLeft))
        {
            return cached.Geometry;
        }

        var bl = Math.Max(0, radius.BottomLeft);
        var br = Math.Max(0, radius.BottomRight);
        var horizontalSum = bl + br;
        if (horizontalSum > width && horizontalSum > 0)
        {
            var scale = width / horizontalSum;
            bl *= scale;
            br *= scale;
        }

        bl = Math.Min(bl, height);
        br = Math.Min(br, height);

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            // Square top-left and top-right corners, rounded bottom-left and bottom-right corners.
            ctx.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(width, 0), isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(width, height - br), isStroked: false, isSmoothJoin: false);
            if (br > 0)
            {
                ctx.ArcTo(new Point(width - br, height), new Size(br, br), 0, false, SweepDirection.Clockwise, false, false);
            }

            ctx.LineTo(new Point(bl, height), isStroked: false, isSmoothJoin: false);
            if (bl > 0)
            {
                ctx.ArcTo(new Point(0, height - bl), new Size(bl, bl), 0, false, SweepDirection.Clockwise, false, false);
            }
        }

        geometry.Freeze();
        Volatile.Write(ref _cache, new ClipCacheEntry(
            width,
            height,
            radius.TopLeft,
            radius.TopRight,
            radius.BottomRight,
            radius.BottomLeft,
            geometry));

        return geometry;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
