using Avalonia.Controls;

namespace MyPersonalDrive.Views.Shell;

/// <summary>The 30 px status bar: connection, current transfer, last CLI command (docs/archive/PLAN-UX-ROUND-6.md, C2).</summary>
public partial class StatusBar : UserControl
{
    public StatusBar()
    {
        InitializeComponent();
    }
}
