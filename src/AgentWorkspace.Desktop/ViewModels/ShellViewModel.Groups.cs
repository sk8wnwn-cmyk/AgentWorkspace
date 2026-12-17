using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ShellViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHiddenGroups))]
    private IReadOnlyList<ChatGroup> _hiddenGroups = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingGroupFileCleanup))]
    private int _pendingGroupFileCleanup;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLastDeletedFiles))]
    private StorageLocation[]? _lastDeletedFiles;

    public bool HasHiddenGroups => HiddenGroups.Count > 0;
    public bool HasPendingGroupFileCleanup => PendingGroupFileCleanup > 0;
    public bool HasLastDeletedFiles => LastDeletedFiles is { Length: > 0 };

    internal bool ClearChatMemory()
    {
        Draft = "";
        _drafts.Clear();
        _draftsChanged = true;
        SaveDrafts();
        HomePage.SearchTerm = "";
        Inspection = null;
        _reviewDraft = null;
        LastDeletedFiles = null;
        return !_draftsChanged;
    }

    private void RefreshHiddenGroups(int pendingFileCleanup)
    {
        var groups = State.Groups.Where(g => g.Archived || g.IsTrashed)
            .OrderByDescending(g => g.TrashedUtc).ThenBy(g => g.Name).ToList();
        if (!HiddenGroups.Select(DisplayValues).SequenceEqual(groups.Select(DisplayValues))) HiddenGroups = groups;
        PendingGroupFileCleanup = pendingFileCleanup;

        static (string, string, DateTimeOffset?, int, string?) DisplayValues(ChatGroup g) =>
            (g.Id, g.Name, g.TrashedUtc, g.AvatarIndex, g.AvatarPixels);
    }

    [RelayCommand]
    private async Task ArchiveGroupAsync()
    {
        if (SelectedGroup is not { } group || IsBusy) return;
        if (await Services.NativeDialogs.ConfirmAsync($"归档「{group.Name}」？可在侧栏的「归档与回收站」恢复，群内记录会保留。", "归档群组", "归档"))
            await ActAsync(() => _client.SendAsync<bool>("groups.archive", new PathRequest(group.Id)), "群组已归档。");
    }

    [RelayCommand]
    private async Task TrashGroupAsync(ChatGroup? group)
    {
        group ??= SelectedGroup;
        if (group is null || group.IsTrashed || IsBusy) return;
        if (await Services.NativeDialogs.ConfirmAsync($"将「{group.Name}」移入回收站？聊天、任务和产物会保留，可随时从侧栏恢复。", "移入回收站", "移入回收站"))
            await ActAsync(() => _client.SendAsync<bool>("groups.trash", new PathRequest(group.Id)), "群组已移入回收站。");
    }

    [RelayCommand]
    private async Task RestoreGroupAsync(ChatGroup? group)
    {
        if (group is null || IsBusy) return;
        await ActAsync(() => _client.SendAsync<bool>("groups.restore", new PathRequest(group.Id)), "已恢复到群聊列表。");
    }

    [RelayCommand]
    private async Task PurgeConfirmedGroupAsync(ChatGroup? group)
    {
        if (group is not { IsTrashed: true } || IsBusy) return;
        if (await ActAsync(async () =>
        {
            var locations = await ReadGroupFilesAsync(group.Id);
            await _client.SendAsync<bool>("groups.purge", new GroupPurgeRequest(group.Id, group.Name));
            LastDeletedFiles = locations;
        }))
        {
            if (_drafts.Remove(group.Id))
            {
                _draftsChanged = true;
                SaveDrafts();
            }
            Notice = HasPendingGroupFileCleanup ? "群组记录已删除，部分文件待清理。" : "群组已永久删除。";
        }
    }

    [RelayCommand]
    private void OpenGroupFiles(ChatGroup? group)
    {
        group ??= SelectedGroup;
        if (group is not null) Inspection = new(group, Files: true);
    }

    internal Task<StorageLocation[]> ReadGroupFilesAsync(string groupId) =>
        _client.SendAsync<StorageLocation[]>("groups.locations", new PathRequest(groupId));

    internal Task<bool> RemoveGroupFileAsync(string groupId, string path) =>
        ActAsync(() => _client.SendAsync<bool>("groups.deleteFile", new GroupFileDeleteRequest(groupId, path)), "所选文件已删除。");

    [RelayCommand]
    private async Task RetryGroupCleanupAsync()
    {
        if (IsBusy) return;
        if (await ActAsync(() => _client.SendAsync<bool>("groups.retryCleanup")))
            Notice = HasPendingGroupFileCleanup ? "仍有文件待清理。" : "本机文件已清理。";
    }
}
