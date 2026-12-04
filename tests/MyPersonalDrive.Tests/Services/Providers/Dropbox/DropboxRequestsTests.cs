using System.Text.Json;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>
/// The DTOs read and write Dropbox's JSON through <see cref="AppJsonContext"/>, the only way that works under Native AOT.
/// The sample bodies follow the API spec's own examples and are <b>unverified against a live account</b> (§9 provenance)
/// until P11.7 records a real listing in Appendix A3.
/// </summary>
public class DropboxRequestsTests
{
    private const string ListingPage = """
        {
          "entries": [
            { ".tag": "folder", "name": "Photos", "path_lower": "/photos", "path_display": "/Photos", "id": "id:a4ayc_80_OEAAAAAAAAAAXz",
              "sharing_info": { "read_only": false, "parent_shared_folder_id": "84528192421", "traverse_only": false, "no_access": false } },
            { ".tag": "file", "name": "Prime_Numbers.txt", "path_lower": "/homework/math/prime_numbers.txt", "path_display": "/Homework/math/Prime_Numbers.txt",
              "id": "id:a4ayc_80_OEAAAAAAAAAAXw", "client_modified": "2015-05-12T15:50:38Z", "server_modified": "2015-05-12T15:50:38Z",
              "rev": "a1c10ce0dd78", "size": 7212, "is_downloadable": true,
              "content_hash": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" },
            { ".tag": "file", "name": "plan.paper", "id": "id:paper1", "client_modified": "2015-05-12T15:50:38Z", "size": 0, "is_downloadable": false }
          ],
          "cursor": "ZtkX9_EHj3x7PMkVuFIhwKYXEpwpLwyxp9vMKomUhllil9q7eWiAu",
          "has_more": true
        }
        """;

    [Fact]
    public void AListingPage_ReadsEntriesTheCursorAndHasMore()
    {
        var page = JsonSerializer.Deserialize(ListingPage, AppJsonContext.Default.DropboxListFolderResult)!;

        Assert.True(page.HasMore);
        Assert.StartsWith("ZtkX9_", page.Cursor);
        Assert.Equal(["folder", "file", "file"], page.Entries.Select(e => e.Tag));
    }

    [Fact]
    public void AFile_ReadsItsIdSizeHashAndTheClientsModifiedTime()
    {
        var file = JsonSerializer.Deserialize(ListingPage, AppJsonContext.Default.DropboxListFolderResult)!.Entries[1];

        Assert.Equal("Prime_Numbers.txt", file.Name);
        Assert.Equal("id:a4ayc_80_OEAAAAAAAAAAXw", file.Id);
        Assert.Equal(7212, file.Size);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", file.ContentHash);
        Assert.Equal(new DateTimeOffset(2015, 5, 12, 15, 50, 38, TimeSpan.Zero), file.ClientModified);
        Assert.True(file.IsDownloadable);
    }

    [Fact]
    public void AFolder_HasNoSizeHashOrModifiedTime_AndSharingInfoMarksItShared()
    {
        var folder = JsonSerializer.Deserialize(ListingPage, AppJsonContext.Default.DropboxListFolderResult)!.Entries[0];

        Assert.Null(folder.Size);
        Assert.Null(folder.ContentHash);
        Assert.Null(folder.ClientModified);
        Assert.NotNull(folder.SharingInfo);
    }

    [Fact]
    public void ACloudDocument_IsNotDownloadable_AndAnOrdinaryFileHasNoSharingInfo()
    {
        var entries = JsonSerializer.Deserialize(ListingPage, AppJsonContext.Default.DropboxListFolderResult)!.Entries;

        Assert.False(entries[2].IsDownloadable);
        Assert.Null(entries[1].SharingInfo);
    }

    [Fact]
    public void AnEntryWithFieldsTheAppDoesNotKnow_StillReads()
    {
        const string Json = """{ ".tag": "file", "name": "a", "id": "id:1", "rev": "x", "symlink_info": { "target": "/b" }, "future_field": [1, 2] }""";

        var entry = JsonSerializer.Deserialize(Json, AppJsonContext.Default.DropboxMetadata)!;

        Assert.Equal("a", entry.Name);
    }

    [Fact]
    public void AListFolderRequest_AsksForTheLargestPageAndForNonDownloadableFiles()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new DropboxListFolderRequest { Path = "" }, AppJsonContext.Default.DropboxListFolderRequest));
        var root = document.RootElement;

        Assert.Equal("", root.GetProperty("path").GetString());
        Assert.False(root.GetProperty("recursive").GetBoolean());
        Assert.Equal(2000, root.GetProperty("limit").GetInt32());
        Assert.True(root.GetProperty("include_non_downloadable_files").GetBoolean());
    }

    [Fact]
    public void ARelocationRequest_UsesDropboxsFieldNames()
    {
        var json = JsonSerializer.Serialize(new DropboxRelocationRequest { FromPath = "/a", ToPath = "/b" }, AppJsonContext.Default.DropboxRelocationRequest);
        using var document = JsonDocument.Parse(json);

        Assert.Equal("/a", document.RootElement.GetProperty("from_path").GetString());
        Assert.Equal("/b", document.RootElement.GetProperty("to_path").GetString());
        Assert.False(document.RootElement.GetProperty("autorename").GetBoolean());
    }

    [Fact]
    public void AThumbnailArg_NamesItsTargetAsAPathResource_AndTakesVoidUnionsAsStrings()
    {
        var arg = new DropboxThumbnailArg { Resource = new DropboxPathResource { Path = "/a.jpg" } };
        using var document = JsonDocument.Parse(DropboxApiArg.ToHeaderValue(arg, AppJsonContext.Default.DropboxThumbnailArg));
        var root = document.RootElement;

        Assert.Equal("path", root.GetProperty("resource").GetProperty(".tag").GetString());
        Assert.Equal("/a.jpg", root.GetProperty("resource").GetProperty("path").GetString());
        Assert.Equal("jpeg", root.GetProperty("format").GetString());
        Assert.Equal("w640h480", root.GetProperty("size").GetString());
        Assert.Equal("bestfit", root.GetProperty("mode").GetString());
    }

    [Fact]
    public void AnUploadSessionFinishArg_NestsTheCursorAndTheCommit()
    {
        var arg = new DropboxUploadSessionFinishArg
        {
            Cursor = new DropboxUploadSessionCursor { SessionId = "AAAA", Offset = 9437307 },
            Commit = new DropboxCommitInfo { Path = "/big.bin", ClientModified = "2026-12-04T10:00:00Z" },
        };
        using var document = JsonDocument.Parse(DropboxApiArg.ToHeaderValue(arg, AppJsonContext.Default.DropboxUploadSessionFinishArg));
        var root = document.RootElement;

        Assert.Equal("AAAA", root.GetProperty("cursor").GetProperty("session_id").GetString());
        Assert.Equal(9437307, root.GetProperty("cursor").GetProperty("offset").GetInt64());
        Assert.Equal("/big.bin", root.GetProperty("commit").GetProperty("path").GetString());
    }

    [Fact]
    public void SpaceUsage_ReadsAnIndividualAllocation()
    {
        const string Json = """{ "used": 314159265, "allocation": { ".tag": "individual", "allocated": 10000000000 } }""";

        var usage = JsonSerializer.Deserialize(Json, AppJsonContext.Default.DropboxSpaceUsage)!;

        Assert.Equal(314159265, usage.Used);
        Assert.Equal("individual", usage.Allocation!.Tag);
        Assert.Equal(10000000000, usage.Allocation.Allocated);
    }

    [Fact]
    public void SpaceUsage_ReadsATeamAllocationAndIgnoresItsExtraFields()
    {
        const string Json = """{ "used": 5, "allocation": { ".tag": "team", "used": 100, "allocated": 2000, "user_within_team_space_allocated": 0 } }""";

        var usage = JsonSerializer.Deserialize(Json, AppJsonContext.Default.DropboxSpaceUsage)!;

        Assert.Equal("team", usage.Allocation!.Tag);
        Assert.Equal(2000, usage.Allocation.Allocated);
    }

    [Fact]
    public void TheAccount_ReadsItsEmail_AndAnUploadSessionStartReadsItsId()
    {
        var account = JsonSerializer.Deserialize("""{ "account_id": "dbid:AAH4f99T0taONIb", "email": "me@example.com", "name": { "display_name": "Me" } }""", AppJsonContext.Default.DropboxAccount)!;
        var session = JsonSerializer.Deserialize("""{ "session_id": "1234faaf0678bcde" }""", AppJsonContext.Default.DropboxUploadSessionStartResult)!;

        Assert.Equal("me@example.com", account.Email);
        Assert.Equal("dbid:AAH4f99T0taONIb", account.AccountId);
        Assert.Equal("1234faaf0678bcde", session.SessionId);
    }
}
