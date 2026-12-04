using System.Text.Json.Serialization;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// The body of a response from <c>https://api.dropboxapi.com/oauth2/token</c>, for both the
/// authorization-code exchange and a refresh. <see cref="ExpiresIn"/> is seconds from now, converted to
/// <see cref="StoredDropboxToken.ExpiresAt"/> when it is persisted. A failure reads
/// <c>{"error":"invalid_grant","error_description":"…"}</c>. A refresh response carries no new refresh
/// token (docs/PLAN-CLOUD-PROVIDERS.md Appendix A3 #2), so <see cref="RefreshToken"/> is nullable.
/// </summary>
public sealed class DropboxTokenResponse
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("token_type")]
    public string TokenType { get; set; } = string.Empty;

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    [JsonPropertyName("account_id")]
    public string? AccountId { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; set; }
}
