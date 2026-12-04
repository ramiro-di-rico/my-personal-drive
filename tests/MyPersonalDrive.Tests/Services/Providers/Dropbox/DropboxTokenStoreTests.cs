using System.Globalization;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

public class DropboxTokenStoreTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.DropboxTokenStore").FullName;

    private string TokenPath => Path.Combine(_tempDir, "dropbox-token.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static StoredDropboxToken Token(string access = "access") => new()
    {
        AccessToken = access,
        RefreshToken = "refresh",
        ExpiresAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture),
        AccountLabel = "user@example.com",
    };

    [Fact]
    public void Load_WithNothingSaved_ReturnsNull()
        => Assert.Null(new DropboxTokenStore(_tempDir).Load());

    [Fact]
    public void Save_ThenLoad_RoundTrips()
    {
        var sut = new DropboxTokenStore(_tempDir);
        var token = Token();

        sut.Save(token);
        var loaded = sut.Load();

        Assert.NotNull(loaded);
        Assert.Equal(token.AccessToken, loaded.AccessToken);
        Assert.Equal(token.RefreshToken, loaded.RefreshToken);
        Assert.Equal(token.ExpiresAt, loaded.ExpiresAt);
        Assert.Equal(token.AccountLabel, loaded.AccountLabel);
    }

    [Fact]
    public void Save_WritesDropboxTokenJsonInTheBaseFolder()
    {
        new DropboxTokenStore(_tempDir).Save(Token());

        Assert.True(File.Exists(TokenPath));
    }

    [Fact]
    public void Save_RestrictsPermissionsToOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        new DropboxTokenStore(_tempDir).Save(Token());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(TokenPath));
    }

    [Fact]
    public void Save_OverAFileThatWasWorldReadable_LeavesItOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(TokenPath, "{}");
        File.SetUnixFileMode(TokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        new DropboxTokenStore(_tempDir).Save(Token());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(TokenPath));
    }

    [Fact]
    public void Save_LeavesNoTemporaryFileBehind_AndReplacesTheOldToken()
    {
        var sut = new DropboxTokenStore(_tempDir);

        sut.Save(Token("first"));
        sut.Save(Token("second"));

        Assert.Equal("second", sut.Load()!.AccessToken);
        Assert.Equal([TokenPath], Directory.GetFiles(_tempDir));
    }

    [Fact]
    public void Save_CreatesTheBaseFolderWhenItDoesNotExistYet()
    {
        var nested = Path.Combine(_tempDir, "not", "yet");

        new DropboxTokenStore(nested).Save(Token());

        Assert.NotNull(new DropboxTokenStore(nested).Load());
    }

    [Fact]
    public void Clear_RemovesTheFile()
    {
        var sut = new DropboxTokenStore(_tempDir);
        sut.Save(Token());

        sut.Clear();

        Assert.Null(sut.Load());
        Assert.False(File.Exists(TokenPath));
    }

    [Fact]
    public void Clear_WithNothingSaved_DoesNotThrow()
        => new DropboxTokenStore(_tempDir).Clear();

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("")]
    [InlineData("null")]
    public void Load_WithACorruptFile_DegradesToNullRatherThanThrowing(string content)
    {
        File.WriteAllText(TokenPath, content);

        Assert.Null(new DropboxTokenStore(_tempDir).Load());
    }
}
