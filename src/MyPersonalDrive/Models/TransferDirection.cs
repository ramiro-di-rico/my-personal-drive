namespace MyPersonalDrive.Models;

/// <summary>Which way a drag-and-drop transfer moves data. See docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 5.</summary>
public enum TransferDirection
{
    Upload,
    Download,

    /// <summary>From one cloud provider to another, through a local staging folder (docs/archive/PLAN-CLOUD-TRANSFER.md T2).</summary>
    Copy
}
