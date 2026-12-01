namespace MyPersonalDrive.Models;

/// <summary>Which way a drag-and-drop transfer moves data. See docs/INTERFACE_IMPROVEMENT_PLAN.md Task 5.</summary>
public enum TransferDirection
{
    Upload,
    Download,

    /// <summary>From one cloud provider to another, through a local staging folder (docs/PLAN-CLOUD-TRANSFER.md T2).</summary>
    Copy
}
