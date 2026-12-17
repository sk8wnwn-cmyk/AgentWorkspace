using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Views;

public partial class HomeView : UserControl
{
    private ShellWindow? _host;
    private HomePageViewModel? _page;

    public HomeView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _host?.Backdrop.PlaceLenses(this);
            else _host?.Backdrop.ClearLenses();
        };
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this) is not ShellWindow host) return;
            _host = host;
            _page = DataContext as HomePageViewModel;
            if (_page is not null) _page.SearchRequested += OpenSearch;
            LayoutUpdated += SyncGlassGeometry;
            host.PageOffset.Changed += SyncGlassGeometry;
            host.Backdrop.PlaceLenses(this);
        };
        Unloaded += (_, _) =>
        {
            if (_page is not null) _page.SearchRequested -= OpenSearch;
            _page = null;
            if (_host is null) return;
            LayoutUpdated -= SyncGlassGeometry;
            _host.PageOffset.Changed -= SyncGlassGeometry;
            _host.Backdrop.ClearLenses();
            _host = null;
        };
    }

    private void ToggleSearch(object sender, RoutedEventArgs e)
    {
        if (SearchSection.IsVisible) CloseSearch();
        else OpenSearch();
    }

    private void OpenSearch()
    {
        if (_page?.IsReady != true) return;
        // Results extend the scroll range without taking space from the hero.
        if (HeroSpace.Height.IsStar) HeroSpace.Height = new GridLength(HeroSpace.ActualHeight);
        SearchLabel.Text = "收起搜索";
        SearchSection.Visibility = Visibility.Visible;
        Dispatcher.InvokeAsync(() =>
        {
            if (!SearchSection.IsVisible) return;
            SearchInput.Focus();
            SearchInput.SelectAll();
            SearchInput.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void CloseSearch()
    {
        SearchSection.Visibility = Visibility.Collapsed;
        HeroSpace.Height = new GridLength(3, GridUnitType.Star);
        SearchLabel.Text = "搜索群消息";
        SearchToggle.Focus();
        HomeScroll.ScrollToTop();
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled) return;
        CloseSearch();
        e.Handled = true;
    }

    private void SyncGlassGeometry(object? sender, EventArgs e)
    {
        if (IsVisible && _host?.IsAncestorOf(this) == true)
            _host.Backdrop.PlaceLenses(this);
    }

    private void OnHeroSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 680;

        HomeHero.MinHeight = compact ? 180 : 212;
        HomeHero.Margin = compact ? new Thickness(0, 24, 0, 48) : new Thickness(0, 30, 0, 96);
        WorkspaceSection.Margin = new Thickness(0, 0, 0, compact ? 40 : 8);
        HeroArtColumn.Width = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        HeroArtwork.Margin = compact ? new Thickness(24, 0, 0, 0) : new Thickness(0);
        HeroArtwork.Width = HeroArtwork.Height = compact ? 104 : 166;
        HeroCopy.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 20, 0);
        HeroHeading.FontSize = compact ? Math.Clamp((e.NewSize.Width - 134) / 9, 22, 29) : Math.Clamp((e.NewSize.Width / 2 - 24) / 9, 30, 38);
        HeroHeading.LineHeight = Math.Round(HeroHeading.FontSize * 1.34);

        WorkspaceActions.Columns = compact ? 1 : 2;
        ProvidersShortcut.Margin = compact ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 10, 0);
        AgentsShortcut.Margin = compact ? new Thickness(0) : new Thickness(10, 0, 0, 0);
    }
}
