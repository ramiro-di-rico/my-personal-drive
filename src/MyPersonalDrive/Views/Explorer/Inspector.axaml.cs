using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.ViewModels;

namespace MyPersonalDrive.Views.Explorer;

/// <summary>
/// The details panel on the right of the explorer (docs/archive/PLAN-UX-ROUND-6.md, C4). The layout and the
/// states are in <c>Inspector.axaml</c>; the DataContext is the <see cref="MainWindowViewModel"/>.
///
/// Code-behind only for what the view model does not expose: the one selected row. The row owns the
/// context-menu commands the More menu offers and the kind the preview glyph is drawn from, and the
/// view model keeps its selected node private. Everything else (the property list, the sync rows, the
/// batch commands) binds straight to the view model.
/// </summary>
public partial class Inspector : UserControl
{
    /// <summary>The one selected row, or null when none or several are selected.</summary>
    public static readonly StyledProperty<DriveNodeViewModel?> SelectedNodeProperty =
        AvaloniaProperty.Register<Inspector, DriveNodeViewModel?>(nameof(SelectedNode));

    public static readonly StyledProperty<FileKind> SelectedFileKindProperty =
        AvaloniaProperty.Register<Inspector, FileKind>(nameof(SelectedFileKind), FileKind.Other);

    public static readonly StyledProperty<bool> IsFileSelectedProperty =
        AvaloniaProperty.Register<Inspector, bool>(nameof(IsFileSelected));

    public static readonly StyledProperty<bool> IsFolderSelectedProperty =
        AvaloniaProperty.Register<Inspector, bool>(nameof(IsFolderSelected));

    /// <summary>The name of the folder being listed, from its path.</summary>
    public static IValueConverter FolderName { get; } = new FolderNameConverter();

    /// <summary>"{n} items · {size}" for the folder being listed.</summary>
    public static IMultiValueConverter FolderSummary { get; } = new FolderSummaryConverter();

    /// <summary>True once the sync lookup has answered and no provider has a pair covering the item.</summary>
    public static IValueConverter NoPair { get; } = new NoSyncPairConverter();

    private MainWindowViewModel? _source;

    public Inspector()
    {
        InitializeComponent();
    }

    public DriveNodeViewModel? SelectedNode => GetValue(SelectedNodeProperty);

    public FileKind SelectedFileKind => GetValue(SelectedFileKindProperty);

    public bool IsFileSelected => GetValue(IsFileSelectedProperty);

    public bool IsFolderSelected => GetValue(IsFolderSelectedProperty);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_source is not null)
        {
            _source.PropertyChanged -= OnSourcePropertyChanged;
        }

        _source = DataContext as MainWindowViewModel;
        if (_source is not null)
        {
            _source.PropertyChanged += OnSourcePropertyChanged;
        }

        RefreshSelection();
    }

    private void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The selection notifications all go out together from the view model (SelectedCount first, once
        // every row's IsSelected is already final). An empty name means "everything changed".
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(MainWindowViewModel.SelectedCount) or nameof(MainWindowViewModel.IsSingleSelected))
        {
            RefreshSelection();
        }
    }

    private void RefreshSelection()
    {
        DriveNodeViewModel? node = null;
        if (_source is { IsSingleSelected: true })
        {
            node = _source.RootItems.FirstOrDefault(row => row.IsSelected);
        }

        SetCurrentValue(SelectedNodeProperty, node);
        SetCurrentValue(SelectedFileKindProperty, node?.FileKind ?? FileKind.Other);
        SetCurrentValue(IsFileSelectedProperty, node is { IsFile: true });
        SetCurrentValue(IsFolderSelectedProperty, node is { IsFolder: true });
    }

    private sealed class FolderNameConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not string path || path.Length == 0)
            {
                return string.Empty;
            }

            var trimmed = path.TrimEnd('/');
            var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
            return name.Length > 0 ? name : path;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException("Folder names are display-only.");
    }

    /// <summary>
    /// Count, total size text and the string table, in that order. The string table is only there so the
    /// text is rebuilt after a language change: the façade is a different object then.
    /// </summary>
    private sealed class FolderSummaryConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count < 2 || values[0] is not int count)
            {
                return string.Empty;
            }

            return Localizer.Instance.Plural(StringKeys.Inspector.FolderSummary, count, values[1] as string ?? string.Empty);
        }
    }

    /// <summary>
    /// Whether to say "Not in a sync pair". The lookup returns a row for every signed-in provider, so an
    /// empty list means it has not answered yet, and nothing is said until it has.
    /// </summary>
    private sealed class NoSyncPairConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => value is IReadOnlyList<SyncStatusRow> { Count: > 0 } rows && rows.All(row => row.Status == SyncNodeStatus.NotInPair);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException("Display-only.");
    }
}
