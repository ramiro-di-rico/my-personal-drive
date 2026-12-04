using System.Text.Json;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>docs/PLAN-CLOUD-PROVIDERS.md §9.2: the <c>Dropbox-API-Arg</c> header must be one line of ASCII, and <c>client_modified</c> has one format.</summary>
public class DropboxApiArgTests
{
    private static string Header(string path)
        => DropboxApiArg.ToHeaderValue(new DropboxPathRequest { Path = path }, AppJsonContext.Default.DropboxPathRequest);

    [Fact]
    public void AnOrdinaryPath_IsPlainCompactJson()
        => Assert.Equal("{\"path\":\"/Documents/a.txt\"}", Header("/Documents/a.txt"));

    [Fact]
    public void ANonAsciiName_IsEscaped_SoTheHeaderStaysAscii()
    {
        var header = Header("/Café.txt");

        Assert.All(header, c => Assert.True(c <= '~', $"U+{(int)c:X4} reached the header unescaped"));
        Assert.Contains("\\u00", header, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/Café.txt", JsonDocument.Parse(header).RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void ACharacterOutsideTheBasicMultilingualPlane_IsEscapedAsASurrogatePair()
    {
        const string Name = "/party \U0001F600.txt";

        var header = Header(Name);

        Assert.All(header, c => Assert.True(c <= '~'));
        Assert.Contains("\\ud83d\\ude00", header, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Name, JsonDocument.Parse(header).RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void TheDeleteCharacter_IsEscaped()
    {
        var header = Header("/a\u007Fb");

        Assert.DoesNotContain('\u007F', header);
        Assert.Contains("\\u007f", header, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/a\u007Fb", JsonDocument.Parse(header).RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void ABackslashAndAQuote_KeepTheirJsonEscapes_AndAreNotEscapedTwice()
    {
        const string Name = "/a\\b\"c";

        var header = Header(Name);

        Assert.Equal(Name, JsonDocument.Parse(header).RootElement.GetProperty("path").GetString());
        Assert.DoesNotContain("\\\\\\\\", header);
    }

    [Fact]
    public void TheEscaper_DoesItsOwnWork_WhateverTheJsonWriterAlreadyEscaped()
    {
        // Raw characters straight into the escaper, so this holds even if the JSON writer's encoder changes.
        var escaped = DropboxApiArg.EscapeForHeader("{\"a\":\"\u00e9\u007f\U0001F600~\"}");

        Assert.Equal("{\"a\":\"\\u00e9\\u007f\\ud83d\\ude00~\"}", escaped);
    }

    [Fact]
    public void TheHeader_IsOneLine_EvenThoughTheAppsJsonContextWritesIndentedJson()
    {
        var arg = new DropboxCommitInfo { Path = "/a.txt", ClientModified = "2026-12-04T10:00:00Z" };

        var header = DropboxApiArg.ToHeaderValue(arg, AppJsonContext.Default.DropboxCommitInfo);

        Assert.DoesNotContain('\n', header);
        Assert.DoesNotContain('\r', header);
        Assert.DoesNotContain("  ", header);
    }

    [Fact]
    public void ACommitInfo_CarriesTheModeTheTimeAndTheMuteFlag()
    {
        var arg = new DropboxCommitInfo
        {
            Path = "/a.txt",
            Mode = new DropboxTagged { Tag = "overwrite" },
            AutoRename = true,
            ClientModified = "2026-12-04T10:00:00Z",
        };

        using var document = JsonDocument.Parse(DropboxApiArg.ToHeaderValue(arg, AppJsonContext.Default.DropboxCommitInfo));
        var root = document.RootElement;

        Assert.Equal("/a.txt", root.GetProperty("path").GetString());
        Assert.Equal("overwrite", root.GetProperty("mode").GetProperty(".tag").GetString());
        Assert.True(root.GetProperty("autorename").GetBoolean());
        Assert.Equal("2026-12-04T10:00:00Z", root.GetProperty("client_modified").GetString());
        Assert.True(root.GetProperty("mute").GetBoolean());
    }

    [Fact]
    public void ACommitInfoWithoutATime_LeavesClientModifiedOut()
    {
        using var document = JsonDocument.Parse(DropboxApiArg.ToHeaderValue(new DropboxCommitInfo { Path = "/a.txt" }, AppJsonContext.Default.DropboxCommitInfo));

        Assert.False(document.RootElement.TryGetProperty("client_modified", out _));
    }

    [Theory]
    [InlineData("2015-05-12T15:50:38+00:00", "2015-05-12T15:50:38Z")]
    [InlineData("2015-05-12T17:50:38+02:00", "2015-05-12T15:50:38Z")]
    [InlineData("2015-05-12T10:50:38-05:00", "2015-05-12T15:50:38Z")]
    [InlineData("2015-05-12T15:50:38.987+00:00", "2015-05-12T15:50:38Z")]
    public void FormatTimestamp_IsUtcWholeSecondsWithALiteralZ(string input, string expected)
        => Assert.Equal(expected, DropboxApiArg.FormatTimestamp(DateTimeOffset.Parse(input, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void FormatTimestamp_IsNotAffectedByTheCurrentCulture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
            Assert.Equal("2015-05-12T15:50:38Z", DropboxApiArg.FormatTimestamp(new DateTimeOffset(2015, 5, 12, 15, 50, 38, TimeSpan.Zero)));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }
}
