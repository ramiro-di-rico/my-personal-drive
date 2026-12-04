using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;

namespace MyPersonalDrive.Views.Converters;

/// <summary>
/// The colour of a row's or tile's kind glyph: a <see cref="FileKind"/> mapped to one of the
/// <c>Kind*Brush</c> theme brushes (docs/archive/PLAN-UX-ROUND-6.md, 02-DESIGN-TOKENS §2.5). Never a
/// literal colour, so both themes stay correct (the <c>a11y-theming</c> skill).
///
/// Used as a <c>MultiBinding</c> converter over the kind and <c>$self.ActualThemeVariant</c>. The
/// second binding is only there to make the binding re-evaluate when the theme changes, which is
/// what makes the glyph follow a live theme switch; the lookup itself asks the application for the
/// brush in its current theme variant. A <c>ConverterParameter</c> of <c>fill</c> returns the
/// folder glyph's fill, <c>KindFolderFillBrush</c>, for folders and null for every other kind.
///
/// AOT-safe: a <c>switch</c> over the enum and a resource lookup by string key; no reflection.
/// </summary>
public sealed class FileKindBrushConverter : IValueConverter, IMultiValueConverter
{
    public static FileKindBrushConverter Instance { get; } = new();

    private const string FolderFillKey = "KindFolderFillBrush";

    /// <summary>The theme key for a kind. Public so the unit tests can check every enum value without an application.</summary>
    public static string ResourceKeyFor(FileKind kind) => kind switch
    {
        FileKind.Folder => "KindFolderBrush",
        FileKind.Pdf => "KindPdfBrush",
        FileKind.Image => "KindImageBrush",
        FileKind.Spreadsheet => "KindSheetBrush",
        FileKind.Presentation => "KindSlidesBrush",
        FileKind.Document or FileKind.Text => "KindDocBrush",
        FileKind.Archive => "KindArchiveBrush",
        FileKind.Video or FileKind.Audio => "KindMediaBrush",
        FileKind.Code => "KindCodeBrush",
        _ => "KindOtherBrush",
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = value is FileKind known ? known : FileKind.Other;
        if (parameter is "fill")
        {
            return kind == FileKind.Folder ? Lookup(FolderFillKey) : null;
        }

        return Lookup(ResourceKeyFor(kind));
    }

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        => Convert(values.Count > 0 ? values[0] : null, targetType, parameter, culture);

    private static IBrush? Lookup(string key)
    {
        // Application.Current is null in a design-time or unit-test context; a missing brush must
        // degrade to nothing drawn, never to an exception inside a data template.
        var application = Application.Current;
        if (application is null)
        {
            return null;
        }

        return application.Resources.TryGetResource(key, application.ActualThemeVariant, out var resource)
            ? resource as IBrush
            : null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("Kind colours are display-only.");
}

/// <summary>
/// A file's size as the compact text the table's Size column shows ("1.2 MB"), from a nullable byte
/// count. The row view models only expose the exact "1,204,331 bytes" form, which does not fit a
/// 76 px column; this is the same <see cref="ByteSize.Format"/> the local pane already shows.
/// Lives beside <see cref="FileKindBrushConverter"/> because C3 owns no other converter file.
/// </summary>
public sealed class FileSizeTextConverter : IValueConverter
{
    public static FileSizeTextConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is long bytes ? ByteSize.Format(bytes) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("Sizes are display-only.");
}
