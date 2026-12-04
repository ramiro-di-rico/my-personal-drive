using MyPersonalDrive.Models;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.ViewModels;

/// <summary>One row in <see cref="TransferQueueViewModel"/> — a single drag-and-drop transfer's status. See docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 5.</summary>
public sealed class TransferItemViewModel : ObservableObject
{
    private readonly CancellationTokenSource _cts;
    private TransferStatus _status = TransferStatus.Queued;
    private string? _errorMessage;
    private string? _progressText;

    public TransferItemViewModel(TransferDirection direction, string sourceLabel, string targetLabel, CancellationTokenSource cts)
    {
        Direction = direction;
        SourceLabel = sourceLabel;
        TargetLabel = targetLabel;
        _cts = cts;
        CancelCommand = new AsyncCommand(CancelAsync, () => Status is TransferStatus.Queued or TransferStatus.Transferring);
    }

    public TransferDirection Direction { get; }

    public string SourceLabel { get; }

    public string TargetLabel { get; }

    /// <summary>Set only by <see cref="TransferQueueViewModel"/>'s runner and by this item's own <see cref="CancelCommand"/> — never bound to as a settable UI property.</summary>
    public TransferStatus Status
    {
        get => _status;
        internal set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(IsFinished));
                CancelCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusText => Status switch
    {
        TransferStatus.Queued => Localizer.Instance.T(StringKeys.Transfer.Queued),
        TransferStatus.Transferring => Direction switch
        {
            TransferDirection.Upload => Localizer.Instance.T(StringKeys.Transfer.Uploading),
            TransferDirection.Download => Localizer.Instance.T(StringKeys.Transfer.Downloading),
            _ => ProgressText ?? Localizer.Instance.T(StringKeys.Transfer.Copying),
        },
        TransferStatus.Done => Localizer.Instance.T(StringKeys.Transfer.Done),
        TransferStatus.Failed => Localizer.Instance.T(StringKeys.Transfer.Failed),
        TransferStatus.Cancelled => Localizer.Instance.T(StringKeys.Transfer.Cancelled),
        _ => Status.ToString()
    };

    /// <summary>
    /// What a running copy says about itself ("Copying 5 of 12…"), shown as <see cref="StatusText"/>
    /// while it runs. Set by the job, through <see cref="TransferQueueViewModel.EnqueueCopy"/>.
    /// </summary>
    public string? ProgressText
    {
        get => _progressText;
        internal set
        {
            if (SetProperty(ref _progressText, value))
            {
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        internal set => SetProperty(ref _errorMessage, value);
    }

    /// <summary>The exception behind a <see cref="TransferStatus.Failed"/> item, so a caller that awaited the transfer can report it with its real error kind instead of a rendered string.</summary>
    public Exception? Failure { get; internal set; }

    public bool IsFinished => Status is TransferStatus.Done or TransferStatus.Failed or TransferStatus.Cancelled;

    public AsyncCommand CancelCommand { get; }

    private Task CancelAsync()
    {
        _cts.Cancel();
        // Immediate feedback for a still-queued item: the queue runner won't get to it — and
        // therefore won't observe the cancellation and update Status itself — until every item
        // ahead of it finishes. A Transferring item's Status instead flips once the
        // OperationCanceledException the token produces actually unwinds out of the running call.
        if (Status == TransferStatus.Queued)
        {
            Status = TransferStatus.Cancelled;
        }

        return Task.CompletedTask;
    }
}
