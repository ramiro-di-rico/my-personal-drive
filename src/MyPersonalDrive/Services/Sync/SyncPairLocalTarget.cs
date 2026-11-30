namespace MyPersonalDrive.Services.Sync;

/// <summary>
/// Where a new pair's remote folder lands locally. Picking <c>~/Documents/proton-drive</c> for
/// <c>/my-files/Documentos/Monotributo</c> should normally give
/// <c>~/Documents/proton-drive/Monotributo</c>, the way copying a folder into another one does,
/// rather than spilling the remote folder's contents straight into the chosen one. The pair
/// stores the resolved path, so the engine still maps root to root and never knows this exists.
/// </summary>
public static class SyncPairLocalTarget
{
    /// <summary>The remote folder's own name, or null for a root that has none (<c>/</c>).</summary>
    public static string? RemoteFolderName(string? remotePath)
    {
        var trimmed = remotePath?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// Whether the dialog should start with the subfolder option on. Off when the user started from
    /// a local folder (they picked the exact folder to sync), and off when the chosen folder already
    /// carries the remote folder's name, where nesting would produce <c>Monotributo/Monotributo</c>.
    /// </summary>
    public static bool ShouldCreateSubfolderByDefault(string? chosenLocalPath, string? remoteFolderName, bool startedFromLocalFolder)
    {
        if (startedFromLocalFolder || remoteFolderName is null || string.IsNullOrWhiteSpace(chosenLocalPath))
        {
            return false;
        }

        var chosenName = Path.GetFileName(chosenLocalPath.Trim().TrimEnd('/', '\\'));
        return !string.Equals(chosenName, remoteFolderName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The path the pair will sync into.</summary>
    public static string Resolve(string chosenLocalPath, string? remoteFolderName, bool createSubfolder)
    {
        var chosen = chosenLocalPath.Trim();
        return createSubfolder && remoteFolderName is not null
            ? Path.Combine(chosen, remoteFolderName)
            : chosen;
    }
}
