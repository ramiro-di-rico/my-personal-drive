using Avalonia.Controls;

namespace MyPersonalDrive.Views;

/// <summary>
/// The cloud file pane of the explorer: the column header and the listing. It composes the two;
/// the window reaches it only to put the keyboard cursor somewhere.
/// </summary>
public partial class CloudPane : UserControl
{
    public CloudPane()
    {
        InitializeComponent();
    }

    /// <summary>Gives the list focus so arrow keys and Enter work without a click first.</summary>
    public void FocusList()
    {
        // CloudListings.FocusList focuses the ListBox itself, which is not focusable in Avalonia 12, so
        // the row is the target here.
        if (!ExplorerView.FocusListing(CloudListingsView.FindControl<ListBox>("ListModeListing")))
        {
            CloudListingsView.FocusList();
        }
    }
}
