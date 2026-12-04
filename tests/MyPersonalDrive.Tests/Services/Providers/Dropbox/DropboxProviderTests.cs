using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>The facade and its capabilities: every value of docs/PLAN-CLOUD-PROVIDERS.md §9.6, and what the provider does not have.</summary>
public class DropboxProviderTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.DropboxProvider").FullName;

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

    private DropboxProvider Build()
    {
        var authenticator = new DropboxAuthenticator("app-key", new DropboxTokenStore(_tempDir));
        return new DropboxProvider(authenticator, new DropboxHttpClient(authenticator, new HttpClient()));
    }

    [Fact]
    public void ItIsDropbox()
    {
        var sut = Build();

        Assert.Equal(ProviderId.Dropbox, sut.Id);
        Assert.Equal("Dropbox", sut.DisplayName);
    }

    [Fact]
    public void TheCapabilities_AreThoseOfThePlan()
    {
        var c = Build().Capabilities;

        Assert.Equal(RemoteHashAlgorithm.DropboxContentHash, c.RemoteHash);
        Assert.True(c.SupportsServerSideMove);
        Assert.True(c.SupportsServerSideCopy);
        Assert.False(c.CopyIsAsynchronous);
        Assert.False(c.SupportsBatchMove);
        Assert.False(c.SupportsDelta);
        Assert.False(c.RequiresRemoteViewInvalidation);
        Assert.Equal(8L * 1024 * 1024, c.MaxSingleShotUploadBytes);
        Assert.Equal(8 * 1024 * 1024, c.UploadChunkSizeBytes);
        Assert.Equal(4, c.MaxRecommendedConcurrency);
        Assert.True(c.UploadKeepsModificationTime);
        Assert.True(c.SupportsShareLinks);
        Assert.False(c.BatchesTransfers);
    }

    [Fact]
    public void TheUploadChunk_IsAMultipleOfTheHashBlock_AndMatchesWhatTheOperationsUse()
    {
        var c = Build().Capabilities;

        Assert.Equal(0, c.UploadChunkSizeBytes % DropboxContentHasher.BlockSize);
        Assert.Equal(DropboxOperations.UploadChunkBytes, c.UploadChunkSizeBytes);
        Assert.Equal(DropboxOperations.SingleShotMaxBytes, c.MaxSingleShotUploadBytes);
    }

    [Fact]
    public void TheHashAlgorithm_HasAHasher_SoLocalAndRemoteHashesAreComparable()
    {
        var hasher = ContentHashers.For(Build().Capabilities.RemoteHash);

        Assert.IsType<DropboxContentHasher>(hasher);
    }

    [Fact]
    public void ThereIsNoDeltaNoRemoteViewAndNoDiagnostics()
    {
        var sut = Build();

        Assert.Null(sut.DeltaSource);
        Assert.Null(sut.RemoteView);
        Assert.Null(sut.Diagnostics);
    }

    [Fact]
    public void TheOperationsAreOneObject_ForEveryRoleTheyPlay()
    {
        var sut = Build();

        Assert.IsType<DropboxOperations>(sut.Operations);
        Assert.Same(sut.Operations, sut.StorageUsage);
        Assert.Same(sut.Operations, sut.Thumbnails);
        Assert.IsType<DropboxPathSyntax>(sut.Paths);
        Assert.IsType<DropboxAuthenticator>(sut.Auth);
    }

    [Fact]
    public void Activity_FromTheClientAndTheAuthenticator_ReachesTheProvider()
    {
        var authenticator = new DropboxAuthenticator("app-key", new DropboxTokenStore(_tempDir));
        var http = new DropboxHttpClient(authenticator, new HttpClient());
        var sut = new DropboxProvider(authenticator, http);
        var seen = new List<ProviderActivity>();
        sut.Activity += (_, a) => seen.Add(a);

        // Sending with no stored token fails at the authenticator, after the client has announced the request.
        Assert.ThrowsAsync<DriveException>(() => http.SendAsync("probe", () => DropboxHttpClient.CreateRpc("users/get_space_usage"))).GetAwaiter().GetResult();

        Assert.Contains(seen, a => a.Kind == ActivityKind.Started && a.Label == "probe");
    }

    [Fact]
    public void ListingParseWarning_CanBeSubscribed_AndNothingRaisesIt()
    {
        var sut = Build();

        sut.ListingParseWarning += (_, _) => { };
        ((ICloudDriveProvider)sut).ListingParseWarning -= (_, _) => { };
    }
}

/// <summary>The per-provider switches in <see cref="AppSettings"/>: each has an arm for Dropbox, and none falls through to Proton's.</summary>
public class DropboxSettingsTests
{
    [Fact]
    public void Dropbox_HasItsOwnAuthenticatedFlag_NotProtons()
    {
        var settings = new AppSettings { IsAuthenticated = true };

        Assert.False(settings.IsProviderAuthenticated(ProviderId.Dropbox));

        settings.SetProviderAuthenticated(ProviderId.Dropbox, true);

        Assert.True(settings.IsDropboxAuthenticated);
        Assert.True(settings.IsProviderAuthenticated(ProviderId.Dropbox));
        settings.SetProviderAuthenticated(ProviderId.Dropbox, false);
        Assert.False(settings.IsDropboxAuthenticated);
        Assert.True(settings.IsAuthenticated); // Proton's flag was never touched
    }

    [Fact]
    public void Dropbox_HasItsOwnAccountLabel_NotProtons()
    {
        var settings = new AppSettings { ProtonAccountLabel = "proton@example.com" };

        settings.SetProviderAccountLabel(ProviderId.Dropbox, "me@dropbox.example");

        Assert.Equal("me@dropbox.example", settings.DropboxAccountLabel);
        Assert.Equal("me@dropbox.example", settings.ProviderAccountLabel(ProviderId.Dropbox));
        Assert.Equal("proton@example.com", settings.ProtonAccountLabel);
    }

    [Fact]
    public void EveryProviderInTheCatalog_MapsToItsOwnSettingsFields()
    {
        // The switches end in `_ => Proton's`, so a provider added without an arm would read and write Proton's fields.
        var settings = new AppSettings();
        foreach (var descriptor in new ProviderCatalog().Available.Where(d => d.Id != ProviderId.Proton))
        {
            settings.IsAuthenticated = false;

            settings.SetProviderAuthenticated(descriptor.Id, true);

            Assert.False(settings.IsAuthenticated, $"{descriptor.Id} wrote Proton's authenticated flag.");
            Assert.True(settings.IsProviderAuthenticated(descriptor.Id), $"{descriptor.Id} did not keep its own flag.");
            settings.SetProviderAuthenticated(descriptor.Id, false);
        }
    }

    [Fact]
    public void TheAppKey_RoundTripsThroughTheSettingsFile()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { DropboxAppKey = "key-123", IsDropboxAuthenticated = true, DropboxAccountLabel = "me@example.com" }, AppJsonContext.Default.AppSettings);

        var back = System.Text.Json.JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings)!;

        Assert.Equal("key-123", back.DropboxAppKey);
        Assert.True(back.IsDropboxAuthenticated);
        Assert.Equal("me@example.com", back.DropboxAccountLabel);
    }

    [Fact]
    public void ADropboxActiveProvider_ResolvesToDropbox_AndAnOlderFileWithoutItStillLoads()
    {
        Assert.Equal(ProviderId.Dropbox, new AppSettings { ActiveProvider = nameof(ProviderId.Dropbox) }.ActiveProviderOrDefault());

        var old = System.Text.Json.JsonSerializer.Deserialize("""{"ActiveProvider":"GoogleDrive","IsGoogleDriveAuthenticated":true}""", AppJsonContext.Default.AppSettings)!;
        Assert.Equal("", old.DropboxAppKey);
        Assert.False(old.IsDropboxAuthenticated);
    }
}
