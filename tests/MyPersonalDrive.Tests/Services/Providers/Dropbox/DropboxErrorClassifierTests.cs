using System.Net;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>
/// One case per row of docs/PLAN-CLOUD-PROVIDERS.md §9.7. The bodies follow the unions in Dropbox's published
/// API spec (<c>files</c>, <c>auth</c>); <b>none has been captured from a live account yet</b>, so each is a
/// spec-shaped fixture and gets replaced by a real capture when P11.7/P11.8 record one (Appendix A3).
/// </summary>
public class DropboxErrorClassifierTests
{
    private static string Body(string summary, string error) => $"{{\"error_summary\":\"{summary}\",\"error\":{error}}}";

    private static string Path(string inner) => $"{{\".tag\":\"path\",\"path\":{inner}}}";

    [Theory]
    [InlineData("invalid_access_token/..", "{\".tag\":\"invalid_access_token\"}")]
    [InlineData("expired_access_token/..", "{\".tag\":\"expired_access_token\"}")]
    public void A401_IsNotAuthenticated(string summary, string error)
        => Assert.Equal(DriveErrorKind.NotAuthenticated, DropboxErrorClassifier.Classify(HttpStatusCode.Unauthorized, Body(summary, error)));

    [Fact]
    public void ARealDropbox401_CapturedLive_IsNotAuthenticated()
        // Captured 2026-12-04 from a call with a bad bearer token (plan Appendix A3 #4): the one error
        // body here that is a real capture, not a spec-shaped fixture.
        => Assert.Equal(
            DriveErrorKind.NotAuthenticated,
            DropboxErrorClassifier.Classify(HttpStatusCode.Unauthorized, "{\"error\":{\".tag\":\"invalid_access_token\"},\"error_summary\":\"invalid_access_token/\"}"));

    // The bodies below were captured live on 2026-12-04 (Appendix A3 #8-#9), exactly as Dropbox sent them.
    [Theory]
    [InlineData(DriveErrorKind.AlreadyExists, """{"error":{".tag":"path","reason":{".tag":"conflict","conflict":{".tag":"file"}},"upload_session_id":"pid_upload_session:AB"},"error_summary":"path/conflict/file/","user_message":{"locale":"en","text":"path"}}""")]
    [InlineData(DriveErrorKind.AlreadyExists, """{"error":{".tag":"path","path":{".tag":"conflict","conflict":{".tag":"folder"}}},"error_summary":"path/conflict/folder/"}""")]
    [InlineData(DriveErrorKind.AlreadyExists, """{"error":{".tag":"to","to":{".tag":"conflict","conflict":{".tag":"file"}}},"error_summary":"to/conflict/file/"}""")]
    [InlineData(DriveErrorKind.NotFound, """{"error":{".tag":"path","path":{".tag":"not_found"}},"error_summary":"path/not_found/"}""")]
    [InlineData(DriveErrorKind.NotFound, """{"error":{".tag":"path_lookup","path_lookup":{".tag":"not_found"}},"error_summary":"path_lookup/not_found/"}""")]
    [InlineData(DriveErrorKind.NotFound, """{"error":{".tag":"from_lookup","from_lookup":{".tag":"not_found"}},"error_summary":"from_lookup/not_found/"}""")]
    [InlineData(DriveErrorKind.InvalidArgument, """{"error":{".tag":"duplicated_or_nested_paths"},"error_summary":"duplicated_or_nested_paths/"}""")]
    public void RealDropbox409Bodies_CapturedLive_AreClassified(DriveErrorKind expected, string body)
        => Assert.Equal(expected, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, body));

    [Fact]
    public void ARealDropbox500_CapturedLive_WithAPlainTextBody_IsNetwork()
        // Dropbox answered a malformed no-argument call (empty body with a JSON Content-Type) with this (A3 #4).
        => Assert.Equal(DriveErrorKind.Network, DropboxErrorClassifier.Classify(HttpStatusCode.InternalServerError, "unexpected error occurred"));

    [Fact]
    public void A400WithAPlainTextBody_IsInvalidArgument()
        => Assert.Equal(
            DriveErrorKind.InvalidArgument,
            DropboxErrorClassifier.Classify(HttpStatusCode.BadRequest, "Error in call to API function \"files/list_folder\": request body: could not decode input as JSON"));

    [Fact]
    public void A403_IsPermissionDenied()
        => Assert.Equal(DriveErrorKind.PermissionDenied, DropboxErrorClassifier.Classify(HttpStatusCode.Forbidden, Body("x", "{\".tag\":\"missing_scope\"}")));

    [Theory]
    [InlineData("path/not_found/..", "not_found")]
    [InlineData("path/not_file/..", "not_file")]
    [InlineData("path/not_folder/..", "not_folder")]
    public void A409WithAMissingOrWrongKindOfPath_IsNotFound(string summary, string leaf)
        => Assert.Equal(
            DriveErrorKind.NotFound,
            DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, Body(summary, Path($"{{\".tag\":\"{leaf}\"}}"))));

    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("file_ancestor")]
    public void A409Conflict_IsAlreadyExists(string kind)
        => Assert.Equal(
            DriveErrorKind.AlreadyExists,
            DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, Body($"path/conflict/{kind}/..", Path($"{{\".tag\":\"conflict\",\"conflict\":{{\".tag\":\"{kind}\"}}}}"))));

    [Fact]
    public void AnUploadsConflict_IsFoundEvenThoughItsUnionHasNoTagOfItsOwn()
    {
        // `upload` nests its WriteError under "reason", beside the session id, in an object with no .tag.
        var body = Body("path/conflict/file/..", Path("{\"reason\":{\".tag\":\"conflict\",\"conflict\":{\".tag\":\"file\"}},\"upload_session_id\":\"AAAA\"}"));

        Assert.Equal(DriveErrorKind.AlreadyExists, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, body));
    }

    [Fact]
    public void AMoveToAPathThatExists_IsAlreadyExists_AndAMissingSourceIsNotFound()
    {
        var toConflict = Body("to/conflict/file/..", "{\".tag\":\"to\",\"to\":{\".tag\":\"conflict\",\"conflict\":{\".tag\":\"file\"}}}");
        var fromMissing = Body("from_lookup/not_found/..", "{\".tag\":\"from_lookup\",\"from_lookup\":{\".tag\":\"not_found\"}}");

        Assert.Equal(DriveErrorKind.AlreadyExists, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, toConflict));
        Assert.Equal(DriveErrorKind.NotFound, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, fromMissing));
    }

    [Fact]
    public void InsufficientSpace_IsQuota_InAnUploadAndInAMove()
    {
        var upload = Body("path/insufficient_space/..", Path("{\"reason\":{\".tag\":\"insufficient_space\"},\"upload_session_id\":\"AAAA\"}"));
        var move = Body("insufficient_quota/..", "{\".tag\":\"insufficient_quota\"}");

        Assert.Equal(DriveErrorKind.Quota, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, upload));
        Assert.Equal(DriveErrorKind.Quota, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, move));
    }

    [Theory]
    [InlineData("malformed_path", "{\".tag\":\"path\",\"path\":{\".tag\":\"malformed_path\",\"malformed_path\":\"/a//b\"}}")]
    [InlineData("disallowed_name", "{\".tag\":\"path\",\"path\":{\"reason\":{\".tag\":\"disallowed_name\"},\"upload_session_id\":\"AAAA\"}}")]
    [InlineData("cant_move_folder_into_itself", "{\".tag\":\"cant_move_folder_into_itself\"}")]
    [InlineData("too_many_files", "{\".tag\":\"too_many_files\"}")]
    public void ARejectedNameOrMove_IsInvalidArgument(string summary, string error)
        => Assert.Equal(DriveErrorKind.InvalidArgument, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, Body(summary, error)));

    [Theory]
    [InlineData("locked")]
    [InlineData("too_many_write_operations")]
    public void A409LockedOrTooManyWrites_IsBusy(string leaf)
        => Assert.Equal(
            DriveErrorKind.Busy,
            DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, Body($"path/{leaf}/..", Path($"{{\".tag\":\"{leaf}\"}}"))));

    [Theory]
    [InlineData("no_write_permission")]
    [InlineData("access_denied")]
    public void A409PermissionLeaf_IsPermissionDenied(string leaf)
        => Assert.Equal(
            DriveErrorKind.PermissionDenied,
            DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, Body($"path/{leaf}/..", Path($"{{\".tag\":\"{leaf}\"}}"))));

    [Theory]
    [InlineData("too_many_requests")]
    [InlineData("too_many_write_operations")]
    public void A429_IsRateLimited_WhateverItsReason(string reason)
        => Assert.Equal(
            DriveErrorKind.RateLimited,
            DropboxErrorClassifier.Classify(HttpStatusCode.TooManyRequests, Body($"{reason}/..", $"{{\"reason\":{{\".tag\":\"{reason}\"}},\"retry_after\":300}}")));

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void A5xx_IsNetwork(HttpStatusCode status)
        => Assert.Equal(DriveErrorKind.Network, DropboxErrorClassifier.Classify(status, "<html>oops</html>"));

    [Fact]
    public void TheSummaryIsNeverRead_OnlyTheTags()
    {
        // The summary says not_found, the tags say conflict: the tags win.
        var body = Body("path/not_found/..", Path("{\".tag\":\"conflict\",\"conflict\":{\".tag\":\"file\"}}"));

        Assert.Equal(DriveErrorKind.AlreadyExists, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, body));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{\"error\":")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"error\":\"a string, not a union\"}")]
    public void AMalformedOrEmpty409Body_DegradesToUnknown_NeverThrows(string body)
        => Assert.Equal(DriveErrorKind.Unknown, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, body));

    [Fact]
    public void AnUnknownLeaf_IsUnknown()
        => Assert.Equal(DriveErrorKind.Unknown, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, Body("x", Path("{\".tag\":\"something_new\"}"))));

    [Fact]
    public void IncorrectOffsetAndASharedLinkThatExists_AreLeftToTheCodeThatMakesThoseCalls()
    {
        // §9.7: the upload loop resumes from correct_offset, and the share-link call reads the existing url,
        // both before any classification. The classifier does not turn them into an error kind.
        var offset = Body("incorrect_offset/..", "{\".tag\":\"incorrect_offset\",\"correct_offset\":4194304}");
        var link = Body("shared_link_already_exists/..", "{\".tag\":\"shared_link_already_exists\",\"shared_link_already_exists\":{\"metadata\":{\"url\":\"https://www.dropbox.com/s/x\"}}}");

        Assert.Equal(DriveErrorKind.Unknown, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, offset));
        Assert.Equal(DriveErrorKind.Unknown, DropboxErrorClassifier.Classify(HttpStatusCode.Conflict, link));
    }

    [Fact]
    public void AnUnexpectedStatus_IsUnknown()
        => Assert.Equal(DriveErrorKind.Unknown, DropboxErrorClassifier.Classify(HttpStatusCode.NotFound, ""));
}
