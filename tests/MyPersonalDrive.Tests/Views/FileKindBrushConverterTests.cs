using System.Globalization;
using System.Text.RegularExpressions;
using MyPersonalDrive.Models;
using MyPersonalDrive.Views.Converters;
using Xunit;

namespace MyPersonalDrive.Tests.Views;

/// <summary>
/// docs/archive/PLAN-UX-ROUND-6.md C3. The kind glyph's colour is a theme brush chosen by a switch over
/// <see cref="FileKind"/>. A kind added to the enum without a case would silently fall to "Other",
/// and a key that is missing from one theme dictionary would render unpainted for half the users,
/// so both are pinned here.
/// </summary>
public class FileKindBrushConverterTests
{
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    /// <summary>The mapping from 02-DESIGN-TOKENS §2.5, spelled out: every enum value, on purpose, rather than derived.</summary>
    public static TheoryData<FileKind, string> Expected => new()
    {
        { FileKind.Folder, "KindFolderBrush" },
        { FileKind.Pdf, "KindPdfBrush" },
        { FileKind.Image, "KindImageBrush" },
        { FileKind.Spreadsheet, "KindSheetBrush" },
        { FileKind.Presentation, "KindSlidesBrush" },
        { FileKind.Document, "KindDocBrush" },
        { FileKind.Text, "KindDocBrush" },
        { FileKind.Archive, "KindArchiveBrush" },
        { FileKind.Video, "KindMediaBrush" },
        { FileKind.Audio, "KindMediaBrush" },
        { FileKind.Code, "KindCodeBrush" },
        { FileKind.Other, "KindOtherBrush" },
    };

    [Theory]
    [MemberData(nameof(Expected))]
    public void EveryKind_MapsToItsTokenBrush(FileKind kind, string key)
        => Assert.Equal(key, FileKindBrushConverter.ResourceKeyFor(kind));

    [Fact]
    public void TheExpectedTable_CoversEveryValueOfTheEnum()
    {
        var covered = Expected.Select(row => (FileKind)row[0]).ToHashSet();

        Assert.Equal(Enum.GetValues<FileKind>().OrderBy(kind => kind), covered.OrderBy(kind => kind));
    }

    [Fact]
    public void EveryBrushItNames_IsDefinedInBothThemeDictionaries()
    {
        var app = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MyPersonalDrive", "App.axaml"));
        var keys = Enum.GetValues<FileKind>().Select(FileKindBrushConverter.ResourceKeyFor).Append("KindFolderFillBrush").Distinct();

        foreach (var theme in new[] { "Light", "Dark" })
        {
            var body = Regex.Match(app, $@"<ResourceDictionary x:Key=""{theme}"">(?<body>.*?)</ResourceDictionary>", RegexOptions.Singleline).Groups["body"].Value;
            foreach (var key in keys)
            {
                Assert.True(body.Contains($"x:Key=\"{key}\"", StringComparison.Ordinal), $"{key} is missing from the {theme} theme dictionary.");
            }
        }
    }

    [Fact]
    public void WithoutAnApplication_ItDrawsNothingRatherThanThrowing()
    {
        // Application.Current is null in this test host, as it is at design time.
        Assert.Null(FileKindBrushConverter.Instance.Convert(FileKind.Pdf, typeof(object), null, CultureInfo.InvariantCulture));
        Assert.Null(FileKindBrushConverter.Instance.Convert([FileKind.Pdf, null], typeof(object), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheFillIsOnlyForFolders()
    {
        Assert.Null(FileKindBrushConverter.Instance.Convert(FileKind.Pdf, typeof(object), "fill", CultureInfo.InvariantCulture));
    }

    [Fact]
    public void FileSizeText_IsTheCompactForm_AndEmptyWhenUnknown()
    {
        Assert.Equal("1.2 MB", FileSizeTextConverter.Instance.Convert(1_258_291L, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Null(FileSizeTextConverter.Instance.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));
    }
}
