using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Views;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The text editor in the viewer, through the real window: Edit puts the caret in the text, the
/// window's explorer shortcuts stay out of the way while it is open, Ctrl+S saves and Escape leaves.
/// </summary>
public class TextEditorKeyboardTests : UiTestBase
{
    private sealed class EditableText : ITextFilePreviewLoader, ITextFileSaver
    {
        public List<string> Saved { get; } = [];

        public Task<TextFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
            => Task.FromResult(new TextFilePreview(item.Path, item.Name, "hello\n", 1, 6, false, false, "UTF-8"));

        public Task<TextFileSaveResult> SaveAsync(DriveItem opened, string text, string encodingName, bool overwriteRemoteChanges, CancellationToken cancellationToken = default)
        {
            Saved.Add(text);
            return Task.FromResult(new TextFileSaveResult(TextFileSaveOutcome.Saved, opened, text.Length));
        }

        public Task<DriveItem> CreateAsync(string parentPath, string name, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [AvaloniaFact]
    public async Task TheEditor_TakesFocus_OwnsTheKeyboard_SavesOnCtrlS_AndLeavesOnEscape()
    {
        var (window, viewModel) = ShowReady();
        var text = new EditableText();
        viewModel.Preview.SetLoaders(text, null, null);
        await viewModel.Preview.PreviewItemAsync(RemoteItem("notes.md"));
        Pump(window);

        var panel = window.GetVisualDescendants().OfType<FilePreviewPanel>().Single();
        var editor = panel.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "ViewerEditor");
        Assert.False(editor.IsEffectivelyVisible);

        await viewModel.Preview.EditCommand.ExecuteAsync();
        Pump(window);

        Assert.True(editor.IsEffectivelyVisible);
        var focused = FocusedElement(window);
        Assert.True(ReferenceEquals(focused, editor) || focused?.FindAncestorOfType<TextBox>() == editor,
            $"Edit left the focus on {focused?.GetType().Name ?? "nothing"}, not in the editor.");

        // F5 would re-list the folder behind the editor; it must not reach the explorer now.
        var callsBefore = Executor.Calls.Count;
        Press(window, Key.F5);
        Assert.Equal(callsBefore, Executor.Calls.Count);

        viewModel.Preview.EditorText = "hello, edited\n";
        Press(window, Key.S, RawInputModifiers.Control);
        Assert.Equal(["hello, edited\n"], text.Saved);
        Assert.True(viewModel.Preview.IsEditing);

        Press(window, Key.Escape);
        Assert.False(viewModel.Preview.IsEditing);
        Assert.True(viewModel.Preview.IsViewerVisible); // Escape left the editor, not the viewer
        Assert.Equal("hello, edited\n", viewModel.Preview.ViewerText);
    }

    /// <summary>
    /// Going somewhere else closes the viewer, so what was clicked is what shows: a folder opened
    /// from the listing, and a sidebar location even when it is the provider already on screen.
    /// </summary>
    [AvaloniaFact]
    public async Task OpeningAFolderOrClickingALocation_ClosesTheViewer()
    {
        var (window, viewModel) = ShowReady();
        viewModel.Preview.SetLoaders(new EditableText(), null, null);
        viewModel.DisplayItems([new DriveItem("/my-files/Docs", "Docs", IsFolder: true)]);
        await viewModel.Preview.PreviewItemAsync(RemoteItem("notes.md"));
        Pump(window);
        Assert.True(viewModel.Preview.IsViewerVisible);

        var folder = Assert.Single(viewModel.RootItems, node => node.Item.IsFolder);
        await folder.ActivateCommand.ExecuteAsync();
        Pump(window);
        Assert.False(viewModel.Preview.IsViewerVisible);

        await viewModel.Preview.PreviewItemAsync(RemoteItem("notes.md"));
        Pump(window);
        var sidebar = (MyPersonalDrive.ViewModels.Shell.SidebarViewModel)window.GetVisualDescendants()
            .OfType<MyPersonalDrive.Views.Shell.Sidebar>().Single().DataContext!;
        var current = sidebar.Locations.First(location => location.Provider is not null);
        await current.ActivateCommand.ExecuteAsync();
        Pump(window);
        Assert.False(viewModel.Preview.IsViewerVisible);
    }
}
