namespace MyPersonalDrive.Models;

public enum TextFileSaveOutcome
{
    /// <summary>The edited text replaced the remote file.</summary>
    Saved,

    /// <summary>
    /// Nothing was uploaded: the remote file is no longer the version the editor opened (edited
    /// elsewhere, or gone). The caller asks the user, then saves again with the overwrite flag.
    /// </summary>
    ChangedRemotely,
}

/// <summary>
/// What <c>Services.ITextFileSaver.SaveAsync</c> did.
/// </summary>
/// <param name="Outcome">Whether the upload happened.</param>
/// <param name="Current">
/// The remote file as listed right after the save, or as found when the save was refused. The
/// editor compares the next save against this, so its own upload never counts as a remote change.
/// Null when the file could not be found.
/// </param>
/// <param name="ByteCount">Bytes written, after encoding. Zero when nothing was uploaded.</param>
public sealed record TextFileSaveResult(TextFileSaveOutcome Outcome, DriveItem? Current, long ByteCount);
