using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgentWorkspace.Desktop.Controls;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class GroupLibraryView : UserControl
{
    private Window? _host;
    private GroupDeleteButton? _armedButton;

    public GroupLibraryView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _host = Window.GetWindow(this);
            if (_host is not null) _host.Deactivated += CancelOnDeactivate;
        };
        Unloaded += (_, _) =>
        {
            if (_host is not null) _host.Deactivated -= CancelOnDeactivate;
            _host = null;
            ClearConfirmation();
        };
    }

    private async void RequestDelete(object sender, RoutedEventArgs e)
    {
        if (sender is not GroupDeleteButton button || button.CommandParameter is not ChatGroup { IsTrashed: true } group ||
            DataContext is not GroupLibraryPageViewModel { Shell: { IsBusy: false } shell }) return;
        if (_armedButton != button)
        {
            ClearConfirmation(animate: button.IsPointerClick);
            _armedButton = button;
            button.SetArmed(true, button.IsPointerClick);
            return;
        }

        ClearConfirmation();
        await shell.PurgeConfirmedGroupCommand.ExecuteAsync(group);
    }

    private void CancelDelete(object sender, RoutedEventArgs e) => ClearConfirmation(restoreFocus: true);
    private void CancelOnDeactivate(object? sender, EventArgs e) => ClearConfirmation();

    private void CancelOnOutsideClick(object sender, MouseButtonEventArgs e)
    {
        if (_armedButton is { IsMouseOver: false }) ClearConfirmation(animate: true);
    }

    private void HandleConfirmationKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _armedButton is null) return;
        ClearConfirmation(restoreFocus: true);
        e.Handled = true;
    }

    private void DeleteButtonUnloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _armedButton)) ClearConfirmation();
    }

    private void ClearConfirmation(bool animate = false, bool restoreFocus = false)
    {
        if (_armedButton is not { } button) return;
        _armedButton = null;
        button.SetArmed(false, animate);
        if (restoreFocus && button.IsVisible) button.Focus();
    }
}
