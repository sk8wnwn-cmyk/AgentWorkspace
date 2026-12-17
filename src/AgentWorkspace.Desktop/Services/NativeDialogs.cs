using System.Windows;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Services;

public static class NativeDialogs
{
    public static async Task<GroupRequest?> EditGroupAsync(IReadOnlyList<AgentDefinition> agents, ChatGroup? group, int suggestedAvatar,
        IReadOnlyList<ProviderConnection> providers, bool avatarOnly = false, ExternalAgentCatalogViewModel? externalAgents = null,
        bool focusCoordinator = false, IEnumerable<string>? existingGroupNames = null)
    {
        if (System.Windows.Application.Current.MainWindow is not Views.ShellWindow owner) return null;
        if (owner.CurrentPanel is not null)
        {
            if (focusCoordinator && owner.CurrentPanel is Views.GroupEditorPanel existing)
                existing.FocusCoordinator();
            return null;
        }
        var panel = new Views.GroupEditorPanel(agents, group, suggestedAvatar, providers, avatarOnly, externalAgents, existingGroupNames);
        var completion = new TaskCompletionSource<GroupRequest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.Closed += (_, _) => completion.TrySetResult(panel.Result);
        owner.ShowPanel(panel);
        if (owner.CurrentPanel != panel) { panel.Close(); return null; }
        if (focusCoordinator) panel.FocusCoordinator();
        return await completion.Task;
    }
    public static Task<bool> ConfirmAsync(string text, string title, string action) =>
        System.Windows.Application.Current.MainWindow is Views.ShellWindow owner
            ? owner.AskAsync(text, title, action) : Task.FromResult(false);

    public static string? SelectFolder(string current)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择Agent可读取的工作区", InitialDirectory = Directory.Exists(current) ? current : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        return picker.ShowDialog() == true ? picker.FolderName : null;
    }
}
