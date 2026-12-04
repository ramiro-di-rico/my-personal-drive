using System.Collections.Frozen;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// Dropbox's path and naming rules (docs/PLAN-CLOUD-PROVIDERS.md §9.3, D3). Dropbox is path-addressed,
/// like OneDrive, and case-insensitive but case-preserving. The app's root is <c>/</c>; the API's root
/// is the empty string, which <see cref="ToApiPath"/> maps in this one place.
/// </summary>
/// <remarks>
/// <see cref="IsLocalNameMappableRemotely"/> rejects only the names Dropbox documents as never syncing
/// by its desktop client, plus a trailing space or dot. <b>Unverified against the API</b>, whose spec
/// does not list the names it refuses with <c>disallowed_name</c> (§9.3): a name this list wrongly
/// allows still fails cleanly as an <see cref="DriveErrorKind.InvalidArgument"/>, it just isn't
/// skipped up front. Nothing consults the method on the upload path yet, for any provider.
/// </remarks>
public sealed class DropboxPathSyntax : IProviderPathSyntax
{
    private static readonly FrozenSet<string> IgnoredNames = new[]
    {
        "desktop.ini", "thumbs.db", ".ds_store", "icon\r", ".dropbox", ".dropbox.attr",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public string Combine(string parentPath, string name)
        => string.IsNullOrEmpty(parentPath) || parentPath == "/" ? $"/{name}" : $"{parentPath}/{name}";

    /// <summary>Dropbox's <c>name</c> never contains a slash, so only a slash would split one name across segments.</summary>
    public bool IsRemoteNameMappableLocally(string name) => !name.Contains('/');

    public bool IsLocalNameMappableRemotely(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('/'))
        {
            return false;
        }

        if (name[^1] == ' ' || name[^1] == '.')
        {
            return false;
        }

        return !IgnoredNames.Contains(name);
    }

    /// <summary>Dropbox paths are case-insensitive but case-preserving.</summary>
    public StringComparison Comparison => StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// The path to put on the wire: the app's <c>/</c> (or an empty path) is the API's empty-string
    /// root, and every other path starts with one slash and has no trailing one. The only place the
    /// two roots are mapped, so no caller has to remember which one it is holding.
    /// </summary>
    public static string ToApiPath(string appPath)
    {
        var trimmed = appPath.TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        return trimmed[0] == '/' ? trimmed : "/" + trimmed;
    }
}
