using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Models;

/// <summary>What happened to one file a <c>Services.Transfer.CloudFileRelay</c> was given.</summary>
public enum RelayOutcome
{
    /// <summary>It is at the destination with the source's content and modified time.</summary>
    Relayed,

    /// <summary>Deliberately not copied; <see cref="RelayFileResult.SkipReason"/> says why.</summary>
    Skipped,

    /// <summary>Tried and failed; <see cref="RelayFileResult.Error"/> says why.</summary>
    Failed
}

/// <summary>Why a file was skipped rather than copied. See docs/archive/PLAN-CLOUD-TRANSFER.md §2.2/§2.5.</summary>
public enum RelaySkipReason
{
    None,

    /// <summary>A Google Docs/Sheets/Slides or Proton Docs/Sheets file: there are no bytes to copy.</summary>
    RemoteOnlyDocument,

    /// <summary>The name can't be written locally, or the destination doesn't allow it (OneDrive's reserved characters and names).</summary>
    NameNotAllowed,

    /// <summary>Two source files would land on the same destination name: names differing only in case going to OneDrive, or Google Drive's exact duplicates.</summary>
    NameCollision,

    /// <summary>The destination already had a different file by that name, and the strategy was to skip.</summary>
    AlreadyExists
}

/// <param name="Error">
/// Why the file failed: the relay's own translated sentence, or the provider's text verbatim (a CLI
/// or Graph message the app has no translation for). <see cref="LocalizedText.None"/> otherwise.
/// </param>
/// <param name="DestinationHash">
/// The content hash of what was uploaded, in the destination's own algorithm, computed from the
/// staged bytes. Null when the file wasn't relayed or the destination reports no hash. A
/// drive-to-drive pair keeps it as the destination's baseline (docs/archive/PLAN-CLOUD-TRANSFER.md §4.2).
/// </param>
public sealed record RelayFileResult(
    DriveItem Source,
    RelayOutcome Outcome,
    RelaySkipReason SkipReason = RelaySkipReason.None,
    LocalizedText Error = default,
    string? DestinationHash = null,
    RemoteHashAlgorithm DestinationHashAlgorithm = RemoteHashAlgorithm.None);
