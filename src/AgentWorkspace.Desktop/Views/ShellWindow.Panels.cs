using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Controls;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Desktop.Controls;

namespace AgentWorkspace.Desktop.Views;

public partial class ShellWindow
{
    private TaskCompletionSource<bool>? _confirmation;
    private IInputElement? _returnFocus;
    internal WorkspacePanel? CurrentPanel => PanelHost.Content as WorkspacePanel;

    // A creation draft belongs to this shell. Switching pages only detaches
    // the editor so partially entered seats and local selections survive.
    private GroupEditorPanel? _creationEditor;

    private void AttachCreationPage(object sender, RoutedEventArgs e)
    {
        if (sender is not ContentControl { DataContext: GroupCreationPageViewModel page } host) return;
        var shell = page.Shell;
        if (_creationEditor is null)
        {
            var names = shell.State.Groups.Where(g => !g.Archived && !g.IsTrashed).Select(g => g.Name);
            _creationEditor = new GroupEditorPanel(shell.State.Agents, null, shell.SuggestedAvatar,
                shell.State.Providers, externalAgents: shell.ExternalAgents, existingGroupNames: names)
                { DataContext = page };
            _creationEditor.Closed += (_, _) =>
            {
                _creationEditor = null;
                shell.LeaveCreation();
            };
        }
        if (_creationEditor.Parent is ContentControl previous) previous.Content = null;
        host.Content = _creationEditor;
    }

    private void DetachCreationPage(object sender, RoutedEventArgs e) => ((ContentControl)sender).Content = null;

    internal void ShowPanel(WorkspacePanel panel)
    {
        if (CurrentPanel is not null || _confirmation is not null) return;
        var previous = Keyboard.FocusedElement;
        panel.Closed += Dismiss;
        WorkspacePage.Visibility = Visibility.Hidden;
        Sidebar.IsEnabled = false;
        Backdrop.ClearLenses();
        PanelHost.Content = panel;
        PanelHost.Visibility = Visibility.Visible;
        ButtonPressFeedback.Fade(PanelHost, 1, 155, ButtonPressFeedback.AllowsMotion);
        panel.Loaded += FocusFirst;

        void FocusFirst(object sender, RoutedEventArgs e)
        {
            panel.Loaded -= FocusFirst;
            if (!panel.IsKeyboardFocusWithin)
                panel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }

        void Dismiss(object? sender, EventArgs e)
        {
            panel.Closed -= Dismiss;
            PanelHost.Visibility = Visibility.Collapsed;
            PanelHost.Content = null;
            PanelHost.Opacity = 0;
            WorkspacePage.Visibility = Visibility.Visible;
            Sidebar.IsEnabled = true;
            if (previous is UIElement { IsVisible: true, IsEnabled: true }) Keyboard.Focus(previous);
        }
    }

    internal Task<bool> AskAsync(string message, string title, string action)
    {
        if (_confirmation is not null || !IsEnabled) return Task.FromResult(false);
        _confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _returnFocus = Keyboard.FocusedElement;
        ConfirmationTitle.Text = title;
        ConfirmationBody.Text = message;
        ConfirmButton.Content = action;
        AutomationProperties.SetName(Confirmation, title);
        WorkspaceBody.IsEnabled = false;
        Confirmation.Visibility = Visibility.Visible;
        ButtonPressFeedback.Fade(Confirmation, 1, 135, ButtonPressFeedback.AllowsMotion);
        CancelButton.Focus();
        return _confirmation.Task;
    }

    private void Answer(object sender, RoutedEventArgs e) => FinishPrompt(sender == ConfirmButton);

    private void FinishPrompt(bool accepted)
    {
        var completion = _confirmation;
        _confirmation = null;
        Confirmation.Visibility = Visibility.Collapsed;
        Confirmation.Opacity = 0;
        WorkspaceBody.IsEnabled = true;
        if (_returnFocus is UIElement { IsVisible: true, IsEnabled: true }) Keyboard.Focus(_returnFocus);
        _returnFocus = null;
        completion?.TrySetResult(accepted);
    }

    // Bubble after combo boxes and the library's inline delete confirmation.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && CurrentPanel is { } panel && _confirmation is null)
        {
            e.Handled = true;
            panel.Close();
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_confirmation is null && CurrentPanel is null) return;
        if (e.Key == Key.Escape && _confirmation is not null)
        {
            FinishPrompt(false);
            e.Handled = true;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key is Key.N or Key.K or Key.OemComma)
            e.Handled = true;
    }
}
