using Avalonia.Controls;
using MyPersonalDrive.ViewModels.Shell;

namespace MyPersonalDrive.Views.Shell;

/// <summary>The left sidebar: New, Sync, Transfers, locations, storage and Settings (docs/archive/PLAN-UX-ROUND-6.md, C1).</summary>
public partial class Sidebar : UserControl
{
    private SidebarViewModel? _viewModel;

    public Sidebar()
    {
        InitializeComponent();
    }

    /// <summary>
    /// "This computer" was activated. Moving focus into the local pane is a view concern, and the
    /// pane lives outside the sidebar, so the window that hosts both handles this (I1).
    /// </summary>
    public event EventHandler? FocusLocalPaneRequested;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel is not null)
        {
            _viewModel.FocusLocalPaneRequested -= OnFocusLocalPaneRequested;
        }

        _viewModel = DataContext as SidebarViewModel;
        if (_viewModel is not null)
        {
            _viewModel.FocusLocalPaneRequested += OnFocusLocalPaneRequested;
        }
    }

    private void OnFocusLocalPaneRequested(object? sender, EventArgs e)
        => FocusLocalPaneRequested?.Invoke(this, e);
}
