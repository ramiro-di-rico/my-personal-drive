using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using PathShape = Avalonia.Controls.Shapes.Path;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// The Option B dialog material, once (docs/archive/PLAN-UX-ROUND-6.md C8, 03-COMPONENTS §3.1–3.5): pad 20,
/// a title in the <c>title</c> class, body text in the type-scale classes, fields as
/// <c>TextBox.field</c>, and a button row that is right-aligned with the primary last. The dialogs
/// are built in code, so every colour here is a resource lookup, never a literal, and every style
/// is a class from <c>Views/Styles/Controls.axaml</c>.
/// </summary>
internal static class DialogParts
{
    /// <summary>The status a heading glyph speaks for. The glyph shape always travels with the colour.</summary>
    internal enum Tone
    {
        None,
        Warning,
        Error,
        Syncing,
    }

    /// <summary>
    /// A resource lookup that follows the theme: the code-built twin of <c>{DynamicResource Key}</c>.
    /// A local binding outranks every style, so a glyph's stroke set here beats the Path.icon rule.
    /// </summary>
    internal static void Resource(AvaloniaObject target, AvaloniaProperty property, string key)
        => target[!property] = new DynamicResourceExtension(key);

    /// <summary>
    /// The dialog's surface: the canvas colour, pad 20 and <c>RadiusLarge</c> on an inner border. The
    /// window keeps the platform's own frame (no custom chrome), so the radius shows only where the
    /// platform draws no frame of its own.
    /// </summary>
    internal static Border Surface(Control content)
    {
        var surface = new Border { Padding = new Thickness(20), Child = content };
        Resource(surface, Border.BackgroundProperty, "CanvasBrush");
        Resource(surface, Border.CornerRadiusProperty, "RadiusLarge");
        return surface;
    }

    /// <summary>A dialog window that grows with its content (<paramref name="height"/> null) or has a fixed size.</summary>
    internal static Window Window(string title, double width, double? height, Control content)
    {
        var window = new Window
        {
            Title = title,
            Width = width,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = Surface(content),
        };

        if (height is { } fixedHeight)
        {
            window.Height = fixedHeight;
        }
        else
        {
            window.SizeToContent = SizeToContent.Height;
        }

        return window;
    }

    /// <summary>The usual stack: a heading, some text, a field, and the button row last.</summary>
    internal static StackPanel Stack(double spacing, params Control[] children)
    {
        var panel = new StackPanel { Spacing = spacing };
        panel.Children.AddRange(children);
        return panel;
    }

    /// <summary>
    /// For a fixed-size dialog: <paramref name="top"/> and <paramref name="buttons"/> keep their
    /// height and the list between them takes what is left, so the buttons sit at the bottom edge
    /// whatever the list holds.
    /// </summary>
    internal static DockPanel Docked(Control top, Control fill, Control buttons)
    {
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        top.Margin = new Thickness(0, 0, 0, 12);
        buttons.Margin = new Thickness(0, 16, 0, 0);
        return new DockPanel { LastChildFill = true, Children = { top, buttons, fill } };
    }

    /// <summary>The title, in the <c>title</c> class, with a status glyph before it when the dialog is a conflict, a failure or a confirmation.</summary>
    internal static Control Heading(string text, Tone tone = Tone.None)
    {
        var title = Text(text, "title");
        title.VerticalAlignment = VerticalAlignment.Center;

        var (iconKey, brushKey) = tone switch
        {
            Tone.Warning => ("IconWarning", "StatusWarningBrush"),
            Tone.Error => ("IconStatusFailed", "StatusErrorBrush"),
            Tone.Syncing => ("IconSync", "StatusSyncingBrush"),
            _ => (null, null),
        };

        return iconKey is null ? title : Glyphed(title, iconKey, brushKey!);
    }

    /// <summary>The conflict glyph, for the dialogs that ask the user to settle a clash.</summary>
    internal static Control ConflictHeading(string text)
        => Glyphed(Heading(text), "IconStatusConflict", "StatusWarningBrush");

    private static StackPanel Glyphed(Control title, string iconKey, string brushKey)
    {
        var glyph = Glyph(iconKey);
        Resource(glyph, Shape.StrokeProperty, brushKey);

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { glyph, title },
        };
    }

    /// <summary>A 16 px line icon from <c>Assets/Icons.axaml</c>, in the default icon stroke.</summary>
    private static PathShape Glyph(string iconKey)
    {
        var glyph = new PathShape { VerticalAlignment = VerticalAlignment.Center };
        glyph.Classes.Add("icon");
        Resource(glyph, PathShape.DataProperty, iconKey);
        return glyph;
    }

    /// <summary>A wrapped text block in one of the type-scale classes (body, secondary, caption, label, title, section, mono).</summary>
    internal static TextBlock Text(string text, string typeClass = "body")
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.Classes.Add(typeClass);
        return block;
    }

    /// <summary>A text input in the <c>field</c> style.</summary>
    internal static TextBox Field(TextBox box)
    {
        box.Classes.Add("field");
        return box;
    }

    /// <summary>The accent action: the one per dialog, always the last button of the row.</summary>
    internal static Button Primary(Button button)
    {
        button.Classes.Add("primary");
        return button;
    }

    /// <summary>
    /// The button row, right-aligned, in the order given: callers list the secondary buttons first and
    /// the primary last.
    /// </summary>
    internal static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0),
        };
        row.Children.AddRange(buttons);
        return row;
    }

    /// <summary>
    /// A dialog button. A minimum width rather than a fixed one: Italian's "Rinomina" and Spanish's
    /// "Cancelar" are different lengths and nothing should pin them.
    /// </summary>
    internal static Button Button(string content, double minWidth = 80)
        => new() { Content = content, MinWidth = minWidth };

    /// <summary>
    /// One folder in the remote folder browsers: a quiet, full-width, left-aligned button. The text
    /// already carries its own folder marker (dialog.remotebrowser.folder), so no glyph is added.
    /// </summary>
    internal static Button FolderRow(string text)
    {
        var row = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        row.Classes.Add("subtle");
        return row;
    }

    /// <summary>An icon-only button: a glyph, a screen-reader name and a tooltip, all from the same string.</summary>
    internal static Button IconButton(string iconKey, string name)
    {
        var button = new Button { Content = Glyph(iconKey) };
        button.Classes.Add("icon");
        Avalonia.Automation.AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

    /// <summary>A quiet well for machine-ish lists (file names, plan lines): the subtle fill, radius medium, pad 10.</summary>
    internal static Border Well(Control content)
    {
        var well = new Border { Padding = new Thickness(10), Child = content };
        Resource(well, Border.BackgroundProperty, "SubtleBrush");
        Resource(well, Border.CornerRadiusProperty, "RadiusMedium");
        return well;
    }

    /// <summary>One entry of a decision list: its content over a hairline, so a long list reads as rows.</summary>
    internal static Border Row(Control content)
    {
        var row = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 12), Child = content };
        Resource(row, Border.BorderBrushProperty, "LineBrush");
        return row;
    }

    /// <summary>A hairline rule between sections.</summary>
    internal static Border Rule()
    {
        var rule = new Border { Height = 1 };
        Resource(rule, Border.BackgroundProperty, "LineBrush");
        return rule;
    }
}
