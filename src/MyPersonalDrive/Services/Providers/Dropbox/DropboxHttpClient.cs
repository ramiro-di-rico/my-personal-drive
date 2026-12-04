using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// The one place every Dropbox operation actually calls the API v2 (docs/PLAN-CLOUD-PROVIDERS.md §9.2, D2).
/// Attaches the bearer token, retries once on a 401 after forcing a token refresh, waits out a 429 once
/// (the longer of nothing and the response's <c>Retry-After</c> or the body's <c>retry_after</c>), classifies
/// every failure through <see cref="DropboxErrorClassifier"/>, and raises <see cref="Activity"/> events so the
/// console shows each request like every other provider's. Structural mirror of
/// <see cref="GoogleDrive.GoogleDriveHttpClient"/>, plus Dropbox's two hosts.
/// </summary>
/// <remarks>
/// <b>Two hosts.</b> RPC calls go to <see cref="RpcBaseUrl"/> with a JSON body; upload and download calls go
/// to <see cref="ContentBaseUrl"/> with their argument in a <c>Dropbox-API-Arg</c> header, built by
/// <see cref="DropboxApiArg"/>. <see cref="CreateRpc{T}"/>, <see cref="CreateRpc"/> and
/// <see cref="CreateContent{T}"/> build the requests, so no caller assembles a header or a body by hand.
/// A request can be sent again after a 401 or a 429, so <see cref="SendAsync"/> takes a factory that builds a
/// fresh one each attempt (a disposed request or stream cannot be re-sent).
/// </remarks>
public sealed class DropboxHttpClient : IDisposable
{
    public const string RpcBaseUrl = "https://api.dropboxapi.com/2/";
    public const string ContentBaseUrl = "https://content.dropboxapi.com/2/";

    /// <summary>Applied when a 429 carries neither a <c>Retry-After</c> header nor a <c>retry_after</c> in its body.</summary>
    private static readonly TimeSpan DefaultRateLimitDelay = TimeSpan.FromSeconds(2);

    private readonly DropboxAuthenticator _authenticator;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public DropboxHttpClient(DropboxAuthenticator authenticator, HttpClient? httpClient = null)
    {
        _authenticator = authenticator;
        _ownsClient = httpClient is null;
        // 5 minutes rather than the 100 s default: one upload chunk is 8 MiB, which a slow link needs longer than that for.
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public event EventHandler<ProviderActivity>? Activity;

    /// <summary>An RPC request: a JSON body to the API host. <paramref name="endpoint"/> is relative to <see cref="RpcBaseUrl"/>, such as <c>files/list_folder</c>.</summary>
    public static HttpRequestMessage CreateRpc<T>(string endpoint, T body, JsonTypeInfo<T> typeInfo)
        => new(HttpMethod.Post, RpcBaseUrl + endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, typeInfo), System.Text.Encoding.UTF8, "application/json"),
        };

    /// <summary>
    /// An RPC request that takes no argument (<c>get_space_usage</c>): no body and no Content-Type, as Dropbox's
    /// own examples show *(unverified: P11.6's live check records whether this is accepted, or whether the body
    /// has to be <c>null</c>)*.
    /// </summary>
    public static HttpRequestMessage CreateRpc(string endpoint)
        => new(HttpMethod.Post, RpcBaseUrl + endpoint);

    /// <summary>
    /// A content request: its argument in <c>Dropbox-API-Arg</c>, and for an upload the bytes as
    /// <c>application/octet-stream</c>. A download passes no <paramref name="content"/>.
    /// </summary>
    public static HttpRequestMessage CreateContent<T>(string endpoint, T arg, JsonTypeInfo<T> typeInfo, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, ContentBaseUrl + endpoint);
        request.Headers.TryAddWithoutValidation("Dropbox-API-Arg", DropboxApiArg.ToHeaderValue(arg, typeInfo));
        if (content is not null)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content = content;
        }

        return request;
    }

    /// <summary>
    /// Sends an authenticated request, retrying at most once on a 401 (after forcing a refresh) and at most once
    /// on a 429 (after waiting). The response is returned with its headers read, so a download's body streams.
    /// Any other failure is thrown as a <see cref="DriveException"/> whose <see cref="DriveException.Stderr"/> is the
    /// response body, for the few callers that read a 409's details (an upload's <c>correct_offset</c>, an existing share link).
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(string label, Func<HttpRequestMessage> requestFactory, CancellationToken cancellationToken = default)
    {
        Activity?.Invoke(this, new ProviderActivity(ActivityKind.Started, label, Text: null, IsError: false, ExitCode: null, Duration: null));
        var startedAt = TimeProvider.System.GetTimestamp();

        try
        {
            var response = await SendWithRetriesAsync(requestFactory, retriedAuth: false, retriedRateLimit: false, cancellationToken);
            var duration = TimeProvider.System.GetElapsedTime(startedAt);
            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Finished, label, Text: null, IsError: !response.IsSuccessStatusCode, (int)response.StatusCode, duration));
            return response;
        }
        catch (Exception)
        {
            var duration = TimeProvider.System.GetElapsedTime(startedAt);
            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Finished, label, Text: null, IsError: true, ExitCode: null, duration));
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendWithRetriesAsync(Func<HttpRequestMessage> requestFactory, bool retriedAuth, bool retriedRateLimit, CancellationToken cancellationToken)
    {
        var request = requestFactory();
        var token = await _authenticator.GetValidAccessTokenAsync(cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new DriveException("Dropbox request", exitCode: 1, stdout: string.Empty, stderr: ex.Message, ex.Message, DriveErrorKind.Network);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DriveException("Dropbox request", exitCode: 1, stdout: string.Empty, stderr: ex.Message, "The request to Dropbox timed out.", DriveErrorKind.Timeout) { Detail = LocalizedText.Of(StringKeys.Error.HttpTimeout, "Dropbox") };
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized && !retriedAuth)
        {
            response.Dispose();
            await _authenticator.ForceRefreshAsync(cancellationToken);
            return await SendWithRetriesAsync(requestFactory, retriedAuth: true, retriedRateLimit, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests && !retriedRateLimit)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var delay = response.Headers.RetryAfter?.Delta ?? ReadRetryAfter(body) ?? DefaultRateLimitDelay;
            response.Dispose();
            await Task.Delay(delay, cancellationToken);
            return await SendWithRetriesAsync(requestFactory, retriedAuth, retriedRateLimit: true, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var statusCode = response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var kind = DropboxErrorClassifier.Classify(statusCode, body);
            var message = ExtractMessage(body) ?? $"Dropbox request failed with status {(int)statusCode}.";
            var requestDescription = request.RequestUri?.ToString() ?? "Dropbox request";
            response.Dispose();
            throw new DriveException(requestDescription, (int)statusCode, stdout: string.Empty, stderr: body, message, kind);
        }

        return response;
    }

    /// <summary>The wait a 429's body asks for: <c>{"error":{"reason":{…},"retry_after":300}}</c>, in seconds. Null when absent or unreadable.</summary>
    internal static TimeSpan? ReadRetryAfter(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            return document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("retry_after", out var seconds)
                && seconds.ValueKind == JsonValueKind.Number
                && seconds.TryGetDouble(out var value)
                && value >= 0
                    ? TimeSpan.FromSeconds(value)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// What to show a person: a JSON body's <c>error_summary</c>, or a plain-text body (a 400 is plain text), cut
    /// short. The summary is for people, so it is used here for the message and never for classifying.
    /// </summary>
    internal static string? ExtractMessage(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error_summary", out var summary)
                && summary.ValueKind == JsonValueKind.String)
            {
                return summary.GetString();
            }

            return null;
        }
        catch (JsonException)
        {
            var text = responseBody.Trim();
            return text.Length > 300 ? text[..300] + "…" : text;
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
