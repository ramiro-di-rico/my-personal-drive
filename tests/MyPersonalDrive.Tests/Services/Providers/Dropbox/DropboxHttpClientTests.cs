using System.Net;
using System.Text.Json;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>
/// <see cref="DropboxHttpClient"/>: the two hosts, the argument header, a 401 forcing exactly one refresh and one
/// retry, a 429 waiting once, and a failure's body being classified before it is thrown
/// (docs/PLAN-CLOUD-PROVIDERS.md §9.2, §9.7). Waits are set to 0 s in the fixtures so the suite stays fast.
/// </summary>
public class DropboxHttpClientTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.DropboxHttpClient").FullName;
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

    private DropboxHttpClient Build()
    {
        var store = new DropboxTokenStore(_tempDir);
        store.Save(new StoredDropboxToken { AccessToken = "initial-token", RefreshToken = "refresh-token", ExpiresAt = Now.AddHours(1), AccountLabel = "me@example.com" });
        var authenticator = new DropboxAuthenticator("app-key", store, new HttpClient(_auth), new FakeTimeProvider(Now));
        return new DropboxHttpClient(authenticator, new HttpClient(_resource));
    }

    private static HttpResponseMessage Ok(string body = "{}") => FakeHttpMessageHandler.Json(HttpStatusCode.OK, body);

    [Fact]
    public void AnRpcRequest_GoesToTheApiHost_WithAJsonBody()
    {
        using var request = DropboxHttpClient.CreateRpc("files/list_folder", new DropboxListFolderRequest { Path = "/a" }, AppJsonContext.Default.DropboxListFolderRequest);

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.dropboxapi.com/2/files/list_folder", request.RequestUri!.ToString());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("/a", JsonDocument.Parse(request.Content.ReadAsStringAsync().Result).RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void AnRpcRequestWithNoArgument_HasNoBodyAndNoContentType()
    {
        using var request = DropboxHttpClient.CreateRpc("users/get_space_usage");

        Assert.Equal("https://api.dropboxapi.com/2/users/get_space_usage", request.RequestUri!.ToString());
        Assert.Null(request.Content);
    }

    [Fact]
    public void AContentRequest_GoesToTheContentHost_WithItsArgumentInAHeaderAndNoBodyForADownload()
    {
        using var request = DropboxHttpClient.CreateContent("files/download", new DropboxPathRequest { Path = "/Café.txt" }, AppJsonContext.Default.DropboxPathRequest);

        Assert.Equal("https://content.dropboxapi.com/2/files/download", request.RequestUri!.ToString());
        Assert.Null(request.Content);
        var header = Assert.Single(request.Headers.GetValues("Dropbox-API-Arg"));
        Assert.All(header, c => Assert.True(c <= '~'));
        Assert.Equal("/Café.txt", JsonDocument.Parse(header).RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void AnUploadRequest_SendsItsBytesAsOctetStream()
    {
        using var request = DropboxHttpClient.CreateContent("files/upload", new DropboxCommitInfo { Path = "/a.bin" }, AppJsonContext.Default.DropboxCommitInfo, new ByteArrayContent([1, 2, 3]));

        Assert.Equal("application/octet-stream", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal([1, 2, 3], request.Content.ReadAsByteArrayAsync().Result);
    }

    [Fact]
    public async Task SendAsync_AttachesTheBearerToken()
    {
        var client = Build();
        _resource.When(HttpMethod.Post, "files/list_folder", _ => Ok());

        using var response = await client.SendAsync("list", () => DropboxHttpClient.CreateRpc("files/list_folder", new DropboxListFolderRequest(), AppJsonContext.Default.DropboxListFolderRequest));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Bearer initial-token", Assert.Single(_resource.Requests).AuthorizationHeader);
    }

    [Fact]
    public async Task On401_ItRefreshesOnce_AndRetriesOnceWithTheNewToken()
    {
        var client = Build();
        var attempt = 0;
        _resource.When(HttpMethod.Post, "users/get_space_usage", _ =>
            ++attempt == 1
                ? FakeHttpMessageHandler.Json(HttpStatusCode.Unauthorized, """{"error_summary":"expired_access_token/.","error":{".tag":"expired_access_token"}}""")
                : Ok("""{"used":1}"""));
        _auth.When(HttpMethod.Post, "oauth2/token", _ => Ok("""{"access_token":"refreshed-token","token_type":"bearer","expires_in":14400}"""));

        using var response = await client.SendAsync("usage", () => DropboxHttpClient.CreateRpc("users/get_space_usage"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, attempt);
        Assert.Single(_auth.Requests, r => r.Url.Contains("oauth2/token", StringComparison.Ordinal));
        Assert.Equal("Bearer refreshed-token", _resource.Requests[1].AuthorizationHeader);
    }

    [Fact]
    public async Task TwoConsecutive401s_ThrowNotAuthenticated_InsteadOfLooping()
    {
        var client = Build();
        _resource.When(HttpMethod.Post, "users/get_space_usage", _ => FakeHttpMessageHandler.Json(HttpStatusCode.Unauthorized, """{"error_summary":"invalid_access_token/.","error":{".tag":"invalid_access_token"}}"""));
        _auth.When(HttpMethod.Post, "oauth2/token", _ => Ok("""{"access_token":"refreshed-token","token_type":"bearer","expires_in":14400}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => client.SendAsync("usage", () => DropboxHttpClient.CreateRpc("users/get_space_usage")));

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.Equal(2, _resource.Requests.Count);
    }

    [Fact]
    public async Task On429_ItWaitsOnceThenRetriesOnce_HonoringTheHeader()
    {
        var client = Build();
        var attempt = 0;
        _resource.When(HttpMethod.Post, "files/list_folder", _ =>
        {
            if (++attempt == 1)
            {
                var limited = FakeHttpMessageHandler.Json(HttpStatusCode.TooManyRequests, """{"error_summary":"too_many_requests/..","error":{"reason":{".tag":"too_many_requests"},"retry_after":300}}""");
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return limited;
            }

            return Ok();
        });

        using var response = await client.SendAsync("list", () => DropboxHttpClient.CreateRpc("files/list_folder", new DropboxListFolderRequest(), AppJsonContext.Default.DropboxListFolderRequest));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, attempt);
    }

    [Fact]
    public async Task On429_WithNoHeader_ItReadsTheWaitFromTheBody()
    {
        var client = Build();
        var attempt = 0;
        _resource.When(HttpMethod.Post, "files/list_folder", _ =>
            ++attempt == 1
                ? FakeHttpMessageHandler.Json(HttpStatusCode.TooManyRequests, """{"error_summary":"too_many_requests/..","error":{"reason":{".tag":"too_many_requests"},"retry_after":0}}""")
                : Ok());

        using var response = await client.SendAsync("list", () => DropboxHttpClient.CreateRpc("files/list_folder", new DropboxListFolderRequest(), AppJsonContext.Default.DropboxListFolderRequest));

        Assert.Equal(2, attempt);
    }

    [Fact]
    public async Task ASecond429_IsThrownAsRateLimited()
    {
        var client = Build();
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.TooManyRequests, """{"error":{"reason":{".tag":"too_many_write_operations"},"retry_after":0}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => client.SendAsync("list", () => DropboxHttpClient.CreateRpc("files/list_folder", new DropboxListFolderRequest(), AppJsonContext.Default.DropboxListFolderRequest)));

        Assert.Equal(DriveErrorKind.RateLimited, ex.Kind);
        Assert.Equal(2, _resource.Requests.Count);
    }

    [Fact]
    public async Task A409_IsClassifiedFromItsTags_AndKeepsItsBodyForTheCallerToRead()
    {
        var client = Build();
        const string Body = """{"error_summary":"path/not_found/..","error":{".tag":"path","path":{".tag":"not_found"}}}""";
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, Body));

        var ex = await Assert.ThrowsAsync<DriveException>(() => client.SendAsync("list", () => DropboxHttpClient.CreateRpc("files/list_folder", new DropboxListFolderRequest { Path = "/gone" }, AppJsonContext.Default.DropboxListFolderRequest)));

        Assert.Equal(DriveErrorKind.NotFound, ex.Kind);
        Assert.Equal(409, ex.ExitCode);
        Assert.Equal(Body, ex.Stderr);
        Assert.Equal("path/not_found/..", ex.Message);
        Assert.Single(_resource.Requests);
    }

    [Fact]
    public async Task A400WithAPlainTextBody_ShowsThatTextAsTheMessage()
    {
        var client = Build();
        _resource.When(HttpMethod.Post, "files/list_folder", _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("Error in call to API function \"files/list_folder\": bad path") });

        var ex = await Assert.ThrowsAsync<DriveException>(() => client.SendAsync("list", () => DropboxHttpClient.CreateRpc("files/list_folder", new DropboxListFolderRequest(), AppJsonContext.Default.DropboxListFolderRequest)));

        Assert.Equal(DriveErrorKind.InvalidArgument, ex.Kind);
        Assert.Contains("bad path", ex.Message);
    }

    [Fact]
    public async Task ATransportFailure_IsANetworkError()
    {
        var client = Build();
        _resource.When(_ => true, _ => throw new HttpRequestException("name resolution failed"));

        var ex = await Assert.ThrowsAsync<DriveException>(() => client.SendAsync("usage", () => DropboxHttpClient.CreateRpc("users/get_space_usage")));

        Assert.Equal(DriveErrorKind.Network, ex.Kind);
    }

    [Fact]
    public async Task SendAsync_RaisesStartedAndFinishedActivity()
    {
        var client = Build();
        var activity = new List<ProviderActivity>();
        client.Activity += (_, e) => activity.Add(e);
        _resource.When(HttpMethod.Post, "users/get_space_usage", _ => Ok());

        using var response = await client.SendAsync("POST users/get_space_usage", () => DropboxHttpClient.CreateRpc("users/get_space_usage"));

        Assert.Equal([ActivityKind.Started, ActivityKind.Finished], activity.Select(a => a.Kind));
        Assert.All(activity, a => Assert.Equal("POST users/get_space_usage", a.Label));
        Assert.False(activity[1].IsError);
        Assert.Equal(200, activity[1].ExitCode);
    }

    [Fact]
    public async Task AFailedRequest_RaisesAFinishedActivityMarkedAsAnError()
    {
        var client = Build();
        var activity = new List<ProviderActivity>();
        client.Activity += (_, e) => activity.Add(e);
        _resource.When(HttpMethod.Post, "users/get_space_usage", _ => FakeHttpMessageHandler.Json(HttpStatusCode.Forbidden, "{}"));

        await Assert.ThrowsAsync<DriveException>(() => client.SendAsync("usage", () => DropboxHttpClient.CreateRpc("users/get_space_usage")));

        Assert.True(activity[^1].IsError);
    }

    [Theory]
    [InlineData("""{"error":{"reason":{".tag":"too_many_requests"},"retry_after":300}}""", 300.0)]
    [InlineData("""{"error":{"retry_after":2.5}}""", 2.5)]
    [InlineData("""{"error":{"retry_after":0}}""", 0.0)]
    public void ReadRetryAfter_ReadsTheSecondsFromTheBody(string body, double seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), DropboxHttpClient.ReadRetryAfter(body));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"error":"text"}""")]
    [InlineData("""{"error":{"retry_after":"soon"}}""")]
    [InlineData("""{"error":{"retry_after":-5}}""")]
    public void ReadRetryAfter_IsNullForAnythingElse(string body)
        => Assert.Null(DropboxHttpClient.ReadRetryAfter(body));

    [Theory]
    [InlineData("""{"error_summary":"path/not_found/..","error":{}}""", "path/not_found/..")]
    [InlineData("plain text failure", "plain text failure")]
    [InlineData("", null)]
    [InlineData("{}", null)]
    public void ExtractMessage_PrefersTheSummary_ThenPlainText(string body, string? expected)
        => Assert.Equal(expected, DropboxHttpClient.ExtractMessage(body));
}
