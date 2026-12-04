using System.Text.Json;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// A test that talks to the real Dropbox API and a real account (docs/PLAN-CLOUD-PROVIDERS.md P11). Skipped
/// unless <c>MYPERSONALDRIVE_DROPBOX_INTEGRATION=1</c>, the public App key and a token folder are all set.
/// The token folder lives outside the repo and keeps <c>dropbox-token.json</c> between runs, so the later live
/// steps (P11.6 onward) reuse the sign-in done here. Nothing in this class writes to the account.
/// </summary>
public sealed class DropboxIntegrationFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "MYPERSONALDRIVE_DROPBOX_INTEGRATION";
    public const string AppKeyEnvironmentVariable = "MYPERSONALDRIVE_DROPBOX_APP_KEY";
    public const string TokenDirectoryEnvironmentVariable = "MYPERSONALDRIVE_DROPBOX_TOKEN_DIR";

    public DropboxIntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1"
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppKeyEnvironmentVariable))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TokenDirectoryEnvironmentVariable)))
        {
            Skip = $"Set {EnvironmentVariable}=1, {AppKeyEnvironmentVariable} and {TokenDirectoryEnvironmentVariable} to run this test.";
        }
    }
}

/// <summary>
/// L1 (the plan's live gate for P11.5): a real browser sign-in against the fixed redirect port, then a refresh.
/// What it logs is what Appendix A3 #1–#2 records: the redirect rule, the token response shape, <c>expires_in</c>,
/// and whether a refresh returns a new refresh token. Token values are never printed.
/// </summary>
public sealed class RealDropboxAuthTests
{
    private readonly ITestOutputHelper _output;

    public RealDropboxAuthTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [DropboxIntegrationFact]
    public async Task SignIn_StoresAToken_AndARefreshWorks()
    {
        var appKey = Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.AppKeyEnvironmentVariable)!;
        var tokenDirectory = Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.TokenDirectoryEnvironmentVariable)!;
        Directory.CreateDirectory(tokenDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tokenDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var store = new DropboxTokenStore(tokenDirectory);
        var authUrlFile = Path.Combine(tokenDirectory, "authorize-url.txt");
        using var http = new HttpClient(new RedactingLogHandler(_output)) { Timeout = TimeSpan.FromSeconds(30) };
        var authenticator = new DropboxAuthenticator(appKey, store, http);
        authenticator.Activity += (_, activity) =>
        {
            if (activity.Kind == ActivityKind.Started && activity.Text is { } url)
            {
                File.WriteAllText(authUrlFile, url);
                _output.WriteLine($"AUTHORIZE URL written to {authUrlFile}");
            }
        };

        await authenticator.AuthenticateAsync();

        var signedIn = store.Load();
        Assert.NotNull(signedIn);
        Assert.False(string.IsNullOrEmpty(signedIn.AccessToken));
        Assert.False(string.IsNullOrEmpty(signedIn.RefreshToken), "token_access_type=offline should have returned a refresh token.");
        _output.WriteLine($"Signed in as: {authenticator.AccountLabel ?? "(no label returned)"}");
        _output.WriteLine($"Access token valid for about {(signedIn.ExpiresAt - DateTimeOffset.UtcNow).TotalMinutes:0} minutes.");

        var refreshed = await authenticator.ForceRefreshAsync();

        Assert.NotEqual(signedIn.AccessToken, refreshed);
        Assert.Equal(signedIn.RefreshToken, store.Load()!.RefreshToken);
        _output.WriteLine("Refresh returned a new access token. (Whether it also returned a refresh token is in the logged keys above.)");
    }

    /// <summary>Logs each request's method, URL without its query, and status, and a response's JSON keys, with token values redacted.</summary>
    private sealed class RedactingLogHandler(ITestOutputHelper output) : DelegatingHandler(new HttpClientHandler())
    {
        private static readonly HashSet<string> Secret = ["access_token", "refresh_token", "code"];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var hasBody = request.Content is not null;
            var contentType = request.Content?.Headers.ContentType?.ToString() ?? "(none)";
            var response = await base.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            output.WriteLine($"{request.Method} {request.RequestUri!.GetLeftPart(UriPartial.Path)} -> {(int)response.StatusCode}  (request body: {(hasBody ? "yes" : "none")}, content-type: {contentType})");
            output.WriteLine($"    response keys: {Describe(body)}");
            return response;
        }

        private static string Describe(string body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return document.RootElement.ValueKind.ToString();
                }

                return string.Join(", ", document.RootElement.EnumerateObject().Select(p =>
                    Secret.Contains(p.Name) || p.Name == "email" ? $"{p.Name}=<redacted>"
                    : p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? $"{p.Name}={p.Value}"
                    : p.Name));
            }
            catch (JsonException)
            {
                return body.Length > 160 ? body[..160] + "..." : body;
            }
        }
    }
}
