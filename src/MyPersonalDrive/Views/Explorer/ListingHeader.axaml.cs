using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Local;

namespace MyPersonalDrive.Views.Explorer;

/// <summary>
/// The sortable column header row above a listing (docs/archive/PLAN-UX-ROUND-6.md, C3). The column
/// contract, and what the host pane has to do, is the comment at the top of
/// <c>ListingHeader.axaml</c>.
///
/// Its bindable surface is the styled properties below: four sort commands, four "sorted by"
/// flags and the direction. They are filled in automatically from the DataContext when that is the
/// cloud pane's <see cref="MainWindowViewModel"/> or the local pane's
/// <see cref="LocalExplorerViewModel"/> (the two expose the same members under the same names, and
/// a compiled binding can only name one of them), and can be set or bound directly otherwise.
/// Code-behind only for what needs the visual tree and the formatted accessible names.
/// </summary>
public partial class ListingHeader : UserControl
{
    public static readonly StyledProperty<ICommand?> SortByNameCommandProperty = AvaloniaProperty.Register<ListingHeader, ICommand?>(nameof(SortByNameCommand));
    public static readonly StyledProperty<ICommand?> SortBySizeCommandProperty = AvaloniaProperty.Register<ListingHeader, ICommand?>(nameof(SortBySizeCommand));
    public static readonly StyledProperty<ICommand?> SortByModifiedCommandProperty = AvaloniaProperty.Register<ListingHeader, ICommand?>(nameof(SortByModifiedCommand));
    public static readonly StyledProperty<ICommand?> SortByKindCommandProperty = AvaloniaProperty.Register<ListingHeader, ICommand?>(nameof(SortByKindCommand));
    public static readonly StyledProperty<bool> IsSortedByNameProperty = AvaloniaProperty.Register<ListingHeader, bool>(nameof(IsSortedByName));
    public static readonly StyledProperty<bool> IsSortedBySizeProperty = AvaloniaProperty.Register<ListingHeader, bool>(nameof(IsSortedBySize));
    public static readonly StyledProperty<bool> IsSortedByModifiedProperty = AvaloniaProperty.Register<ListingHeader, bool>(nameof(IsSortedByModified));
    public static readonly StyledProperty<bool> IsSortedByKindProperty = AvaloniaProperty.Register<ListingHeader, bool>(nameof(IsSortedByKind));
    public static readonly StyledProperty<bool> SortDescendingProperty = AvaloniaProperty.Register<ListingHeader, bool>(nameof(SortDescending));

    /// <summary>False on the local pane's header: its rows have no Actions column, so the header drops it too.</summary>
    public static readonly StyledProperty<bool> ShowActionsProperty = AvaloniaProperty.Register<ListingHeader, bool>(nameof(ShowActions), defaultValue: true);

    /// <summary>The width the listing's vertical scrollbar takes, as right margin; 0 for an overlay scrollbar.</summary>
    public static readonly StyledProperty<double> GutterWidthProperty = AvaloniaProperty.Register<ListingHeader, double>(nameof(GutterWidth));

    private INotifyPropertyChanged? _source;
    private ColumnDefinition? _actionsColumn;
    private bool _actionsColumnPresent = true;

    public ListingHeader()
    {
        InitializeComponent();
        _actionsColumn = Columns.ColumnDefinitions[^1];
        RefreshAutomation();
    }

    public ICommand? SortByNameCommand { get => GetValue(SortByNameCommandProperty); set => SetValue(SortByNameCommandProperty, value); }

    public ICommand? SortBySizeCommand { get => GetValue(SortBySizeCommandProperty); set => SetValue(SortBySizeCommandProperty, value); }

    public ICommand? SortByModifiedCommand { get => GetValue(SortByModifiedCommandProperty); set => SetValue(SortByModifiedCommandProperty, value); }

    public ICommand? SortByKindCommand { get => GetValue(SortByKindCommandProperty); set => SetValue(SortByKindCommandProperty, value); }

    public bool IsSortedByName { get => GetValue(IsSortedByNameProperty); set => SetValue(IsSortedByNameProperty, value); }

    public bool IsSortedBySize { get => GetValue(IsSortedBySizeProperty); set => SetValue(IsSortedBySizeProperty, value); }

    public bool IsSortedByModified { get => GetValue(IsSortedByModifiedProperty); set => SetValue(IsSortedByModifiedProperty, value); }

    public bool IsSortedByKind { get => GetValue(IsSortedByKindProperty); set => SetValue(IsSortedByKindProperty, value); }

    public bool SortDescending { get => GetValue(SortDescendingProperty); set => SetValue(SortDescendingProperty, value); }

    public bool ShowActions { get => GetValue(ShowActionsProperty); set => SetValue(ShowActionsProperty, value); }

    public double GutterWidth { get => GetValue(GutterWidthProperty); set => SetValue(GutterWidthProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Subscribed only while on screen: the localizer is a process-lifetime singleton, and a
        // handler left on it by a header that is gone would keep that header alive.
        Localizer.Instance.LanguageChanged += OnLanguageChanged;
        SyncFromDataContext();
        RefreshAutomation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Localizer.Instance.LanguageChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_source is not null)
        {
            _source.PropertyChanged -= OnSourcePropertyChanged;
        }

        _source = DataContext as INotifyPropertyChanged;
        if (_source is not null)
        {
            _source.PropertyChanged += OnSourcePropertyChanged;
        }

        SyncFromDataContext();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsSortedByNameProperty
            || change.Property == IsSortedBySizeProperty
            || change.Property == IsSortedByModifiedProperty
            || change.Property == SortDescendingProperty)
        {
            RefreshAutomation();
        }
        else if (change.Property == ShowActionsProperty)
        {
            ApplyActionsColumn();
        }
        else if (change.Property == GutterWidthProperty)
        {
            Gutter.Width = Math.Max(0, GutterWidth);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => RefreshAutomation();

    private void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e) => SyncFromDataContext();

    /// <summary>
    /// Copies the sort members of whichever known view model this header sits under. SetCurrentValue,
    /// so a caller that bound a property explicitly still wins on the properties it bound.
    /// </summary>
    private void SyncFromDataContext()
    {
        switch (DataContext)
        {
            case MainWindowViewModel cloud:
                Apply(cloud.SortByNameCommand, cloud.SortBySizeCommand, cloud.SortByModifiedCommand, cloud.SortByKindCommand,
                    cloud.IsSortedByName, cloud.IsSortedBySize, cloud.IsSortedByModified, cloud.IsSortedByKind, cloud.SortDescending);
                break;
            case LocalExplorerViewModel local:
                Apply(local.SortByNameCommand, local.SortBySizeCommand, local.SortByModifiedCommand, local.SortByKindCommand,
                    local.IsSortedByName, local.IsSortedBySize, local.IsSortedByModified, local.IsSortedByKind, local.SortDescending);
                break;
        }
    }

    private void Apply(ICommand name, ICommand size, ICommand modified, ICommand kind, bool byName, bool bySize, bool byModified, bool byKind, bool descending)
    {
        SetCurrentValue(SortByNameCommandProperty, name);
        SetCurrentValue(SortBySizeCommandProperty, size);
        SetCurrentValue(SortByModifiedCommandProperty, modified);
        SetCurrentValue(SortByKindCommandProperty, kind);
        SetCurrentValue(IsSortedByNameProperty, byName);
        SetCurrentValue(IsSortedBySizeProperty, bySize);
        SetCurrentValue(IsSortedByModifiedProperty, byModified);
        SetCurrentValue(IsSortedByKindProperty, byKind);
        SetCurrentValue(SortDescendingProperty, descending);
    }

    /// <summary>
    /// Removes or restores the Actions column. Removed rather than set to 0 wide: a zero-width
    /// column still gets its 8 px of column spacing, which would push Size 8 px left of the rows'.
    /// </summary>
    private void ApplyActionsColumn()
    {
        if (ShowActions == _actionsColumnPresent)
        {
            return;
        }

        if (ShowActions)
        {
            Columns.ColumnDefinitions.Add(_actionsColumn!);
        }
        else
        {
            Columns.ColumnDefinitions.Remove(_actionsColumn!);
        }

        _actionsColumnPresent = ShowActions;
    }

    /// <summary>"Name, sorted ascending", "Name, sorted descending" or "Name, click to sort", on the button and its help text.</summary>
    private void RefreshAutomation()
    {
        NameLabel.Text = Localizer.Instance.T(StringKeys.Common.Name);
        ModifiedLabel.Text = Localizer.Instance.T(StringKeys.Common.Modified);
        SizeLabel.Text = Localizer.Instance.T(StringKeys.Common.Size);
        SyncLabel.Text = Localizer.Instance.T(StringKeys.Explorer.ColumnSync);
        SortByTypeItem.Header = Localizer.Instance.T(StringKeys.Explorer.ColumnSortByType);

        Describe(NameHeader, Localizer.Instance.T(StringKeys.Common.Name), IsSortedByName);
        Describe(ModifiedHeader, Localizer.Instance.T(StringKeys.Common.Modified), IsSortedByModified);
        Describe(SizeHeader, Localizer.Instance.T(StringKeys.Common.Size), IsSortedBySize);
    }

    private void Describe(Button header, string column, bool sorted)
    {
        var text = sorted
            ? Localizer.Instance.F(SortDescending ? StringKeys.Explorer.ColumnSortedDescA11y : StringKeys.Explorer.ColumnSortedAscA11y, column)
            : Localizer.Instance.F(StringKeys.Explorer.ColumnSortableA11y, column);
        AutomationProperties.SetName(header, text);
        AutomationProperties.SetHelpText(header, text);
    }
}
