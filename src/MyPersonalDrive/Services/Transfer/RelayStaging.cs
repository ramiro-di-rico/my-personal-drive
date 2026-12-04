using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Sync;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>
/// Where a relayed file waits between its download and its upload (docs/archive/PLAN-CLOUD-TRANSFER.md
/// §2.4). Under the app's own folder, not <c>/tmp</c>, which is often RAM-backed tmpfs. Every batch
/// gets a folder of its own, so two batches never collide on a name, and the folder is deleted as
/// soon as the batch is done.
/// </summary>
public sealed class RelayStaging
{
    public const string FolderName = "relay-staging";

    private readonly Func<string, long?> _availableFreeBytes;

    /// <param name="baseFolder">The app's folder (<c>AppSettingsService.BaseFolder</c>); staging goes under <see cref="FolderName"/> inside it.</param>
    /// <param name="availableFreeBytes">Free bytes on the volume of a path; tests replace it.</param>
    public RelayStaging(string baseFolder, Func<string, long?>? availableFreeBytes = null)
    {
        Root = Path.Combine(baseFolder, FolderName);
        _availableFreeBytes = availableFreeBytes ?? LocalFolderInspector.AvailableFreeBytes;
    }

    public string Root { get; }

    public string CreateBatchFolder()
        => Directory.CreateDirectory(Path.Combine(Root, Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Best effort: a folder that can't be removed now is removed by <see cref="CleanUpLeftovers"/> on the next start.</summary>
    public static void DeleteBatchFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Deletes whatever is left under <see cref="Root"/>. Run at startup: anything there can only be
    /// from a run that crashed mid-batch, and every staged file can be downloaded again.
    /// </summary>
    /// <returns>How many leftover batch folders were removed.</returns>
    public int CleanUpLeftovers()
    {
        if (!Directory.Exists(Root))
        {
            return 0;
        }

        var removed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(Root))
        {
            try
            {
                if (Directory.Exists(entry))
                {
                    Directory.Delete(entry, recursive: true);
                }
                else
                {
                    File.Delete(entry);
                }

                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }

    /// <summary>
    /// Refuses up front when the volume can't hold <paramref name="bytes"/>, rather than failing
    /// halfway through a job. An unknown free-space figure doesn't block.
    /// </summary>
    public void EnsureSpaceFor(long bytes)
    {
        Directory.CreateDirectory(Root);
        if (_availableFreeBytes(Root) is { } available && available < bytes)
        {
            throw new LocalizedIOException(
                $"Relaying needs {ByteSize.Format(bytes)} free to stage files, but only {ByteSize.Format(available)} is free.",
                LocalizedText.Of(StringKeys.Error.RelayNotEnoughSpace, ByteSize.Format(bytes), ByteSize.Format(available)));
        }
    }
}
