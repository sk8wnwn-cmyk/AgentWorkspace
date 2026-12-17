using AgentWorkspace.Contracts;

namespace AgentWorkspace.Worker;

internal sealed class WorkspaceStorage(string root)
{
    private static bool IsCache(string name) => name is "logs" or "cache";

    public StorageUsage Scan(CancellationToken ct)
    {
        var sizes = new Dictionary<string, long>();
        int skipped = 0;
        foreach (var entry in Children(root, ref skipped))
        {
            string label = Path.GetFileName(entry) switch
            {
                "data" => "聊天与任务数据库",
                "artifacts" => "应用管理的产物",
                "dsh-dispatch" or "dsh-acp-dispatch" => "后台派发记录",
                "secrets" => "本机凭据",
                var name when IsCache(name) => "缓存与日志",
                _ => "其他应用文件"
            };
            sizes[label] = sizes.GetValueOrDefault(label) + Measure(entry, ct, ref skipped);
        }
        string volume = Path.GetPathRoot(root) ?? "";
        try
        {
            var disk = new DriveInfo(volume);
            return new(sizes.Select(x => new StorageSection(x.Key, x.Value)).ToArray(), volume,
                disk.TotalSize, disk.AvailableFreeSpace, skipped);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(sizes.Select(x => new StorageSection(x.Key, x.Value)).ToArray(), volume, 0, 0, skipped);
        }
    }

    public int ClearCache(CancellationToken ct)
    {
        int skipped = 0;
        foreach (var child in Children(root, ref skipped).Where(p => IsCache(Path.GetFileName(p))))
            ClearCacheFiles(child, ct, ref skipped);
        return skipped;
    }

    private static void ClearCacheFiles(string path, CancellationToken ct, ref int skipped)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++; return; }
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                foreach (var child in Children(path, ref skipped)) ClearCacheFiles(child, ct, ref skipped);
            }
            else File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped++; }
    }

    private static long Measure(string path, CancellationToken ct, ref int skipped)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++; return 0; }
            if (!attributes.HasFlag(FileAttributes.Directory)) return new FileInfo(path).Length;
            long bytes = 0;
            foreach (var entry in Children(path, ref skipped)) bytes += Measure(entry, ct, ref skipped);
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped++; return 0; }
    }

    internal static string[] Children(string folder, ref int skipped)
    {
        try
        {
            var attributes = File.GetAttributes(folder);
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
            { skipped++; return []; }
            return Directory.GetFileSystemEntries(folder);
        }
        catch (DirectoryNotFoundException) { return []; }
        catch (FileNotFoundException) { return []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped++; return []; }
    }
}
