using System.Net;
using System.Text.Json;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// Maps a Dropbox HTTP response to <see cref="DriveErrorKind"/>, per the table in
/// docs/PLAN-CLOUD-PROVIDERS.md §9.7. A 409 body is a tree of unions,
/// <c>{"error_summary":"path/not_found/..","error":{".tag":"path","path":{".tag":"not_found"}}}</c>, and
/// the classifier collects every <c>.tag</c> in <c>error</c> and decides from those. It never reads
/// <c>error_summary</c>, which is meant for humans. The tree is read whole, not along one chain, because
/// an upload's path error nests its union one level deeper, under <c>reason</c>, without a tag of its own.
/// Never throws while already handling an error: a body that isn't JSON (a 400 is plain text) just has no tags.
/// </summary>
/// <remarks>
/// Every status and tag here comes from the published API spec and is <b>unverified</b> against a live
/// account (§9.7). `shared_link_already_exists` and `incorrect_offset` are handled by the code that
/// makes those calls, before the classifier is asked, so they are not mapped here.
/// </remarks>
public static class DropboxErrorClassifier
{
    public static DriveErrorKind Classify(HttpStatusCode statusCode, string responseBody)
    {
        switch (statusCode)
        {
            case HttpStatusCode.Unauthorized:
                return DriveErrorKind.NotAuthenticated;
            case HttpStatusCode.TooManyRequests:
                return DriveErrorKind.RateLimited;
            case HttpStatusCode.BadRequest:
                return DriveErrorKind.InvalidArgument;
            case HttpStatusCode.Forbidden:
                return DriveErrorKind.PermissionDenied;
        }

        if ((int)statusCode >= 500)
        {
            return DriveErrorKind.Network;
        }

        if (statusCode != HttpStatusCode.Conflict)
        {
            return DriveErrorKind.Unknown;
        }

        var tags = CollectTags(responseBody);
        if (tags.Overlaps(["not_found", "not_file", "not_folder"]))
        {
            return DriveErrorKind.NotFound;
        }

        if (tags.Contains("conflict"))
        {
            return DriveErrorKind.AlreadyExists;
        }

        // The upload family says insufficient_space; move and copy say insufficient_quota.
        if (tags.Overlaps(["insufficient_space", "insufficient_quota"]))
        {
            return DriveErrorKind.Quota;
        }

        if (tags.Overlaps(["locked", "too_many_write_operations"]))
        {
            return DriveErrorKind.Busy;
        }

        // `duplicated_or_nested_paths` is what a real move of a folder into itself answers, not the spec's
        // `cant_move_folder_into_itself` (Appendix A3 #9); both are kept.
        if (tags.Overlaps(["malformed_path", "disallowed_name", "cant_move_folder_into_itself", "duplicated_or_nested_paths", "too_many_files"]))
        {
            return DriveErrorKind.InvalidArgument;
        }

        if (tags.Overlaps(["no_write_permission", "access_denied"]))
        {
            return DriveErrorKind.PermissionDenied;
        }

        return DriveErrorKind.Unknown;
    }

    /// <summary>Every <c>.tag</c> value found anywhere under the body's <c>error</c> property, in document order.</summary>
    internal static HashSet<string> CollectTags(string responseBody)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return tags;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error))
            {
                Walk(error, tags);
            }
        }
        catch (JsonException)
        {
            // Plain text or truncated: no tags, so the status code alone decides.
        }

        return tags;
    }

    private static void Walk(JsonElement element, HashSet<string> tags)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == ".tag" && property.Value.ValueKind == JsonValueKind.String)
                    {
                        tags.Add(property.Value.GetString()!);
                    }
                    else
                    {
                        Walk(property.Value, tags);
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, tags);
                }

                break;
        }
    }
}
