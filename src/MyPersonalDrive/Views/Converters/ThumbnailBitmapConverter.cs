using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Views.Converters;

/// <summary>
/// Decodes a gallery thumbnail at the size the tile draws it. Not <see cref="BytesToBitmapConverter"/>:
/// that one decodes at full resolution for the viewer, and a backend's "large" thumbnail can still
/// be 800 px a side — dozens of those on screen add up for no visible gain (docs/archive/PLAN-THUMBNAILS.md §3).
/// </summary>
public sealed class ThumbnailBitmapConverter : IValueConverter
{
    public static ThumbnailBitmapConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] { Length: > 0 } bytes)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(stream, IThumbnailSource.PreferredPixels, BitmapInterpolationMode.MediumQuality);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // Whatever the backend sent isn't something SkiaSharp decodes; the tile draws nothing
            // in the well rather than taking the binding down.
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("Thumbnails are display-only.");
}
