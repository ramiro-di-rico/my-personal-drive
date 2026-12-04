using Avalonia.Controls;
using Avalonia.Threading;
using MyPersonalDrive.ViewModels;

namespace MyPersonalDrive.Views;

/// <summary>
/// The file viewer panel laid over the listing: text, image and PDF previews. Markup, plus the zoom
/// slider's end-of-gesture hook — the view model persists the zoom, but only the view knows when a
/// drag has finished — and focus for the text editor when it opens.
/// </summary>
public partial class FilePreviewPanel : UserControl
{
    public FilePreviewPanel()
    {
        InitializeComponent();

        // One write per gesture, not one per tick — the same reasoning as the console's resize
        // handle (docs/archive/PLAN-UX-ROUND-4.md Y6). PointerCaptureLost is the slider's end-of-drag;
        // LostFocus covers the arrow keys, which change the value without a pointer ever being
        // involved.
        ViewerZoomSlider.PointerCaptureLost += (_, _) => CommitZoom();
        ViewerZoomSlider.LostFocus += (_, _) => CommitZoom();

        // Edit should leave the caret in the text, ready to type, not on the button that was just
        // clicked (which is hidden by then). Posted: a control becoming visible can't take focus
        // until it has been laid out.
        ViewerEditor.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && ViewerEditor.IsVisible)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    ViewerEditor.CaretIndex = 0;
                    ViewerEditor.Focus();
                });
            }
        };
    }

    private void CommitZoom()
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.Preview.CommitViewerZoom();
        }
    }
}
