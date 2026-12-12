using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Sonic.Views;

namespace Sonic.Services;

public enum PageKey
{
    Home,
    Downloads,
    Playlists,
    PlaylistDetail,
    History,
    Settings,
    YouTube,
}

public interface INavigationService
{
    event EventHandler<PageKey>? Navigated;
    PageKey? Current { get; }
    bool CanGoBack { get; }
    void Initialize(Frame frame);
    bool NavigateTo(PageKey page, object? parameter = null);
    void GoBack();

    /// <summary>
    /// Leaves the current page for good (e.g. its playlist was deleted): goes back, or to <paramref name="fallback"/>
    /// when there is nothing to go back to, and keeps the page out of the back/forward history.
    /// </summary>
    void LeaveCurrentPage(PageKey fallback);
}

/// <summary>Page-key based navigation. Views receive their parameter through <see cref="INavigationAware"/>.</summary>
public sealed class NavigationService : INavigationService
{
    private static readonly Dictionary<PageKey, Type> Pages = new()
    {
        [PageKey.Home] = typeof(HomePage),
        [PageKey.Downloads] = typeof(DownloadsPage),
        [PageKey.Playlists] = typeof(PlaylistsPage),
        [PageKey.PlaylistDetail] = typeof(PlaylistDetailPage),
        [PageKey.History] = typeof(HistoryPage),
        [PageKey.Settings] = typeof(SettingsPage),
        [PageKey.YouTube] = typeof(YouTubePage),
    };

    private Frame? _frame;

    public event EventHandler<PageKey>? Navigated;

    public PageKey? Current { get; private set; }

    public bool CanGoBack => _frame?.CanGoBack == true;

    public void Initialize(Frame frame)
    {
        _frame = frame;
        _frame.Navigated += OnNavigated;
    }

    public bool NavigateTo(PageKey page, object? parameter = null)
    {
        if (_frame is null) return false;
        var type = Pages[page];
        var samePage = _frame.Content?.GetType() == type;
        if (samePage && parameter is null) return false;
        var transition = page == PageKey.PlaylistDetail
            ? (NavigationTransitionInfo)new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight }
            : new EntranceNavigationTransitionInfo();
        var backDepth = _frame.BackStack.Count;
        var navigated = _frame.Navigate(type, parameter, transition);
        // Jumping to a section of Settings while already on Settings shouldn't need an extra Back press.
        if (navigated && samePage && page == PageKey.Settings && _frame.BackStack.Count > backDepth)
        {
            _frame.BackStack.RemoveAt(_frame.BackStack.Count - 1);
            RaiseHistoryChanged();
        }

        return navigated;
    }

    public void GoBack()
    {
        if (_frame?.CanGoBack == true) _frame.GoBack();
    }

    public void LeaveCurrentPage(PageKey fallback)
    {
        if (_frame is null) return;
        var leaving = _frame.Content?.GetType();
        if (_frame.CanGoBack)
        {
            _frame.GoBack();
            // Forward would return to the page that no longer exists.
            _frame.ForwardStack.Clear();
            return;
        }

        if (NavigateTo(fallback))
        {
            for (var i = _frame.BackStack.Count - 1; i >= 0; i--)
            {
                if (_frame.BackStack[i].SourcePageType == leaving) _frame.BackStack.RemoveAt(i);
            }

            RaiseHistoryChanged();
        }
    }

    /// <summary>Re-announces the current page after the back stack was edited, so the Back button state is right.</summary>
    private void RaiseHistoryChanged()
    {
        if (Current is { } key) Navigated?.Invoke(this, key);
    }

    private void OnNavigated(object sender, NavigationEventArgs e)
    {
        var key = Pages.FirstOrDefault(p => p.Value == e.SourcePageType).Key;
        Current = key;
        Navigated?.Invoke(this, key);
    }
}

/// <summary>Implemented by view models that need the navigation parameter or a hook when shown/hidden.</summary>
public interface INavigationAware
{
    Task OnNavigatedToAsync(object? parameter);
    void OnNavigatedFrom();
}
