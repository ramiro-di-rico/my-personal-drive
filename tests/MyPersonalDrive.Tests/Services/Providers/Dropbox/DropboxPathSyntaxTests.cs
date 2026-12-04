using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>docs/PLAN-CLOUD-PROVIDERS.md §9.3 (D3): path building, the two roots, comparison and the documented name list.</summary>
public class DropboxPathSyntaxTests
{
    private readonly DropboxPathSyntax _sut = new();

    [Theory]
    [InlineData("/", "notes.txt", "/notes.txt")]
    [InlineData("", "notes.txt", "/notes.txt")]
    [InlineData("/Documents", "notes.txt", "/Documents/notes.txt")]
    [InlineData("/Documents/2026", "a b.txt", "/Documents/2026/a b.txt")]
    public void Combine_JoinsWithASlash_AtTheRootAndBelowIt(string parent, string name, string expected)
        => Assert.Equal(expected, _sut.Combine(parent, name));

    [Fact]
    public void Combine_DoesNotEscapeAnything()
        => Assert.Equal("/a/Café 100% [x].txt", _sut.Combine("/a", "Café 100% [x].txt"));

    [Theory]
    [InlineData("/", "")]
    [InlineData("", "")]
    [InlineData("//", "")]
    [InlineData("/Documents", "/Documents")]
    [InlineData("/Documents/", "/Documents")]
    [InlineData("Documents", "/Documents")]
    [InlineData("/Documents/2026/a.txt", "/Documents/2026/a.txt")]
    public void ToApiPath_MapsTheAppsRootToTheApisEmptyRoot(string appPath, string expected)
        => Assert.Equal(expected, DropboxPathSyntax.ToApiPath(appPath));

    [Fact]
    public void Comparison_IsCaseInsensitive()
    {
        Assert.Equal(StringComparison.OrdinalIgnoreCase, _sut.Comparison);
        Assert.True(string.Equals("Photo.JPG", "photo.jpg", _sut.Comparison));
    }

    [Fact]
    public void TwoSiblingsWithTheSameName_AreNotAllowed()
        => Assert.False(((IProviderPathSyntax)_sut).AllowsDuplicateNamesInSameParent);

    [Fact]
    public void IsRemoteNameMappableLocally_OnlyRejectsASlash()
    {
        Assert.False(_sut.IsRemoteNameMappableLocally("a/b"));
        Assert.True(_sut.IsRemoteNameMappableLocally("a:b*c?d"));
    }

    [Theory]
    [InlineData("report.docx")]
    [InlineData("2026 plan.txt")]
    [InlineData("Café.txt")]
    [InlineData("a:b*c?d.txt")]
    [InlineData(" leading-space.txt")]
    [InlineData("CON")]
    public void IsLocalNameMappableRemotely_AcceptsEverythingOutsideTheDocumentedList(string name)
        => Assert.True(_sut.IsLocalNameMappableRemotely(name));

    [Theory]
    [InlineData("desktop.ini")]
    [InlineData("Desktop.INI")]
    [InlineData("thumbs.db")]
    [InlineData("Thumbs.db")]
    [InlineData(".DS_Store")]
    [InlineData("Icon\r")]
    [InlineData(".dropbox")]
    [InlineData(".dropbox.attr")]
    public void IsLocalNameMappableRemotely_RejectsTheFilesDropboxNeverSyncs(string name)
        => Assert.False(_sut.IsLocalNameMappableRemotely(name));

    [Theory]
    [InlineData("trailing-space.txt ")]
    [InlineData("trailing-dot.")]
    [InlineData("")]
    [InlineData("a/b")]
    public void IsLocalNameMappableRemotely_RejectsATrailingSpaceOrDot_AnEmptyNameAndASlash(string name)
        => Assert.False(_sut.IsLocalNameMappableRemotely(name));
}
