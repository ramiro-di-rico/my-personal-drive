using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.ViewModels.Shell;

/// <summary>
/// One row under "Locations" in the sidebar: a cloud provider, or "This computer"
/// (docs/archive/PLAN-UX-ROUND-6.md, C1; decision D9). <see cref="SidebarViewModel"/> owns the rows and
/// updates them in place, so keyboard focus survives a refresh.
/// </summary>
public sealed class LocationItemViewModel : ObservableObject
{
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private string _accessibleName = string.Empty;
    private bool _isSignedIn;
    private bool _isActive;
    private bool _isSecondaryActive;

    internal LocationItemViewModel(ProviderId? provider, Func<LocationItemViewModel, Task> activate, Action<Exception> onError)
    {
        Provider = provider;
        ActivateCommand = new AsyncCommand(() => activate(this), onError: onError);
    }

    /// <summary>Null for "This computer".</summary>
    public ProviderId? Provider { get; }

    /// <summary>
    /// Where this provider sits in the shell's <c>AvailableProviders</c>. Activation writes it to
    /// <c>SelectedProviderIndex</c>: switching is by index, never by item (P10 Appendix A2).
    /// </summary>
    public int ProviderIndex { get; internal set; } = -1;

    public bool IsLocal => Provider is null;

    /// <summary>The signed-in dot is a provider's, not the local disk's.</summary>
    public bool ShowsStatusDot => Provider is not null;

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    /// <summary>The account label, "Sign in…", or the local free space.</summary>
    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    /// <summary>What a screen reader announces: the dot and the subtitle in one sentence.</summary>
    public string AccessibleName
    {
        get => _accessibleName;
        private set => SetProperty(ref _accessibleName, value);
    }

    /// <summary>Dot state. Always true for the local disk.</summary>
    public bool IsSignedIn
    {
        get => _isSignedIn;
        private set
        {
            if (SetProperty(ref _isSignedIn, value))
            {
                OnPropertyChanged(nameof(IsSignedOut));
            }
        }
    }

    public bool IsSignedOut => !_isSignedIn;

    /// <summary>The Explorer is showing this provider.</summary>
    public bool IsActive
    {
        get => _isActive;
        private set
        {
            if (SetProperty(ref _isActive, value))
            {
                OnPropertyChanged(nameof(ShowsActiveBar));
            }
        }
    }

    /// <summary>The cloud location is still the one on screen, but this one is open beside it: the accent bar without the fill.</summary>
    public bool IsSecondaryActive
    {
        get => _isSecondaryActive;
        private set
        {
            if (SetProperty(ref _isSecondaryActive, value))
            {
                OnPropertyChanged(nameof(ShowsActiveBar));
            }
        }
    }

    public bool ShowsActiveBar => _isActive || _isSecondaryActive;

    public AsyncCommand ActivateCommand { get; }

    internal void Update(string title, string subtitle, string accessibleName, bool isSignedIn, bool isActive, bool isSecondaryActive)
    {
        Title = title;
        Subtitle = subtitle;
        AccessibleName = accessibleName;
        IsSignedIn = isSignedIn;
        IsActive = isActive;
        IsSecondaryActive = isSecondaryActive;
    }
}
