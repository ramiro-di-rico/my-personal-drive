using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.ViewModels;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>Task 5 (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md): the drag-and-drop transfer queue.</summary>
public class TransferQueueViewModelTests
{
    [Fact]
    public async Task EnqueueCopy_ShowsTheJobsOwnProgress_WhileItRuns()
    {
        var sut = new TransferQueueViewModel();
        string? seenWhileRunning = null;

        var settled = await sut.EnqueueCopy("Photos", "OneDrive: /Backup", (row, _) =>
        {
            row.ProgressText = "Copying 3 of 7…";
            seenWhileRunning = row.StatusText;
            return Task.CompletedTask;
        });

        Assert.Equal("Copying 3 of 7…", seenWhileRunning);
        Assert.Equal(TransferDirection.Copy, settled.Direction);
        Assert.Equal(TransferStatus.Done, settled.Status);
    }

    /// <summary>
    /// Only InvalidOperationException used to be caught: anything else escaped the runner, the item
    /// never settled, and nothing queued after it ever ran. A copy can fail with an IOException
    /// (no disk space to stage), so this is reachable.
    /// </summary>
    [Fact]
    public async Task AJobFailingWithAnyException_FailsItsItem_AndTheQueueKeepsGoing()
    {
        var sut = new TransferQueueViewModel();

        var failed = await sut.EnqueueCopy("Photos", "OneDrive: /", (_, _) => throw new IOException("disk full"));
        var next = await sut.EnqueueCopy("Docs", "OneDrive: /", (_, _) => Task.CompletedTask);

        Assert.Equal(TransferStatus.Failed, failed.Status);
        Assert.IsType<IOException>(failed.Failure);
        Assert.Equal(TransferStatus.Done, next.Status);
    }

    [Fact]
    public async Task EnqueueUpload_BatchesEveryPathIntoOneCall()
    {
        var ops = new FakeDriveOperations();
        var sut = new TransferQueueViewModel();

        await sut.EnqueueUpload(ops, ["/local/a.txt", "/local/b.txt"], "/my-files/Docs", UploadConflictStrategy.None);

        var upload = Assert.Single(ops.Uploads);
        Assert.Equal(["/local/a.txt", "/local/b.txt"], upload.Paths);
        Assert.Equal("/my-files/Docs", upload.Target);
        Assert.Single(sut.Items);
        Assert.Equal(TransferStatus.Done, sut.Items[0].Status);
        Assert.Equal("2 elementos", sut.Items[0].SourceLabel);
    }

    [Fact]
    public async Task EnqueueDownload_OneItemPerDraggedFile()
    {
        var ops = new FakeDriveOperations();
        var sut = new TransferQueueViewModel();

        await sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/home/user/Downloads");
        await sut.EnqueueDownload(ops, new DriveItem("/my-files/b.txt", "b.txt", IsFolder: false), "/home/user/Downloads");

        Assert.Equal(2, ops.Downloads.Count);
        Assert.Equal(2, sut.Items.Count);
        Assert.All(sut.Items, i => Assert.Equal(TransferStatus.Done, i.Status));
    }

    [Fact]
    public async Task FailedTransfer_SurfacesTheErrorMessage_WithoutStoppingTheQueue()
    {
        var ops = new FakeDriveOperations();
        var failure = new DriveException("filesystem download", 1, string.Empty, "not found", "not found", DriveErrorKind.NotFound);
        ops.NextCallThrows = failure;
        var sut = new TransferQueueViewModel();

        await sut.EnqueueDownload(ops, new DriveItem("/my-files/missing.txt", "missing.txt", IsFolder: false), "/home/user/Downloads");
        await sut.EnqueueDownload(ops, new DriveItem("/my-files/ok.txt", "ok.txt", IsFolder: false), "/home/user/Downloads");

        Assert.Equal(TransferStatus.Failed, sut.Items[0].Status);
        Assert.Equal("not found", sut.Items[0].ErrorMessage);
        Assert.Equal(TransferStatus.Done, sut.Items[1].Status); // the queue kept going after the failure
    }

    [Fact]
    public async Task CancelAll_CancelsRunningAndQueuedItems_AndClearFinishedRemovesThem()
    {
        var ops = new FakeDriveOperations();
        ops.NextCallHonorsCancellation = true;

        var sut = new TransferQueueViewModel();
        var first = sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/home/user/Downloads");
        var second = sut.EnqueueDownload(ops, new DriveItem("/my-files/b.txt", "b.txt", IsFolder: false), "/home/user/Downloads");

        Assert.True(sut.CancelAllCommand.CanExecute(null));
        Assert.False(sut.ClearFinishedCommand.CanExecute(null));

        await sut.CancelAllCommand.ExecuteAsync();
        await Task.WhenAll(first, second);

        Assert.All(sut.Items, i => Assert.Equal(TransferStatus.Cancelled, i.Status));
        Assert.False(sut.CancelAllCommand.CanExecute(null));

        await sut.ClearFinishedCommand.ExecuteAsync();

        Assert.Empty(sut.Items);
        Assert.False(sut.HasItems);
    }

    [Fact]
    public async Task FailedTransfer_KeepsTheOriginalException()
    {
        var ops = new FakeDriveOperations();
        var failure = new DriveException("filesystem download", 1, string.Empty, "nope", "nope", DriveErrorKind.NotFound);
        ops.NextCallThrows = failure;
        var sut = new TransferQueueViewModel();

        var item = await sut.EnqueueDownload(ops, new DriveItem("/my-files/x.txt", "x.txt", IsFolder: false), "/home/user/Downloads");

        Assert.Same(failure, item.Failure);
    }

    [Fact]
    public async Task CancellingAQueuedItem_SkipsItWithoutCallingTheOperation()
    {
        var ops = new FakeDriveOperations();
        // Block the first item's call so the second one is still Queued when we cancel it.
        var gate = new TaskCompletionSource();
        ops.NextCallBlocksOn = gate.Task;

        var sut = new TransferQueueViewModel();
        var first = sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/home/user/Downloads");
        var second = sut.EnqueueDownload(ops, new DriveItem("/my-files/b.txt", "b.txt", IsFolder: false), "/home/user/Downloads");

        Assert.Equal(TransferStatus.Queued, sut.Items[1].Status);
        await sut.Items[1].CancelCommand.ExecuteAsync();
        Assert.Equal(TransferStatus.Cancelled, sut.Items[1].Status);

        gate.SetResult();
        await first;
        await second;

        Assert.Single(ops.Downloads); // only item[0]'s download actually ran
    }

    [Fact]
    public async Task CancellingAnInFlightItem_StopsIt()
    {
        var ops = new FakeDriveOperations();
        ops.NextCallHonorsCancellation = true;

        var sut = new TransferQueueViewModel();
        var enqueue = sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/home/user/Downloads");

        // Give ProcessQueueAsync a chance to reach Transferring before cancelling.
        while (sut.Items[0].Status != TransferStatus.Transferring)
        {
            await Task.Yield();
        }

        await sut.Items[0].CancelCommand.ExecuteAsync();
        await enqueue;

        Assert.Equal(TransferStatus.Cancelled, sut.Items[0].Status);
    }

    [Fact]
    public async Task Summary_ReflectsQueuedAndTransferringCounts()
    {
        var ops = new FakeDriveOperations();
        var gate = new TaskCompletionSource();
        ops.NextCallBlocksOn = gate.Task;

        var sut = new TransferQueueViewModel();
        Assert.Equal("No active transfers", sut.Summary);

        var first = sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/dl");
        _ = sut.EnqueueDownload(ops, new DriveItem("/my-files/b.txt", "b.txt", IsFolder: false), "/dl");

        while (sut.Items[0].Status != TransferStatus.Transferring)
        {
            await Task.Yield();
        }

        Assert.Equal("1 transferring · 1 queued", sut.Summary);

        gate.SetResult();
        await first;
    }

    [Fact]
    public void IdleQueue_HasNoActiveTransfer()
    {
        var sut = new TransferQueueViewModel();

        Assert.False(sut.HasActiveTransfer);
        Assert.Equal(string.Empty, sut.CurrentItemName);
        Assert.Equal(0, sut.CurrentProgress);
        Assert.False(sut.IsUpload);
        Assert.Equal(string.Empty, sut.CurrentTransferDescription);
    }

    [Fact]
    public async Task RunningDownload_ExposesNameAndDirection_AndGoesIdleWhenDone()
    {
        var ops = new FakeDriveOperations();
        var gate = new TaskCompletionSource();
        ops.NextCallBlocksOn = gate.Task;
        var sut = new TransferQueueViewModel();
        var raised = new List<string?>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        var run = sut.EnqueueDownload(ops, new DriveItem("/my-files/report.pdf", "report.pdf", IsFolder: false), "/dl");
        while (sut.Items[0].Status != TransferStatus.Transferring)
        {
            await Task.Yield();
        }

        Assert.True(sut.HasActiveTransfer);
        Assert.Equal("report.pdf", sut.CurrentItemName);
        Assert.False(sut.IsUpload);
        Assert.Equal(0, sut.CurrentProgress);
        Assert.True(sut.IsProgressIndeterminate);
        Assert.Equal("report.pdf", sut.CurrentTransferDescription);
        Assert.Contains(nameof(TransferQueueViewModel.HasActiveTransfer), raised);
        Assert.Contains(nameof(TransferQueueViewModel.CurrentItemName), raised);

        gate.SetResult();
        await run;

        Assert.False(sut.HasActiveTransfer);
        Assert.Equal(string.Empty, sut.CurrentItemName);
    }

    [Fact]
    public async Task RunningUpload_IsReportedAsAnUpload()
    {
        var ops = new FakeDriveOperations();
        var gate = new TaskCompletionSource();
        ops.NextCallBlocksOn = gate.Task;
        var sut = new TransferQueueViewModel();

        var run = sut.EnqueueUpload(ops, ["/local/photo.jpg"], "/my-files", UploadConflictStrategy.None);
        while (sut.Items[0].Status != TransferStatus.Transferring)
        {
            await Task.Yield();
        }

        Assert.True(sut.IsUpload);
        Assert.Equal("photo.jpg", sut.CurrentItemName);

        gate.SetResult();
        await run;
    }

    [Fact]
    public async Task Progress_IsTheShareOfFinishedItems_AndIgnoresFailedAndCancelled()
    {
        var ops = new FakeDriveOperations();
        var sut = new TransferQueueViewModel();

        await sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/dl");
        Assert.Equal(1, sut.CurrentProgress); // nothing live left, so everything counted is done

        ops.NextCallThrows = new DriveException("filesystem download", 1, string.Empty, "nope", "nope", DriveErrorKind.NotFound);
        await sut.EnqueueDownload(ops, new DriveItem("/my-files/b.txt", "b.txt", IsFolder: false), "/dl");
        Assert.Equal(1, sut.CurrentProgress); // the failed item is not live work

        var gate = new TaskCompletionSource();
        ops.NextCallBlocksOn = gate.Task;
        var running = sut.EnqueueDownload(ops, new DriveItem("/my-files/c.txt", "c.txt", IsFolder: false), "/dl");
        _ = sut.EnqueueDownload(ops, new DriveItem("/my-files/d.txt", "d.txt", IsFolder: false), "/dl");
        while (sut.Items[2].Status != TransferStatus.Transferring)
        {
            await Task.Yield();
        }

        Assert.Equal("c.txt", sut.CurrentItemName);
        Assert.Equal(1.0 / 3, sut.CurrentProgress, precision: 6); // a done; c running, d waiting
        Assert.False(sut.IsProgressIndeterminate);
        Assert.Equal("c.txt, 33 percent", sut.CurrentTransferDescription);

        gate.SetResult();
        await running;
    }

    [Fact]
    public async Task SingleItemBatch_IsIndeterminate_ButAThreeItemBatchIsNot()
    {
        var ops = new FakeDriveOperations();
        var sut = new TransferQueueViewModel();
        Assert.False(sut.IsProgressIndeterminate); // idle

        var gate = new TaskCompletionSource();
        ops.NextCallBlocksOn = gate.Task;
        var only = sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/dl");
        while (sut.Items[0].Status != TransferStatus.Transferring)
        {
            await Task.Yield();
        }

        Assert.True(sut.IsProgressIndeterminate);
        gate.SetResult();
        await only;
        Assert.False(sut.IsProgressIndeterminate); // idle again

        await sut.ClearFinishedCommand.ExecuteAsync();
        var gate2 = new TaskCompletionSource();
        ops.NextCallBlocksOn = gate2.Task;
        var first = sut.EnqueueDownload(ops, new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false), "/dl");
        _ = sut.EnqueueDownload(ops, new DriveItem("/my-files/b.txt", "b.txt", IsFolder: false), "/dl");
        _ = sut.EnqueueDownload(ops, new DriveItem("/my-files/c.txt", "c.txt", IsFolder: false), "/dl");
        while (sut.Items[0].Status != TransferStatus.Transferring)
        {
            await Task.Yield();
        }

        Assert.False(sut.IsProgressIndeterminate);
        Assert.Equal("a.txt, 0 percent", sut.CurrentTransferDescription);

        gate2.SetResult();
        await first;
    }

    /// <summary>A minimal <see cref="IDriveOperations"/> the queue can be driven against directly, without a real CLI in the loop.</summary>
    private sealed class FakeDriveOperations : IDriveOperations
    {
        public List<(IReadOnlyList<string> Paths, string Target, UploadConflictStrategy Strategy)> Uploads { get; } = [];

        public List<(string Path, string Folder)> Downloads { get; } = [];

        public Exception? NextCallThrows { get; set; }

        public Task? NextCallBlocksOn { get; set; }

        public bool NextCallHonorsCancellation { get; set; }

        public Task<IReadOnlyList<DriveItem>> ListFolderAsync(string path, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task DownloadFileAsync(string path, string localFolder, CancellationToken cancellationToken = default)
        {
            Downloads.Add((path, localFolder));
            await RunNextCallBehaviorAsync(cancellationToken);
        }

        public async Task UploadFilesAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy = UploadConflictStrategy.None, CancellationToken cancellationToken = default)
        {
            Uploads.Add((localPaths, parentPath, strategy));
            await RunNextCallBehaviorAsync(cancellationToken);
        }

        public Task TrashItemAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RenameItemAsync(string path, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MoveItemsAsync(IReadOnlyList<string> paths, string targetParentPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task CopyItemAsync(string sourcePath, string targetParentPath, string? newName = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateShareLinkAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private async Task RunNextCallBehaviorAsync(CancellationToken cancellationToken)
        {
            if (NextCallThrows is { } ex)
            {
                NextCallThrows = null;
                throw ex;
            }

            if (NextCallHonorsCancellation)
            {
                NextCallHonorsCancellation = false;
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return;
            }

            if (NextCallBlocksOn is { } gate)
            {
                NextCallBlocksOn = null;
                await gate;
            }
        }
    }
}
