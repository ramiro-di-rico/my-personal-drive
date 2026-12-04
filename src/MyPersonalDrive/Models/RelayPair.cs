using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Models;

/// <summary>
/// A one-way drive-to-drive pair: <see cref="SourcePath"/> on <see cref="Source"/> is kept copied
/// into <see cref="DestinationPath"/> on <see cref="Destination"/> (docs/archive/PLAN-CLOUD-TRANSFER.md T3).
/// Unlike a <see cref="SyncPair"/> it has no local side and spans two accounts, so it is stored in a
/// table of its own (<c>RelayPairs</c>) rather than in either account's sync state.
/// </summary>
/// <param name="MirrorDeletes">
/// True mirrors the source: something removed from it is moved to the destination's trash. False
/// makes the pair additive, as for a one-way <see cref="SyncPair"/>.
/// </param>
public sealed record RelayPair(
    int Id,
    ProviderId Source,
    string SourcePath,
    ProviderId Destination,
    string DestinationPath,
    bool MirrorDeletes = true,
    bool IsEnabled = true,
    bool IsPaused = false,
    DateTimeOffset? LastRunAt = null,
    SyncPairStatus LastStatus = SyncPairStatus.Never,
    string? LastError = null);

/// <summary>
/// What a drive-to-drive pair last relayed at one relative path, as each side reported it then.
/// Each side is compared only against its own snapshot here: the two providers hash with different
/// algorithms, so source and destination can never be compared to each other by content
/// (docs/archive/PLAN-CLOUD-TRANSFER.md §0.3/§4.2).
/// </summary>
public sealed record RelayBaselineEntry(
    string RelativePath,
    bool IsFolder,
    NodeFingerprint? SourceAtRelay,
    NodeFingerprint? DestinationAtRelay);

public enum RelayOperation
{
    /// <summary>Create the folder at the destination.</summary>
    CreateDestinationFolder,

    /// <summary>Copy the file from the source; <see cref="RelayAction.ReplacesDestination"/> says whether one is there already.</summary>
    Relay,

    /// <summary>Move the destination's item to its trash (never a permanent delete).</summary>
    TrashDestination,

    /// <summary>Both sides already hold the same thing and nothing records it: record it, transfer nothing.</summary>
    Adopt,

    /// <summary>Forget a baseline row whose path no longer needs one.</summary>
    ClearBaseline,
}

/// <param name="Priority">Execution order, lowest first: folders shallow-first, then files, then trash deepest-first, then baseline-only rows.</param>
public sealed record RelayAction(RelayOperation Operation, string RelativePath, bool IsFolder, int Priority, bool ReplacesDestination = false);

public enum RelayConflictReason
{
    /// <summary>The destination's copy changed since it was relayed; the pair will not overwrite or trash it.</summary>
    DestinationChangedOutside,

    /// <summary>The destination has something at this path that this pair never put there, and it differs from the source.</summary>
    ForeignDestinationFile,

    /// <summary>The source folder is gone, but its destination folder holds something this pair did not put there, so it is not trashed.</summary>
    ForeignContentInDeletedFolder,
}

public sealed record RelayConflict(string RelativePath, RelayConflictReason Reason);

public sealed record RelayPlan(IReadOnlyList<RelayAction> Actions, IReadOnlyList<RelayConflict> Conflicts);
