using AgentWorkspace.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class SettingsPageViewModel
{
    [ObservableProperty] private bool _storageBusy;
    [ObservableProperty] private string _storageSummary = "点击扫描，查看本机应用数据的文件大小和所在磁盘的剩余空间。";
    [ObservableProperty] private IReadOnlyList<StorageRow> _storageRows = [];
    [ObservableProperty] private string _storageNotice = "";

    public sealed record StorageRow(string Label, string Size);

    [RelayCommand]
    private async Task ScanStorageAsync() => await UpdateStorageAsync("正在扫描…");

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        if (StorageBusy) return;
        await UpdateStorageAsync("正在清理缓存与日志…", async () =>
        {
            var skipped = await Shell.CallAsync<int>("storage.clearCache");
            return skipped == 0 ? "缓存与日志已清理。" : $"已清理可删除的缓存与日志，跳过 {skipped} 项。";
        });
    }

    [RelayCommand]
    private async Task ClearDataAsync()
    {
        if (StorageBusy || Shell.IsBusy || !await Services.NativeDialogs.ConfirmAsync(
            "永久清理全部群聊、草稿、回收站、任务记录与应用管理的产物？删除后无法恢复。\n\n模型连接、凭据、设置、共享 Agent、外部工作目录和会话会保留。",
            "清理群聊数据", "确认清理")) return;

        await UpdateStorageAsync("正在清理群聊数据…", async () =>
        {
            StorageCleanupResult? result = null;
            bool draftsCleared = false;
            if (!await Shell.ActAsync(async () =>
            {
                result = await Shell.CallAsync<StorageCleanupResult>("storage.clearData", new StorageClearRequest(true));
                draftsCleared = Shell.ClearChatMemory();
            })) return Shell.Notice;
            if (result is null) return "未取得清理结果，请重新扫描。";
            var message = result.PendingGroups == 0 ? "群聊数据已清理。" : $"群聊已清理，仍有 {result.PendingGroups} 批本机文件待重试。";
            if (!draftsCleared) message += " 本机草稿文件待清理，请重试。";
            return result.DatabaseCompacted ? message : message + " SQLite 暂未收回空闲空间。";
        });
    }

    private async Task UpdateStorageAsync(string progress, Func<Task<string>>? operation = null)
    {
        if (StorageBusy) return;
        StorageBusy = true;
        StorageNotice = progress;
        try
        {
            var result = operation is null ? "" : await operation();
            var usage = await Shell.CallAsync<StorageUsage>("storage.scan");
            long bytes = usage.Sections.Sum(s => s.Bytes);
            double fraction = usage.VolumeBytes > 0 ? (double)bytes / usage.VolumeBytes : 0;
            var percent = fraction is > 0 and < 0.00001 ? "< 0.001%" : $"{fraction:P3}";
            StorageSummary = usage.VolumeBytes > 0
                ? $"{FileSize(bytes)} · 占 {usage.Volume} 容量 {percent} · 磁盘剩余 {FileSize(usage.FreeBytes)}"
                : $"{FileSize(bytes)} · 磁盘容量暂不可读";
            StorageRows = usage.Sections.OrderByDescending(s => s.Bytes).Select(s => new StorageRow(s.Label, FileSize(s.Bytes))).ToArray();
            StorageNotice = usage.Skipped == 0 ? result : $"{result} 扫描跳过 {usage.Skipped} 项。".Trim();
        }
        catch (Exception e) { StorageNotice = ShellViewModel.UserError(e); }
        finally { StorageBusy = false; }
    }

    private static string FileSize(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}
