using System.Text.Json.Serialization;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using MyPersonalDrive.Services.Providers.OneDrive;

namespace MyPersonalDrive.Services;

[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(SyncActionPayload))]
[JsonSerializable(typeof(CliReleaseManifest))]
// One interface locale, Locales/<code>.json (docs/archive/PLAN-I18N.md §2.2). Flat string->string on
// purpose: it keeps the serialized type to something the source generator already handles, with
// no custom converter to go wrong under AOT.
[JsonSerializable(typeof(Dictionary<string, string>))]
// The FolderMetrics.BucketsJson column (docs/archive/PLAN-BROWSER-VIEWS.md M4). Native AOT: every
// serialized type has to be declared here, there is no reflection fallback.
[JsonSerializable(typeof(List<FolderKindBucket>))]
// OneDrive/Graph (docs/PLAN-CLOUD-PROVIDERS.md P6).
[JsonSerializable(typeof(StoredOneDriveToken))]
[JsonSerializable(typeof(GraphTokenResponse))]
[JsonSerializable(typeof(GraphUser))]
[JsonSerializable(typeof(GraphItemsPage))]
[JsonSerializable(typeof(GraphDriveItem))]
[JsonSerializable(typeof(GraphDriveInfo))]
[JsonSerializable(typeof(GraphDeltaPage))]
[JsonSerializable(typeof(GraphErrorEnvelope))]
[JsonSerializable(typeof(GraphCopyMonitorStatus))]
[JsonSerializable(typeof(GraphUploadSession))]
[JsonSerializable(typeof(GraphRenameRequest))]
[JsonSerializable(typeof(GraphMoveRequest))]
[JsonSerializable(typeof(GraphCopyRequest))]
[JsonSerializable(typeof(GraphCreateFolderRequest))]
[JsonSerializable(typeof(GraphCreateUploadSessionRequest))]
[JsonSerializable(typeof(GraphFileSystemInfoUpdateRequest))]
[JsonSerializable(typeof(GraphSharingLinkRequest))]
[JsonSerializable(typeof(GraphPermission))]
// Google Drive (docs/PLAN-CLOUD-PROVIDERS.md P10).
[JsonSerializable(typeof(StoredGoogleDriveToken))]
[JsonSerializable(typeof(GoogleDriveTokenResponse))]
[JsonSerializable(typeof(GoogleDriveAboutResponse))]
[JsonSerializable(typeof(GoogleDriveFilesPage))]
[JsonSerializable(typeof(GoogleDriveFile))]
[JsonSerializable(typeof(GoogleDriveErrorEnvelope))]
[JsonSerializable(typeof(GoogleDriveRenameRequest))]
[JsonSerializable(typeof(GoogleDriveTrashRequest))]
[JsonSerializable(typeof(GoogleDriveCreateFileRequest))]
[JsonSerializable(typeof(GoogleDriveCopyRequest))]
[JsonSerializable(typeof(GoogleDrivePermissionRequest))]
// Dropbox (docs/PLAN-CLOUD-PROVIDERS.md P11).
[JsonSerializable(typeof(StoredDropboxToken))]
[JsonSerializable(typeof(DropboxTokenResponse))]
[JsonSerializable(typeof(DropboxMetadata))]
[JsonSerializable(typeof(DropboxSharingInfo))]
[JsonSerializable(typeof(DropboxListFolderRequest))]
[JsonSerializable(typeof(DropboxListFolderContinueRequest))]
[JsonSerializable(typeof(DropboxListFolderResult))]
[JsonSerializable(typeof(DropboxPathRequest))]
[JsonSerializable(typeof(DropboxCreateFolderRequest))]
[JsonSerializable(typeof(DropboxRelocationRequest))]
[JsonSerializable(typeof(DropboxMetadataResult))]
[JsonSerializable(typeof(DropboxTagged))]
[JsonSerializable(typeof(DropboxCommitInfo))]
[JsonSerializable(typeof(DropboxUploadSessionStartArg))]
[JsonSerializable(typeof(DropboxUploadSessionStartResult))]
[JsonSerializable(typeof(DropboxUploadSessionCursor))]
[JsonSerializable(typeof(DropboxUploadSessionAppendArg))]
[JsonSerializable(typeof(DropboxUploadSessionFinishArg))]
[JsonSerializable(typeof(DropboxSharedLink))]
[JsonSerializable(typeof(DropboxListSharedLinksRequest))]
[JsonSerializable(typeof(DropboxListSharedLinksResult))]
[JsonSerializable(typeof(DropboxSpaceUsage))]
[JsonSerializable(typeof(DropboxSpaceAllocation))]
[JsonSerializable(typeof(DropboxAccount))]
[JsonSerializable(typeof(DropboxThumbnailArg))]
[JsonSerializable(typeof(DropboxPathResource))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class AppJsonContext : JsonSerializerContext
{
}
