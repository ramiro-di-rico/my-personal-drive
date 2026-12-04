namespace MyPersonalDrive.ViewModels;

/// <summary>The two tabs of the bottom drawer (docs/archive/PLAN-UX-ROUND-6.md D14, 03 §2.8).</summary>
public enum DrawerTab
{
    /// <summary>The CLI log: exact commands and live output. What the status bar toggle opens, and the default.</summary>
    Log,

    /// <summary>The transfer queue. What the sidebar's Transfers item opens.</summary>
    Transfers,
}
