using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MyPersonalDrive.ViewModels;

namespace MyPersonalDrive.Views;

/// <summary>
/// The path bar shared by the remote and local panes (docs/archive/PLAN-UX-ROUND-2.md §10). They were two
/// copies of the same markup, differing only in their heading, sharing only
/// <c>BreadcrumbSegmentViewModel</c> — mirror panes that did not look like mirrors.
///
/// The scroll-to-end behaviour moved in here from <see cref="MainWindow"/>'s code-behind, where it
/// was wired to the remote bar by <c>x:Name</c> and so could only ever apply to one of the two.
///
/// The Workspace shell (docs/archive/PLAN-UX-ROUND-6.md, C5; pack 03 §2.2) adds the collapse: when the whole path
/// does not fit the width the bar is given, the first crumb stays, the newest crumbs that fit stay, and
/// everything between becomes one "…" crumb whose menu lists what it hides. The scroll to the current folder
/// is kept as the fallback for a bar too narrow even for first, "…" and last.
/// </summary>
public partial class BreadcrumbBar : UserControl
{
    /// <summary>The widest a single crumb draws; its text trims past it. The collapse measures with the same number.</summary>
    public const double CrumbMaxWidth = 240;

    private const double CrumbFontSize = 14;

    // Crumb padding 6 + 6, and the chevron (14) with the two 2 px gaps around it.
    private const double CrumbPadding = 12;
    private const double SeparatorWidth = 18;

    private const string EllipsisGlyph = "…";

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<BreadcrumbBar, IEnumerable?>(nameof(ItemsSource));

    /// <summary>The heading above the segments — the provider's name, or the local pane's own label. Localizable, so it is bound rather than set (docs/archive/PLAN-UX-ROUND-3.md X8).</summary>
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<BreadcrumbBar, string?>(nameof(Label));

    public static readonly StyledProperty<Geometry?> IconProperty =
        AvaloniaProperty.Register<BreadcrumbBar, Geometry?>(nameof(Icon));

    /// <summary>
    /// The top bar's form: no heading line, and <see cref="Label"/> becomes the first crumb's text, so the
    /// provider's name leads the path instead of the root folder's own name.
    /// </summary>
    public static readonly StyledProperty<bool> IsInlineProperty =
        AvaloniaProperty.Register<BreadcrumbBar, bool>(nameof(IsInline));

    private INotifyCollectionChanged? _observed;
    private bool _rebuildQueued;

    public BreadcrumbBar()
    {
        Crumbs = new ObservableCollection<BreadcrumbCrumb>();
        InitializeComponent();
        CrumbList.AddHandler(Button.ClickEvent, OnCrumbClick);
    }

    /// <summary>What the list draws: the segments after the collapse.</summary>
    public ObservableCollection<BreadcrumbCrumb> Crumbs { get; }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public Geometry? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public bool IsInline
    {
        get => GetValue(IsInlineProperty);
        set => SetValue(IsInlineProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == BoundsProperty)
        {
            // Only a change of width moves the collapse; the height follows the content.
            if (change.GetOldValue<Rect>().Width != change.GetNewValue<Rect>().Width)
            {
                QueueRebuild();
            }

            return;
        }

        if (change.Property == LabelProperty || change.Property == IsInlineProperty)
        {
            QueueRebuild();
            return;
        }

        if (change.Property != ItemsSourceProperty)
        {
            return;
        }

        // Re-subscribed rather than subscribed once: the panes hand over a different collection when
        // the browsed account switches, and a stale subscription would scroll the wrong bar.
        if (_observed is not null)
        {
            _observed.CollectionChanged -= OnSegmentsChanged;
        }

        _observed = change.NewValue as INotifyCollectionChanged;
        if (_observed is not null)
        {
            _observed.CollectionChanged += OnSegmentsChanged;
        }

        QueueRebuild();
    }

    /// <summary>
    /// Deep paths would otherwise overflow the bar's width with no way to see the folder you're actually in.
    /// The middle collapses first (see <see cref="Rebuild"/>); what is left scrolls, and always to the current
    /// folder, which is what you care about after navigating. Posted after the items collection actually
    /// changes so the ScrollViewer's Extent already reflects the new content; setting Offset past the max
    /// clamps to the real end.
    /// </summary>
    private void OnSegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        QueueRebuild();
        Dispatcher.UIThread.Post(
            () => SegmentScroll.Offset = new Vector(double.MaxValue, 0),
            DispatcherPriority.Background);
    }

    /// <summary>Navigating clears and refills the segments one by one; rebuilding once after the burst is enough.</summary>
    private void QueueRebuild()
    {
        if (_rebuildQueued)
        {
            return;
        }

        _rebuildQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _rebuildQueued = false;
                Rebuild();
            },
            DispatcherPriority.Loaded);
    }

    private void Rebuild()
    {
        var segments = (ItemsSource ?? Array.Empty<BreadcrumbSegmentViewModel>())
            .OfType<BreadcrumbSegmentViewModel>()
            .ToList();
        var labels = segments
            .Select((segment, index) => index == 0 && IsInline && !string.IsNullOrEmpty(Label) ? Label : segment.Label)
            .ToList();

        // The segment from which the path is drawn in full again; the ones between the first and this are hidden.
        var tailStart = FirstDrawnTailIndex(labels, Bounds.Width);

        Crumbs.Clear();
        var index = 0;
        while (index < segments.Count)
        {
            if (index == 1 && tailStart > 1)
            {
                var hidden = segments.Skip(1).Take(tailStart - 1).ToList();
                Crumbs.Add(new BreadcrumbCrumb(EllipsisGlyph, null, isCurrent: false, showSeparator: true, hidden)
                {
                    Tooltip = string.Join(" / ", hidden.Select(segment => segment.Label)),
                });
                index = tailStart;
                continue;
            }

            Crumbs.Add(new BreadcrumbCrumb(labels[index], segments[index].OpenCommand, segments[index].IsCurrent, showSeparator: index > 0, hidden: null)
            {
                Tooltip = labels[index],
            });
            index++;
        }
    }

    /// <summary>
    /// The index of the first crumb drawn after the "…", or 1 when everything fits and nothing is hidden. The
    /// first crumb, the "…" and the last crumb always stay; older crumbs are dropped from the middle until the
    /// rest fit. A width is the measured text plus the crumb padding and the separator, which is what the
    /// template draws. An unmeasured bar (width 0, before the first layout) shows the whole path.
    /// </summary>
    private int FirstDrawnTailIndex(IReadOnlyList<string> labels, double available)
    {
        var count = labels.Count;
        if (count < 3 || available <= 0)
        {
            return 1;
        }

        var widths = labels.Select((label, i) => CrumbWidth(label, bold: i == count - 1, withSeparator: i > 0)).ToList();
        if (widths.Sum() <= available)
        {
            return 1;
        }

        var used = widths[0] + CrumbWidth(EllipsisGlyph, bold: false, withSeparator: true) + widths[^1];
        var start = count - 1;
        for (var i = count - 2; i >= 1; i--)
        {
            if (used + widths[i] > available)
            {
                break;
            }

            used += widths[i];
            start = i;
        }

        return start;
    }

    private double CrumbWidth(string label, bool bold, bool withSeparator)
    {
        var typeface = new Typeface(FontFamily, FontStyle.Normal, bold ? FontWeight.SemiBold : FontWeight.Normal);
        var text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, CrumbFontSize, Brushes.Black);
        return Math.Min(text.Width, CrumbMaxWidth) + CrumbPadding + (withSeparator ? SeparatorWidth : 0);
    }

    /// <summary>The "…" crumb has no folder of its own: it lists the crumbs it hides, each opening its folder.</summary>
    private void OnCrumbClick(object? sender, RoutedEventArgs e)
    {
        var button = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault();
        if (button?.DataContext is not BreadcrumbCrumb { Hidden: { } hidden })
        {
            return;
        }

        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var segment in hidden)
        {
            flyout.Items.Add(new MenuItem { Header = segment.Label, Command = segment.OpenCommand });
        }

        flyout.ShowAt(button);
        e.Handled = true;
    }
}

/// <summary>One crumb as drawn: a folder to open, the folder you are in, or the "…" that stands for the ones in between.</summary>
public sealed class BreadcrumbCrumb
{
    public BreadcrumbCrumb(string label, ICommand? command, bool isCurrent, bool showSeparator, IReadOnlyList<BreadcrumbSegmentViewModel>? hidden)
    {
        Label = label;
        Command = command;
        IsCurrent = isCurrent;
        ShowSeparator = showSeparator;
        Hidden = hidden;
    }

    public string Label { get; }

    public ICommand? Command { get; }

    /// <summary>The folder being browsed: drawn as text in TextPrimary SemiBold rather than as a button.</summary>
    public bool IsCurrent { get; }

    public bool IsLink => !IsCurrent;

    public bool ShowSeparator { get; }

    /// <summary>Set on the "…" crumb: the segments it stands for, oldest first.</summary>
    public IReadOnlyList<BreadcrumbSegmentViewModel>? Hidden { get; }

    /// <summary>The tooltip and the accessible name: the label, or for "…" the hidden path.</summary>
    public string Tooltip { get; init; } = string.Empty;
}
