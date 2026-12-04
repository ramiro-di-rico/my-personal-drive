using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.Views.Dialogs;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The "Copy to another drive" dialog (docs/archive/PLAN-CLOUD-TRANSFER.md T2), opened over the real main
/// window: nothing runs past its edge in any shipped language, and its two buttons return what the
/// view model expects.
/// </summary>
public class CopyToDriveDialogTests : UiTestBase
{
    private static readonly IReadOnlyList<CopyDestination> Destinations =
    [
        new(ProviderId.OneDrive, "OneDrive", "/", (_, _) => Task.FromResult<IReadOnlyList<DriveItem>>([])),
        new(ProviderId.Proton, "Proton Drive", "/my-files", (_, _) => Task.FromResult<IReadOnlyList<DriveItem>>([])),
    ];

    private (Window Dialog, Task<CopyToDriveRequest?> Result) Open(bool canKeepInSync = false)
    {
        var (window, _) = ShowReady();
        var result = CopyToDriveDialog.ShowAsync(window, "Photos", Destinations, canKeepInSync);
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Single();
        dialog.Measure(new Size(dialog.Width, double.PositiveInfinity));
        dialog.Arrange(new Rect(dialog.DesiredSize));
        dialog.UpdateLayout();
        return (dialog, result);
    }

    private static Button ButtonLabelled(Window dialog, string key)
        => dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Localizer.Instance.T(key)));

    [AvaloniaTheory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("it")]
    public void EveryControl_FitsInsideTheDialog(string language)
    {
        var previous = Localizer.Instance.Current.Code;
        Localizer.Instance.SetLanguage(language);
        try
        {
            var (dialog, _) = Open();

            var overflowing = dialog.GetVisualDescendants()
                .OfType<Control>()
                .Where(control => control is TextBlock or Button or RadioButton or ComboBox && control.IsEffectivelyVisible)
                .Where(control => control.TranslatePoint(new Point(control.Bounds.Width, 0), dialog) is { } right && right.X > dialog.Bounds.Width + 0.5)
                .Select(control => $"{control.GetType().Name} '{(control as TextBlock)?.Text ?? (control as ContentControl)?.Content}'")
                .ToList();

            Assert.True(overflowing.Count == 0, $"Past the dialog's right edge in {language}: {string.Join(", ", overflowing)}");
            dialog.Close();
        }
        finally
        {
            Localizer.Instance.SetLanguage(previous);
        }
    }

    [AvaloniaFact]
    public async Task Copy_ReturnsTheFirstDrive_ItsRoot_AndSkip_ByDefault()
    {
        var (dialog, result) = Open();

        ButtonLabelled(dialog, StringKeys.Dialog.CopyToDriveCopy).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(new CopyToDriveRequest(ProviderId.OneDrive, "/", UploadConflictStrategy.Skip), await result);
    }

    [AvaloniaFact]
    public async Task Cancel_ReturnsNothing()
    {
        var (dialog, result) = Open();

        ButtonLabelled(dialog, StringKeys.Common.Cancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Null(await result);
    }

    [AvaloniaFact]
    public async Task KeepInSync_IsDisabled_ForASelectionThatIsNotOneFolder()
    {
        var (dialog, result) = Open(canKeepInSync: false);

        var keep = dialog.GetVisualDescendants().OfType<CheckBox>().Single(box => Equals(box.Content, Localizer.Instance.T(StringKeys.Dialog.CopyToDriveKeepInSync)));
        Assert.False(keep.IsEnabled);

        ButtonLabelled(dialog, StringKeys.Common.Cancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        await result;
    }

    [AvaloniaFact]
    public async Task KeepInSync_RevealsTheMirrorChoice_AndAsksForAPair()
    {
        var (dialog, result) = Open(canKeepInSync: true);
        var boxes = dialog.GetVisualDescendants().OfType<CheckBox>().ToList();
        var keep = boxes.Single(box => Equals(box.Content, Localizer.Instance.T(StringKeys.Dialog.CopyToDriveKeepInSync)));
        var mirror = boxes.Single(box => Equals(box.Content, Localizer.Instance.T(StringKeys.Dialog.CopyToDriveMirror)));
        Assert.False(mirror.IsVisible);

        keep.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(mirror.IsVisible);
        mirror.IsChecked = false;

        ButtonLabelled(dialog, StringKeys.Dialog.CopyToDriveCopy).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(new CopyToDriveRequest(ProviderId.OneDrive, "/", UploadConflictStrategy.Skip, KeepInSync: true, MirrorDeletes: false), await result);
    }
}
