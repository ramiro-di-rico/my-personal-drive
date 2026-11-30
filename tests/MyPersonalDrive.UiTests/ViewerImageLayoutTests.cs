using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Views;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The image viewer below 100 % zoom: a tall receipt at 38 % used to be drawn against the right edge
/// of the viewer and cut off there, with the rest of the panel empty.
/// </summary>
public class ViewerImageLayoutTests : UiTestBase
{
    private sealed class CannedImage : IImageFilePreviewLoader
    {
        public Task<ImageFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
            => Task.FromResult(new ImageFilePreview(item.Path, item.Name, [0x89, 0x50, 0x4E, 0x47], 4));
    }

    private sealed class CannedPdf : IPdfFilePreviewLoader
    {
        public Task<PdfFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
            => Task.FromResult(new PdfFilePreview(item.Path, item.Name, [[0x89, 0x50, 0x4E, 0x47]], 1));
    }

    [AvaloniaTheory]
    [InlineData(0.38)]
    [InlineData(0.25)]
    [InlineData(1.0)]
    public async Task AZoomedImage_IsCenteredInTheViewer_AndNotCutOffSideways(double zoom)
    {
        var (window, viewModel) = ShowReady();
        viewModel.DisplayItems([RemoteItem("comprobante.jpg")]);
        viewModel.Preview.SetLoaders(null, new CannedImage(), null);
        await viewModel.Preview.PreviewItemAsync(RemoteItem("comprobante.jpg"));
        viewModel.Preview.ViewerZoom = zoom;
        Pump(window);

        var panel = window.GetVisualDescendants().OfType<FilePreviewPanel>().Single();
        var image = panel.GetVisualDescendants().OfType<Image>().Single(candidate => candidate.IsEffectivelyVisible);

        // Headless decoding gives every bitmap 1x1, so Stretch="Uniform" draws it square; a fixed size
        // stands in for a large photo.
        image.Width = 1000;
        image.Height = 1000;
        Pump(window);

        var viewport = image.FindAncestorOfType<ScrollViewer>()!;
        var viewportBounds = BoundsIn(window, viewport);
        var imageBounds = DrawnBoundsIn(window, image);

        Assert.Equal(1000 * zoom, imageBounds.Width, 1);
        AssertCenteredOrStartAligned(imageBounds.Left, imageBounds.Right, viewportBounds.Left, viewportBounds.Right, "horizontally");
        AssertCenteredOrStartAligned(imageBounds.Top, imageBounds.Bottom, viewportBounds.Top, viewportBounds.Bottom, "vertically");
    }

    [AvaloniaFact]
    public async Task AZoomedPdfPage_IsCenteredSideways_AndStartsAtTheTop()
    {
        var (window, viewModel) = ShowReady();
        viewModel.DisplayItems([RemoteItem("factura.pdf")]);
        viewModel.Preview.SetLoaders(null, null, new CannedPdf());
        await viewModel.Preview.PreviewItemAsync(RemoteItem("factura.pdf"));
        viewModel.Preview.ViewerZoom = 0.38;
        Pump(window);

        var panel = window.GetVisualDescendants().OfType<FilePreviewPanel>().Single();
        var page = panel.GetVisualDescendants().OfType<Image>().Single(candidate => candidate.IsEffectivelyVisible);
        page.Width = 1000;
        page.Height = 1000;
        Pump(window);

        var viewportBounds = BoundsIn(window, page.FindAncestorOfType<ScrollViewer>()!);
        var pageBounds = DrawnBoundsIn(window, page);

        Assert.Equal(380, pageBounds.Width, 1);
        AssertCenteredOrStartAligned(pageBounds.Left, pageBounds.Right, viewportBounds.Left, viewportBounds.Right, "horizontally");
        Assert.True(Math.Abs(pageBounds.Top - viewportBounds.Top) <= 0.5, $"The first page starts at {pageBounds.Top:F1}, not at the top of the viewer {viewportBounds.Top:F1}.");
    }

    /// <summary>
    /// Smaller than the viewer: inside it and centered. Larger: starting at the viewer's edge, with
    /// the rest reached by scrolling.
    /// </summary>
    private static void AssertCenteredOrStartAligned(double start, double end, double viewStart, double viewEnd, string axis)
    {
        if (end - start <= viewEnd - viewStart)
        {
            Assert.True(start >= viewStart - 0.5 && end <= viewEnd + 0.5,
                $"The image ({start:F1}..{end:F1}) runs outside the viewer ({viewStart:F1}..{viewEnd:F1}) {axis}.");
            var before = start - viewStart;
            var after = viewEnd - end;
            Assert.True(Math.Abs(before - after) <= 1, $"The image is not centered {axis}: {before:F1} px before, {after:F1} px after.");
        }
        else
        {
            Assert.True(Math.Abs(start - viewStart) <= 0.5, $"An image larger than the viewer {axis} starts at {start:F1}, not at the viewer's edge {viewStart:F1}.");
        }
    }

    /// <summary>
    /// Where the control is actually drawn. <see cref="UiTestBase.BoundsIn"/> pairs the origin with the
    /// untransformed size, which is the wrong rectangle for anything inside a LayoutTransformControl.
    /// </summary>
    private static Rect DrawnBoundsIn(Window window, Visual visual)
        => new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(window)!.Value);
}
