using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.ViewModels;

/// <summary>How the UI words a file a drive-to-drive copy didn't copy: one place for "Copy to another drive" and for drive-to-drive pairs.</summary>
public static class RelayMessages
{
    public static string WhyNotCopied(RelayFileResult result) => result.Outcome == RelayOutcome.Failed
        ? result.Error.Render()
        : Localizer.Instance.T(result.SkipReason switch
        {
            RelaySkipReason.RemoteOnlyDocument => StringKeys.Status.CopyToDriveReasonRemoteOnlyDocument,
            RelaySkipReason.NameNotAllowed => StringKeys.Status.CopyToDriveReasonNameNotAllowed,
            RelaySkipReason.NameCollision => StringKeys.Status.CopyToDriveReasonNameCollision,
            _ => StringKeys.Status.CopyToDriveReasonAlreadyExists,
        });
}
