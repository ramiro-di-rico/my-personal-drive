using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Views;

/// <summary>
/// What the cloud and local panes share for row gestures: the in-process drag formats, the
/// hit-testing that finds the node under the pointer, the Ctrl/Shift selection gesture and the
/// drop badge's wording. Each pane owns its own drag-and-drop handlers; the two directions only
/// have to agree on this.
/// </summary>
internal static class RowGestures
{
    private static Localizer Loc => Localizer.Instance;

    // In-process only — never crosses the app boundary, so an arbitrary string identifier (not a
    // registered clipboard/OS format) is fine as the payload's identity.
    internal static readonly DataFormat<string[]> LocalPathsDataFormat = DataFormat.CreateInProcessFormat<string[]>("application/x-mypersonaldrive-local-paths");

    // How far the pointer has to move, while pressed, before a local-pane row press is treated as
    // a drag rather than the click that navigates into a folder (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md
    // Task 5 Phase 2). Below this, the release still reaches the row and its tap (RowTap) runs normally.
    internal const double DragStartThresholdPixels = 4;

    // Same in-process-only reasoning as LocalPathsDataFormat, for the opposite direction
    // (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 5 Phase 3).
    internal static readonly DataFormat<DriveItem[]> CloudItemsDataFormat = DataFormat.CreateInProcessFormat<DriveItem[]>("application/x-mypersonaldrive-cloud-items");

    /// <summary>
    /// The node a pointer event landed on, whichever container materialized it — a ListBoxItem in
    /// list mode, a tile Border in the other two. DataContext is inherited, so walking up from the
    /// hit element (usually a TextBlock or a Path) finds the node without knowing the container
    /// type at all.
    /// </summary>
    internal static T? NodeUnder<T>(object? source) where T : class
    {
        var visual = source as Visual;
        while (visual is not null)
        {
            if (visual is StyledElement { DataContext: T node })
            {
                return node;
            }

            visual = visual.GetVisualParent();
        }

        return null;
    }

    /// <summary>
    /// The row or tile itself: the outermost element still bound to <paramref name="node"/>. The
    /// innermost one is whatever was hit, which is no use for a highlight class — that has to go on
    /// the container the .dropTarget styles select.
    /// </summary>
    internal static Control? ContainerFor(object? source, object node)
    {
        Control? outermost = null;
        var visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Control control && ReferenceEquals(control.DataContext, node))
            {
                outermost = control;
            }
            else if (outermost is not null)
            {
                break;
            }

            visual = visual.GetVisualParent();
        }

        return outermost;
    }

    /// <summary>
    /// Shared Ctrl/Shift-click routing for both panes' row-pressed handlers. Returns true (and
    /// marks the event handled) when a modifier gesture was recognized and acted on, so the caller
    /// skips its own plain-click handling (drag-start tracking, which would otherwise arm on a
    /// selection gesture too).
    /// </summary>
    internal static bool HandleMultiSelectGesture(PointerPressedEventArgs e, Action toggleSelection, Action selectRange)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            selectRange();
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            toggleSelection();
        }
        else
        {
            return false;
        }

        e.Handled = true;
        return true;
    }

    /// <summary>"the current folder" for the folder already open, otherwise that folder's own name.</summary>
    internal static string DisplayNameForDropTarget(string targetPath, string currentPath)
    {
        if (string.Equals(targetPath, currentPath, StringComparison.Ordinal))
        {
            return Loc.T(StringKeys.Drop.CurrentFolder);
        }

        var trimmed = targetPath.TrimEnd('/');
        var lastSeparator = trimmed.LastIndexOf('/');
        return lastSeparator >= 0 && lastSeparator < trimmed.Length - 1 ? trimmed[(lastSeparator + 1)..] : trimmed;
    }

    /// <summary>A drag that could not start or finish, surfaced in the status panel.</summary>
    internal static void ReportDragFailure(object? dataContext, Exception exception)
    {
        if (dataContext is MyPersonalDrive.ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.StatusMessage = Loc.F(StringKeys.Drop.Error, exception.Message);
        }
    }
}

/// <summary>
/// The plain click on a table row, attached to the row surface instead of a Button inside it.
///
/// A row used to be a <c>Button</c> whose <c>Command</c> was <c>SelectCommand</c>; the table rows
/// (docs/archive/PLAN-UX-ROUND-6.md C3) have no button chrome, so the row is a plain panel and this does what
/// the Button's Click did: a left tap on the row runs the command. It is an attached property so the
/// row templates, which are resource dictionaries with no code-behind, can declare it
/// (<c>views:RowTap.Command="{Binding SelectCommand}"</c>) in both panes.
///
/// What it deliberately does not do, because the Button used to do it for free or the panes handle
/// it elsewhere:
/// <list type="bullet">
///   <item>Ctrl/Shift taps. Those are the multi-select gestures and are consumed on the press by
///   <see cref="RowGestures.HandleMultiSelectGesture"/> at the listing; a selection gesture must not
///   also collapse the selection to one row.</item>
///   <item>Taps that land on a Button inside the row (the hover actions). Those run their own command.</item>
///   <item>Right clicks (the context menu) and double taps (the listing opens the row on
///   <c>DoubleTapped</c>, exactly as before; the first tap of a double click selects, as before).</item>
/// </list>
/// </summary>
internal sealed class RowTap : AvaloniaObject
{
    public static readonly AttachedProperty<ICommand?> CommandProperty =
        AvaloniaProperty.RegisterAttached<RowTap, Control, ICommand?>("Command");

    static RowTap() => CommandProperty.Changed.AddClassHandler<Control>(OnCommandChanged);

    public static ICommand? GetCommand(Control control) => control.GetValue(CommandProperty);

    public static void SetCommand(Control control, ICommand? value) => control.SetValue(CommandProperty, value);

    private static void OnCommandChanged(Control row, AvaloniaPropertyChangedEventArgs e)
    {
        // Idempotent: removing a handler that is not attached is a no-op, so a command that changes
        // (a recycled row container gets a new node) never stacks handlers.
        row.RemoveHandler(InputElement.TappedEvent, OnTapped);
        if (e.NewValue is ICommand)
        {
            row.AddHandler(InputElement.TappedEvent, OnTapped, RoutingStrategies.Bubble);
        }
    }

    private static void OnTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control row || GetCommand(row) is not { } command)
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        // A tap on one of the row's own buttons belongs to that button.
        for (var visual = e.Source as Visual; visual is not null && !ReferenceEquals(visual, row); visual = visual.GetVisualParent())
        {
            if (visual is Button)
            {
                return;
            }
        }

        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }
}
