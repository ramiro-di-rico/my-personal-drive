using System.Net;
using System.Text.Json;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>
/// The write side of <see cref="DropboxOperations"/> against a fake transport (docs/PLAN-CLOUD-PROVIDERS.md §9.5):
/// the four conflict strategies, the single-request and session uploads with their offsets, resuming after
/// <c>incorrect_offset</c>, the case-only rename and its undo, and the share-link fallbacks. Error bodies follow the
/// API spec; the live checks (RealDropboxWriteTests) replace them with captures where Appendix A3 records one.
/// </summary>
public class DropboxOperationsWriteTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Stamped = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly string _tempDir = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.DropboxOperationsWrite").FullName;
    private readonly FakeHttpMessageHandler _resource = new();
    private readonly FakeHttpMessageHandler _auth = new();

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

    private DropboxOperations Build()
    {
        var store = new DropboxTokenStore(Path.Combine(_tempDir, "token"));
        store.Save(new StoredDropboxToken { AccessToken = "token", RefreshToken = "refresh", ExpiresAt = Now.AddHours(1), AccountLabel = "me@example.com" });
        var authenticator = new DropboxAuthenticator("app-key", store, new HttpClient(_auth), new FakeTimeProvider(Now));
        return new DropboxOperations(new DropboxHttpClient(authenticator, new HttpClient(_resource)));
    }

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        return data;
    }

    private string LocalFile(string name, byte[] content)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, Stamped);
        return path;
    }

    private static HttpResponseMessage Ok(string body = "{}") => FakeHttpMessageHandler.Json(HttpStatusCode.OK, body);

    private const string Conflict = """{"error_summary":"path/conflict/file/..","error":{".tag":"path","path":{"reason":{".tag":"conflict","conflict":{".tag":"file"}},"upload_session_id":"AAAA"}}}""";

    private static string IncorrectOffset(long correct)
        => "{\"error_summary\":\"lookup_failed/incorrect_offset/..\",\"error\":{\".tag\":\"lookup_failed\",\"lookup_failed\":{\".tag\":\"incorrect_offset\",\"correct_offset\":" + correct + "}}}";

    private sealed record Seen(string Url, JsonElement Arg, byte[] Body, string? ContentType);

    /// <summary>Records every content request (its URL, its <c>Dropbox-API-Arg</c>, its body) and answers with <paramref name="reply"/>.</summary>
    private List<Seen> Record(string urlContains, Func<Seen, int, HttpResponseMessage>? reply = null)
    {
        var seen = new List<Seen>();
        _resource.When(request => request.RequestUri!.ToString().Contains(urlContains, StringComparison.Ordinal), request =>
        {
            var arg = JsonDocument.Parse(request.Headers.GetValues("Dropbox-API-Arg").Single()).RootElement.Clone();
            var one = new Seen(request.RequestUri!.ToString(), arg, request.Content?.ReadAsByteArrayAsync().Result ?? [], request.Content?.Headers.ContentType?.MediaType);
            seen.Add(one);
            return reply?.Invoke(one, seen.Count - 1) ?? Ok();
        });
        return seen;
    }

    private List<JsonElement> RecordRpc(string urlContains, Func<JsonElement, int, HttpResponseMessage>? reply = null)
    {
        var seen = new List<JsonElement>();
        _resource.When(request => request.RequestUri!.ToString().Contains(urlContains, StringComparison.Ordinal), request =>
        {
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.Clone();
            seen.Add(body);
            return reply?.Invoke(body, seen.Count - 1) ?? Ok();
        });
        return seen;
    }

    // ---- single-request upload ----

    [Fact]
    public async Task ASmallFile_IsOneUploadToTheContentHost_WithTheCommitInTheHeaderAndTheBytesInTheBody()
    {
        var local = LocalFile("a.txt", Pattern(1000));
        var seen = Record("content.dropboxapi.com/2/files/upload");

        await Build().UploadFilesAsync([local], "/Documents");

        var request = Assert.Single(seen);
        Assert.Equal("/Documents/a.txt", request.Arg.GetProperty("path").GetString());
        Assert.Equal("add", request.Arg.GetProperty("mode").GetProperty(".tag").GetString());
        Assert.False(request.Arg.GetProperty("autorename").GetBoolean());
        Assert.True(request.Arg.GetProperty("mute").GetBoolean());
        Assert.Equal("2020-01-02T03:04:05Z", request.Arg.GetProperty("client_modified").GetString());
        Assert.Equal(Pattern(1000), request.Body);
        Assert.Equal("application/octet-stream", request.ContentType);
    }

    [Fact]
    public async Task AnUploadToTheRoot_HasASingleLeadingSlash()
    {
        var local = LocalFile("a.txt", Pattern(10));
        var seen = Record("files/upload");

        await Build().UploadFilesAsync([local], "/");

        Assert.Equal("/a.txt", Assert.Single(seen).Arg.GetProperty("path").GetString());
    }

    [Theory]
    [InlineData(UploadConflictStrategy.None, "add", false)]
    [InlineData(UploadConflictStrategy.Skip, "add", false)]
    [InlineData(UploadConflictStrategy.Replace, "overwrite", false)]
    [InlineData(UploadConflictStrategy.KeepBoth, "add", true)]
    public async Task EachConflictStrategy_MapsToItsWriteModeAndAutorename(UploadConflictStrategy strategy, string mode, bool autorename)
    {
        var local = LocalFile("a.txt", Pattern(10));
        var seen = Record("files/upload");

        await Build().UploadFilesAsync([local], "/", strategy);

        var arg = Assert.Single(seen).Arg;
        Assert.Equal(mode, arg.GetProperty("mode").GetProperty(".tag").GetString());
        Assert.Equal(autorename, arg.GetProperty("autorename").GetBoolean());
    }

    [Fact]
    public async Task AConflict_WithNone_IsThrownAsAlreadyExists()
    {
        var local = LocalFile("a.txt", Pattern(10));
        Record("files/upload", (_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, Conflict));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().UploadFilesAsync([local], "/", UploadConflictStrategy.None));

        Assert.Equal(DriveErrorKind.AlreadyExists, ex.Kind);
    }

    [Fact]
    public async Task AConflict_WithSkip_IsSuccess()
    {
        var local = LocalFile("a.txt", Pattern(10));
        Record("files/upload", (_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, Conflict));

        await Build().UploadFilesAsync([local], "/", UploadConflictStrategy.Skip);
    }

    [Fact]
    public async Task AnotherFailure_WithSkip_IsStillThrown()
    {
        var local = LocalFile("a.txt", Pattern(10));
        Record("files/upload", (_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error":{".tag":"path","path":{"reason":{".tag":"insufficient_space"}}}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().UploadFilesAsync([local], "/", UploadConflictStrategy.Skip));

        Assert.Equal(DriveErrorKind.Quota, ex.Kind);
    }

    [Fact]
    public async Task SeveralFiles_AreUploadedInOrder_IntoOneFolder()
    {
        var first = LocalFile("one.txt", Pattern(10));
        var second = LocalFile("two.txt", Pattern(20));
        var seen = Record("files/upload");

        await Build().UploadFilesAsync([first, second], "/Docs");

        Assert.Equal(["/Docs/one.txt", "/Docs/two.txt"], seen.Select(s => s.Arg.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task AMissingLocalFile_FailsBeforeAnyRequest()
    {
        var seen = Record("files/upload");

        await Assert.ThrowsAsync<FileNotFoundException>(() => Build().UploadFilesAsync([Path.Combine(_tempDir, "nope.txt")], "/"));

        Assert.Empty(seen);
    }

    [Fact]
    public async Task A401OnUpload_RefreshesAndSendsTheWholeBodyAgain()
    {
        var local = LocalFile("a.txt", Pattern(5000));
        _auth.When(HttpMethod.Post, "oauth2/token", _ => Ok("""{"access_token":"refreshed","token_type":"bearer","expires_in":14400}"""));
        var seen = Record("files/upload", (_, index) => index == 0
            ? FakeHttpMessageHandler.Json(HttpStatusCode.Unauthorized, """{"error":{".tag":"expired_access_token"},"error_summary":"expired_access_token/"}""")
            : Ok());

        await Build().UploadFilesAsync([local], "/");

        Assert.Equal(2, seen.Count);
        Assert.Equal(Pattern(5000), seen[0].Body);
        Assert.Equal(Pattern(5000), seen[1].Body);
    }

    [Fact]
    public async Task AFileOfExactly8MiB_IsOneRequest_AndOneByteMoreIsASession()
    {
        var exactly = LocalFile("exact.bin", Pattern(8 * MiB));
        var over = LocalFile("over.bin", Pattern((8 * MiB) + 1));
        var single = Record("files/upload?");
        var session = Record("files/upload_session/", (seen, _) => seen.Url.EndsWith("start", StringComparison.Ordinal) ? Ok("""{"session_id":"S1"}""") : Ok());
        _resource.When(request => request.RequestUri!.AbsolutePath.EndsWith("/files/upload", StringComparison.Ordinal), request =>
        {
            single.Add(new Seen(request.RequestUri!.ToString(), JsonDocument.Parse(request.Headers.GetValues("Dropbox-API-Arg").Single()).RootElement.Clone(), request.Content!.ReadAsByteArrayAsync().Result, null));
            return Ok();
        });

        await Build().UploadFilesAsync([exactly], "/");
        Assert.Single(single);
        Assert.Empty(session);

        await Build().UploadFilesAsync([over], "/");
        Assert.Single(single);
        Assert.Equal(2, session.Count); // start + finish
    }

    // ---- upload sessions ----

    private async Task<List<Seen>> RunSessionAsync(int length, Func<Seen, int, HttpResponseMessage>? reply = null)
    {
        var local = LocalFile("big.bin", Pattern(length));
        var seen = Record("files/upload_session/", reply ?? ((request, _) => request.Url.EndsWith("start", StringComparison.Ordinal) ? Ok("""{"session_id":"S1"}""") : Ok()));
        await Build().UploadFilesAsync([local], "/Docs");
        return seen;
    }

    [Fact]
    public async Task NineMiBAndABit_IsAStartAndAFinish_WithoutAnAppend()
    {
        var length = (9 * MiB) + 123; // the file live vector (c) uploads
        var seen = await RunSessionAsync(length);

        Assert.Equal(2, seen.Count);
        Assert.EndsWith("upload_session/start", seen[0].Url);
        Assert.Equal(8 * MiB, seen[0].Body.Length);
        Assert.False(seen[0].Arg.GetProperty("close").GetBoolean());
        Assert.EndsWith("upload_session/finish", seen[1].Url);
        Assert.Equal("S1", seen[1].Arg.GetProperty("cursor").GetProperty("session_id").GetString());
        Assert.Equal(8 * MiB, seen[1].Arg.GetProperty("cursor").GetProperty("offset").GetInt64());
        Assert.Equal(MiB + 123, seen[1].Body.Length);
        Assert.Equal("/Docs/big.bin", seen[1].Arg.GetProperty("commit").GetProperty("path").GetString());
        Assert.Equal("2020-01-02T03:04:05Z", seen[1].Arg.GetProperty("commit").GetProperty("client_modified").GetString());
        Assert.Equal(Pattern(length), seen[0].Body.Concat(seen[1].Body).ToArray());
    }

    [Fact]
    public async Task ThreeChunks_AreAStartAnAppendAndAFinish_WithTheRightOffsets()
    {
        var length = (18 * MiB) + 1;
        var seen = await RunSessionAsync(length);

        Assert.Equal(3, seen.Count);
        Assert.EndsWith("upload_session/start", seen[0].Url);
        Assert.EndsWith("upload_session/append_v2", seen[1].Url);
        Assert.Equal(8 * MiB, seen[1].Arg.GetProperty("cursor").GetProperty("offset").GetInt64());
        Assert.False(seen[1].Arg.GetProperty("close").GetBoolean());
        Assert.EndsWith("upload_session/finish", seen[2].Url);
        Assert.Equal(16 * MiB, seen[2].Arg.GetProperty("cursor").GetProperty("offset").GetInt64());
        Assert.Equal([8 * MiB, 8 * MiB, (2 * MiB) + 1], seen.Select(s => s.Body.Length));
        Assert.Equal(Pattern(length), seen.SelectMany(s => s.Body).ToArray());
        Assert.All(seen, s => Assert.Equal("application/octet-stream", s.ContentType));
    }

    [Fact]
    public async Task EveryChunkBut_TheLast_IsAMultipleOfFourMiB()
    {
        var seen = await RunSessionAsync((26 * MiB) + 5);

        Assert.All(seen.Take(seen.Count - 1), s => Assert.Equal(0, s.Body.Length % (4 * MiB)));
    }

    [Fact]
    public async Task AnIncorrectOffset_ResumesFromTheOffsetDropboxNames()
    {
        var length = (18 * MiB) + 1;
        var content = Pattern(length);
        var calls = 0;
        var seen = await RunSessionAsync(length, (request, _) =>
        {
            if (request.Url.EndsWith("start", StringComparison.Ordinal))
            {
                return Ok("""{"session_id":"S1"}""");
            }

            // The first append is refused: the server only has 4 MiB.
            return request.Url.EndsWith("append_v2", StringComparison.Ordinal) && calls++ == 0
                ? FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, IncorrectOffset(4 * MiB))
                : Ok();
        });

        var appends = seen.Where(s => s.Url.EndsWith("append_v2", StringComparison.Ordinal)).ToList();
        Assert.Equal(8 * MiB, appends[0].Arg.GetProperty("cursor").GetProperty("offset").GetInt64());
        Assert.Equal(4 * MiB, appends[1].Arg.GetProperty("cursor").GetProperty("offset").GetInt64());
        Assert.Equal(content[(4 * MiB)..(12 * MiB)], appends[1].Body);
        var finish = seen.Last();
        Assert.EndsWith("finish", finish.Url);
        Assert.Equal(content[^finish.Body.Length..], finish.Body);
    }

    [Fact]
    public async Task ResumingStopsAfterThreeTries()
    {
        var local = LocalFile("big.bin", Pattern((18 * MiB) + 1));
        var refusals = 0;
        var seen = Record("files/upload_session/", (request, _) =>
        {
            if (request.Url.EndsWith("start", StringComparison.Ordinal))
            {
                return Ok("""{"session_id":"S1"}""");
            }

            // Each refusal names a different offset than the one just sent, so every one is a fresh resume.
            var named = refusals++ % 2 == 0 ? 4 * MiB : 0;
            return FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, IncorrectOffset(named));
        });

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().UploadFilesAsync([local], "/"));

        Assert.Equal(DriveErrorKind.Unknown, ex.Kind);
        Assert.Equal(1 + 4, seen.Count); // the start, the first try and three resumes
    }

    [Fact]
    public async Task AnIncorrectOffset_ThatNamesTheOffsetAlreadySent_IsNotRetriedForever()
    {
        var local = LocalFile("big.bin", Pattern((18 * MiB) + 1));
        var seen = Record("files/upload_session/", (request, _) =>
            request.Url.EndsWith("start", StringComparison.Ordinal)
                ? Ok("""{"session_id":"S1"}""")
                : FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, IncorrectOffset(8 * MiB)));

        await Assert.ThrowsAsync<DriveException>(() => Build().UploadFilesAsync([local], "/"));

        Assert.Equal(2, seen.Count); // the start and one refused append, no retry
    }

    [Fact]
    public async Task AnotherSessionError_IsThrownAtOnce()
    {
        var local = LocalFile("big.bin", Pattern((18 * MiB) + 1));
        var seen = Record("files/upload_session/", (request, _) =>
            request.Url.EndsWith("start", StringComparison.Ordinal)
                ? Ok("""{"session_id":"S1"}""")
                : FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error":{".tag":"path","path":{"reason":{".tag":"insufficient_space"}}}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().UploadFilesAsync([local], "/"));

        Assert.Equal(DriveErrorKind.Quota, ex.Kind);
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public async Task AFinishConflict_WithSkip_IsSuccess()
    {
        var local = LocalFile("big.bin", Pattern((9 * MiB) + 1));
        Record("files/upload_session/", (request, _) =>
            request.Url.EndsWith("start", StringComparison.Ordinal) ? Ok("""{"session_id":"S1"}""") : FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, Conflict));

        await Build().UploadFilesAsync([local], "/", UploadConflictStrategy.Skip);
    }

    [Fact]
    public async Task ASessionStartWithNoId_IsAnUnknownError()
    {
        var local = LocalFile("big.bin", Pattern((9 * MiB) + 1));
        Record("files/upload_session/start", (_, _) => Ok("{}"));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().UploadFilesAsync([local], "/"));

        Assert.Equal(DriveErrorKind.Unknown, ex.Kind);
    }

    [Theory]
    [InlineData("""{"error":{".tag":"lookup_failed","lookup_failed":{".tag":"incorrect_offset","correct_offset":4194304}}}""", true, 4194304L)]
    [InlineData("""{"error":{".tag":"incorrect_offset","correct_offset":0}}""", true, 0L)]
    [InlineData("""{"error":{".tag":"path"}}""", false, 0L)]
    [InlineData("""{"error":{"correct_offset":"soon"}}""", false, 0L)]
    [InlineData("not json", false, 0L)]
    [InlineData("", false, 0L)]
    public void TryReadCorrectOffset_FindsItWhereverTheUnionNestsIt(string body, bool found, long offset)
    {
        Assert.Equal(found, DropboxOperations.TryReadCorrectOffset(body, out var correct));
        Assert.Equal(offset, correct);
    }

    // ---- batch upload ----

    [Fact]
    public async Task ABatch_ReportsEachFile_AConflictIsOneFilesFailureNotTheBatchs()
    {
        var first = LocalFile("one.txt", Pattern(10));
        var second = LocalFile("two.txt", Pattern(10));
        Record("files/upload", (seen, _) => seen.Arg.GetProperty("path").GetString()!.EndsWith("one.txt", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, Conflict)
            : Ok());

        var results = await ((IDriveOperations)Build()).UploadBatchAsync([first, second], "/");

        Assert.NotNull(results[0].Error);
        Assert.Null(results[1].Error);
    }

    [Fact]
    public void DropboxOperations_IsADriveOperationsAStorageSourceAndAThumbnailSource()
    {
        var sut = Build();

        Assert.IsAssignableFrom<IDriveOperations>(sut);
        Assert.IsAssignableFrom<IStorageUsageSource>(sut);
        Assert.IsAssignableFrom<IThumbnailSource>(sut);
    }

    // ---- trash, folders, rename, move, copy ----

    [Fact]
    public async Task Trash_IsDeleteV2_OnTheApiHost()
    {
        var seen = RecordRpc("api.dropboxapi.com/2/files/delete_v2");

        await Build().TrashItemAsync("/Docs/old.txt");

        Assert.Equal("/Docs/old.txt", Assert.Single(seen).GetProperty("path").GetString());
    }

    [Fact]
    public async Task CreateFolder_PostsTheFullPath_WithoutAutorename_AndAConflictIsAlreadyExists()
    {
        var seen = RecordRpc("files/create_folder_v2", (_, index) => index == 0
            ? Ok()
            : FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error_summary":"path/conflict/folder/..","error":{".tag":"path","path":{".tag":"conflict","conflict":{".tag":"folder"}}}}"""));
        var sut = Build();

        await sut.CreateFolderAsync("/Docs", "New");
        await sut.CreateFolderAsync("/", "Top").ContinueWith(_ => { });
        var ex = await Assert.ThrowsAsync<DriveException>(() => sut.CreateFolderAsync("/Docs", "New"));

        Assert.Equal("/Docs/New", seen[0].GetProperty("path").GetString());
        Assert.False(seen[0].GetProperty("autorename").GetBoolean());
        Assert.Equal("/Top", seen[1].GetProperty("path").GetString());
        Assert.Equal(DriveErrorKind.AlreadyExists, ex.Kind);
    }

    [Fact]
    public async Task Rename_IsOneMove_ToTheSameFolderUnderTheNewName()
    {
        var seen = RecordRpc("files/move_v2");

        await Build().RenameItemAsync("/Docs/old.txt", "new.txt");

        var move = Assert.Single(seen);
        Assert.Equal("/Docs/old.txt", move.GetProperty("from_path").GetString());
        Assert.Equal("/Docs/new.txt", move.GetProperty("to_path").GetString());
        Assert.False(move.GetProperty("autorename").GetBoolean());
    }

    [Fact]
    public async Task Rename_AtTheRoot_StaysAtTheRoot()
    {
        var seen = RecordRpc("files/move_v2");

        await Build().RenameItemAsync("/old.txt", "new.txt");

        Assert.Equal("/new.txt", Assert.Single(seen).GetProperty("to_path").GetString());
    }

    [Fact]
    public async Task Rename_ToTheSameName_DoesNothing()
    {
        var seen = RecordRpc("files/move_v2");

        await Build().RenameItemAsync("/Docs/a.txt", "a.txt");

        Assert.Empty(seen);
    }

    [Fact]
    public async Task ACaseOnlyRename_IsTwoMoves_ThroughATemporaryName()
    {
        var seen = RecordRpc("files/move_v2");

        await Build().RenameItemAsync("/Docs/photo.jpg", "Photo.jpg");

        Assert.Equal(2, seen.Count);
        var temporary = seen[0].GetProperty("to_path").GetString()!;
        Assert.Equal("/Docs/photo.jpg", seen[0].GetProperty("from_path").GetString());
        Assert.StartsWith("/Docs/photo.jpg.", temporary);
        Assert.EndsWith(".renaming", temporary);
        Assert.Equal(temporary, seen[1].GetProperty("from_path").GetString());
        Assert.Equal("/Docs/Photo.jpg", seen[1].GetProperty("to_path").GetString());
    }

    [Fact]
    public async Task ACaseOnlyRename_WhoseSecondMoveFails_UndoesTheFirst_AndThrowsTheSecondsError()
    {
        var seen = RecordRpc("files/move_v2", (_, index) => index == 1
            ? FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error_summary":"to/conflict/file/..","error":{".tag":"to","to":{".tag":"conflict","conflict":{".tag":"file"}}}}""")
            : Ok());

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().RenameItemAsync("/Docs/photo.jpg", "Photo.jpg"));

        Assert.Equal(DriveErrorKind.AlreadyExists, ex.Kind);
        Assert.Equal(3, seen.Count);
        Assert.Equal(seen[0].GetProperty("to_path").GetString(), seen[2].GetProperty("from_path").GetString());
        Assert.Equal("/Docs/photo.jpg", seen[2].GetProperty("to_path").GetString());
    }

    [Fact]
    public async Task ACaseOnlyRename_WhoseFirstMoveFails_StopsThere()
    {
        var seen = RecordRpc("files/move_v2", (_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error":{".tag":"from_lookup","from_lookup":{".tag":"not_found"}}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().RenameItemAsync("/Docs/photo.jpg", "Photo.jpg"));

        Assert.Equal(DriveErrorKind.NotFound, ex.Kind);
        Assert.Single(seen);
    }

    [Fact]
    public async Task Move_SendsOneMovePerItem_ToTheTargetUnderTheItemsOwnName()
    {
        var seen = RecordRpc("files/move_v2");

        await Build().MoveItemsAsync(["/a/one.txt", "/b/two.txt"], "/Target");

        Assert.Equal(["/Target/one.txt", "/Target/two.txt"], seen.Select(s => s.GetProperty("to_path").GetString()));
        Assert.Equal(["/a/one.txt", "/b/two.txt"], seen.Select(s => s.GetProperty("from_path").GetString()));
    }

    [Fact]
    public async Task Move_ToTheRoot_PutsTheItemAtTheRoot()
    {
        var seen = RecordRpc("files/move_v2");

        await Build().MoveItemAsync("/a/one.txt", "/");

        Assert.Equal("/one.txt", Assert.Single(seen).GetProperty("to_path").GetString());
    }

    [Fact]
    public async Task Move_OfAFolderIntoItself_IsInvalidArgument()
    {
        RecordRpc("files/move_v2", (_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error":{".tag":"cant_move_folder_into_itself"}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().MoveItemAsync("/a", "/a/b"));

        Assert.Equal(DriveErrorKind.InvalidArgument, ex.Kind);
    }

    [Fact]
    public async Task Copy_IsCopyV2_ToTheTargetUnderTheSourcesNameOrTheNewOne()
    {
        var seen = RecordRpc("api.dropboxapi.com/2/files/copy_v2");
        var sut = Build();

        await sut.CopyItemAsync("/a/one.txt", "/Target");
        await sut.CopyItemAsync("/a/one.txt", "/", "renamed.txt");

        Assert.Equal("/a/one.txt", seen[0].GetProperty("from_path").GetString());
        Assert.Equal("/Target/one.txt", seen[0].GetProperty("to_path").GetString());
        Assert.Equal("/renamed.txt", seen[1].GetProperty("to_path").GetString());
    }

    // ---- share links ----

    [Fact]
    public async Task ShareLink_ReturnsTheNewLinksUrl()
    {
        var seen = RecordRpc("sharing/create_shared_link_with_settings", (_, _) => Ok("""{".tag":"file","url":"https://www.dropbox.com/s/abc/a.txt?dl=0","name":"a.txt"}"""));

        var url = await Build().CreateShareLinkAsync("/Docs/a.txt");

        Assert.Equal("https://www.dropbox.com/s/abc/a.txt?dl=0", url);
        Assert.Equal("/Docs/a.txt", Assert.Single(seen).GetProperty("path").GetString());
    }

    [Fact]
    public async Task ShareLink_WhenOneExists_UsesTheMetadataUrlFromTheError()
    {
        RecordRpc("sharing/create_shared_link_with_settings", (_, _) => FakeHttpMessageHandler.Json(
            HttpStatusCode.Conflict,
            """{"error_summary":"shared_link_already_exists/..","error":{".tag":"shared_link_already_exists","shared_link_already_exists":{".tag":"metadata","metadata":{".tag":"file","url":"https://www.dropbox.com/s/old/a.txt?dl=0","name":"a.txt"}}}}"""));
        var listCalls = RecordRpc("sharing/list_shared_links");

        var url = await Build().CreateShareLinkAsync("/a.txt");

        Assert.Equal("https://www.dropbox.com/s/old/a.txt?dl=0", url);
        Assert.Empty(listCalls);
    }

    [Fact]
    public void TryReadUrl_ReadsTheUrlOutOfARealCapturedBody()
    {
        // Trimmed from the body Dropbox sent on 2026-12-04 (Appendix A3 #13): the url is inside metadata, with its \u0026 escape.
        const string Body = """{"error":{".tag":"shared_link_already_exists","shared_link_already_exists":{".tag":"metadata","metadata":{".tag":"file","name":"strategies.txt","link_permissions":{"can_revoke":true,"visibility_policies":[{"allowed":true,"policy":{".tag":"public"}}]},"url":"https://www.dropbox.com/scl/fi/abc/strategies.txt?rlkey=key\u0026dl=0"}}},"error_summary":"shared_link_already_exists/metadata/file/"}""";

        Assert.Equal("https://www.dropbox.com/scl/fi/abc/strategies.txt?rlkey=key&dl=0", DropboxOperations.TryReadUrl(Body));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"error":{".tag":"shared_link_already_exists","shared_link_already_exists":{".tag":"other"}}}""")]
    public void TryReadUrl_IsNullWhenThereIsNoUrl(string body)
        => Assert.Null(DropboxOperations.TryReadUrl(body));

    [Fact]
    public async Task ShareLink_WhenOneExistsButTheErrorHasNoUrl_AsksForTheExistingLinks()
    {
        RecordRpc("sharing/create_shared_link_with_settings", (_, _) => FakeHttpMessageHandler.Json(
            HttpStatusCode.Conflict,
            """{"error_summary":"shared_link_already_exists/..","error":{".tag":"shared_link_already_exists","shared_link_already_exists":{".tag":"other"}}}"""));
        var listCalls = RecordRpc("sharing/list_shared_links", (_, _) => Ok("""{"links":[{".tag":"file","url":"https://www.dropbox.com/s/listed/a.txt?dl=0"}],"has_more":false}"""));

        var url = await Build().CreateShareLinkAsync("/Docs/a.txt");

        Assert.Equal("https://www.dropbox.com/s/listed/a.txt?dl=0", url);
        var call = Assert.Single(listCalls);
        Assert.Equal("/Docs/a.txt", call.GetProperty("path").GetString());
        Assert.True(call.GetProperty("direct_only").GetBoolean());
    }

    [Fact]
    public async Task ShareLink_WhenOneExistsButCannotBeFound_ThrowsTheOriginalError()
    {
        RecordRpc("sharing/create_shared_link_with_settings", (_, _) => FakeHttpMessageHandler.Json(
            HttpStatusCode.Conflict,
            """{"error_summary":"shared_link_already_exists/..","error":{".tag":"shared_link_already_exists","shared_link_already_exists":{".tag":"other"}}}"""));
        RecordRpc("sharing/list_shared_links", (_, _) => Ok("""{"links":[],"has_more":false}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().CreateShareLinkAsync("/a.txt"));

        Assert.Contains("shared_link_already_exists", ex.Message);
    }

    [Fact]
    public async Task ShareLink_OfAMissingItem_IsNotFound()
    {
        RecordRpc("sharing/create_shared_link_with_settings", (_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error":{".tag":"path","path":{".tag":"not_found"}}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().CreateShareLinkAsync("/gone.txt"));

        Assert.Equal(DriveErrorKind.NotFound, ex.Kind);
    }
}
