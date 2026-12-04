using System.Text.Json.Serialization;

namespace MyPersonalDrive.Services.Providers.Dropbox;

// Typed request/response DTOs for the Dropbox API v2 calls DropboxOperations makes
// (docs/PLAN-CLOUD-PROVIDERS.md §9.5). Real types, not anonymous objects: JsonContent.Create on an
// anonymous type falls back to reflection-based serialization, which Native AOT can't do (the same
// rule OneDrive/GraphRequests.cs and GoogleDriveRequests.cs state). Every type here is registered in
// AppJsonContext. Field names are Dropbox's own, snake_case, and a union is an object with a ".tag".
//
// Shapes come from the published API spec (github.com/dropbox/dropbox-api-spec) and are
// *unverified against a live account* until Appendix A3 says otherwise (P11.7/P11.8 record them).

/// <summary>One entry of a listing or the metadata an operation returns: a file, a folder, or (never requested) a deleted entry.</summary>
public sealed class DropboxMetadata
{
    /// <summary>"file", "folder" or "deleted". A listing never asks for deleted entries, so that one is ignored.</summary>
    [JsonPropertyName(".tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>The stable "id:…" identifier. Documented as unique and stable; whether it survives a rename and a move is confirmed live (plan B7).</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Can be wrongly cased "in rare instances" (§9.5), so the app builds paths with <see cref="DropboxPathSyntax.Combine"/> instead of reading this.</summary>
    [JsonPropertyName("path_display")]
    public string? PathDisplay { get; set; }

    [JsonPropertyName("path_lower")]
    public string? PathLower { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>The time the client claimed, "display only" per Dropbox (plan R10). The app uses it for the modified time, not <c>server_modified</c>.</summary>
    [JsonPropertyName("client_modified")]
    public DateTimeOffset? ClientModified { get; set; }

    [JsonPropertyName("server_modified")]
    public DateTimeOffset? ServerModified { get; set; }

    [JsonPropertyName("content_hash")]
    public string? ContentHash { get; set; }

    /// <summary>False for Paper and other cloud documents that have to be exported instead of downloaded (§9.5).</summary>
    [JsonPropertyName("is_downloadable")]
    public bool? IsDownloadable { get; set; }

    /// <summary>Present when the item is shared. Only its presence is used.</summary>
    [JsonPropertyName("sharing_info")]
    public DropboxSharingInfo? SharingInfo { get; set; }
}

public sealed class DropboxSharingInfo
{
    [JsonPropertyName("read_only")]
    public bool? ReadOnly { get; set; }
}

/// <summary>`/2/files/list_folder` request. `limit` and `include_non_downloadable_files` are set by the operations code.</summary>
public sealed class DropboxListFolderRequest
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("recursive")]
    public bool Recursive { get; set; }

    [JsonPropertyName("limit")]
    public int Limit { get; set; } = 2000;

    [JsonPropertyName("include_non_downloadable_files")]
    public bool IncludeNonDownloadableFiles { get; set; } = true;
}

/// <summary>`/2/files/list_folder/continue` request.</summary>
public sealed class DropboxListFolderContinueRequest
{
    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = string.Empty;
}

/// <summary>One page of a listing. Must be drained while <see cref="HasMore"/>: a partial listing reads as a remote deletion (§9.5).</summary>
public sealed class DropboxListFolderResult
{
    [JsonPropertyName("entries")]
    public List<DropboxMetadata> Entries { get; set; } = [];

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = string.Empty;

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }
}

/// <summary>Just a path: the argument of `delete_v2`, `get_metadata`, `create_shared_link_with_settings` and the download header.</summary>
public sealed class DropboxPathRequest
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;
}

/// <summary>`/2/files/create_folder_v2` request. A 409 conflict is reported, not auto-renamed (§9.5).</summary>
public sealed class DropboxCreateFolderRequest
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("autorename")]
    public bool AutoRename { get; set; }
}

/// <summary>`move_v2` and `copy_v2` request.</summary>
public sealed class DropboxRelocationRequest
{
    [JsonPropertyName("from_path")]
    public string FromPath { get; set; } = string.Empty;

    [JsonPropertyName("to_path")]
    public string ToPath { get; set; } = string.Empty;

    [JsonPropertyName("autorename")]
    public bool AutoRename { get; set; }
}

/// <summary>The reply of `delete_v2`, `move_v2`, `copy_v2` and `create_folder_v2`: the affected item's metadata.</summary>
public sealed class DropboxMetadataResult
{
    [JsonPropertyName("metadata")]
    public DropboxMetadata Metadata { get; set; } = new();
}

/// <summary>A union with no payload other than its tag, such as the write mode: <c>{".tag":"add"}</c>.</summary>
public sealed class DropboxTagged
{
    [JsonPropertyName(".tag")]
    public string Tag { get; set; } = string.Empty;
}

/// <summary>
/// What an upload commits: the path, the write mode (<c>add</c> or <c>overwrite</c>), whether to rename
/// on a conflict, and the client's modified time. Used by `upload` as its whole argument and by
/// `upload_session/finish` inside <see cref="DropboxUploadSessionFinishArg"/>.
/// </summary>
public sealed class DropboxCommitInfo
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public DropboxTagged Mode { get; set; } = new() { Tag = "add" };

    [JsonPropertyName("autorename")]
    public bool AutoRename { get; set; }

    /// <summary>"2015-05-12T15:50:38Z": UTC, whole seconds, a literal Z. Built by <see cref="DropboxApiArg.FormatTimestamp"/>, because a <see cref="DateTimeOffset"/> would be written with an offset.</summary>
    [JsonPropertyName("client_modified")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientModified { get; set; }

    /// <summary>Don't notify the user's devices about each upload.</summary>
    [JsonPropertyName("mute")]
    public bool Mute { get; set; } = true;
}

/// <summary>`upload_session/start` argument.</summary>
public sealed class DropboxUploadSessionStartArg
{
    [JsonPropertyName("close")]
    public bool Close { get; set; }
}

/// <summary>`upload_session/start` reply.</summary>
public sealed class DropboxUploadSessionStartResult
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;
}

/// <summary>Where in an upload session the next bytes go.</summary>
public sealed class DropboxUploadSessionCursor
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("offset")]
    public long Offset { get; set; }
}

/// <summary>`upload_session/append_v2` argument.</summary>
public sealed class DropboxUploadSessionAppendArg
{
    [JsonPropertyName("cursor")]
    public DropboxUploadSessionCursor Cursor { get; set; } = new();

    [JsonPropertyName("close")]
    public bool Close { get; set; }
}

/// <summary>`upload_session/finish` argument.</summary>
public sealed class DropboxUploadSessionFinishArg
{
    [JsonPropertyName("cursor")]
    public DropboxUploadSessionCursor Cursor { get; set; } = new();

    [JsonPropertyName("commit")]
    public DropboxCommitInfo Commit { get; set; } = new();
}

/// <summary>`/2/sharing/create_shared_link_with_settings` and the `list_shared_links` entries: only the link's URL is used.</summary>
public sealed class DropboxSharedLink
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

/// <summary>`/2/sharing/list_shared_links` request, the fallback when a link already exists but its URL wasn't in the error.</summary>
public sealed class DropboxListSharedLinksRequest
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("direct_only")]
    public bool DirectOnly { get; set; } = true;
}

public sealed class DropboxListSharedLinksResult
{
    [JsonPropertyName("links")]
    public List<DropboxSharedLink> Links { get; set; } = [];
}

/// <summary>`/2/users/get_space_usage` reply.</summary>
public sealed class DropboxSpaceUsage
{
    [JsonPropertyName("used")]
    public long Used { get; set; }

    [JsonPropertyName("allocation")]
    public DropboxSpaceAllocation? Allocation { get; set; }
}

/// <summary>An individual or a team allocation (".tag" says which). Either way `allocated` is the total for this user's space.</summary>
public sealed class DropboxSpaceAllocation
{
    [JsonPropertyName(".tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("allocated")]
    public long? Allocated { get; set; }
}

/// <summary>`/2/users/get_current_account` reply: the email is the account label in Settings.</summary>
public sealed class DropboxAccount
{
    [JsonPropertyName("account_id")]
    public string AccountId { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;
}

/// <summary>`get_thumbnail_v2` argument. The size, format and mode are void unions, which the API accepts as plain strings.</summary>
public sealed class DropboxThumbnailArg
{
    [JsonPropertyName("resource")]
    public DropboxPathResource Resource { get; set; } = new();

    [JsonPropertyName("format")]
    public string Format { get; set; } = "jpeg";

    [JsonPropertyName("size")]
    public string Size { get; set; } = "w640h480";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "bestfit";
}

/// <summary>`{".tag":"path","path":"/a.jpg"}`: how `get_thumbnail_v2` names its target.</summary>
public sealed class DropboxPathResource
{
    [JsonPropertyName(".tag")]
    public string Tag { get; set; } = "path";

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;
}
