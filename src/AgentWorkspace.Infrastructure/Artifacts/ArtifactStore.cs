using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Artifacts;

public sealed class ArtifactStore(string directory, string? workspaceDataRoot = null) : IArtifactStore
{
    private static readonly Regex DispatchName = new(@"^([0-9a-f]{32})-[0-9]+-[0-9]+\.txt(?:\.tmp-[0-9a-f]{32})?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public ArtifactRecord Write(string runId, string taskId, string name, string content)
    {
        if (!Guid.TryParseExact(runId, "N", out _) || !Guid.TryParseExact(taskId, "N", out _))
            throw new ArgumentException("Invalid artifact owner.");
        var id = Guid.NewGuid().ToString("N");
        var safeName = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "result.md";
        var relative = Path.Combine(runId, id, safeName);
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = Encoding.UTF8.GetBytes(content);
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes); file.Flush(true);
        }
        File.Move(temp, path);
        return new ArtifactRecord { Id = id, RunId = runId, TaskId = taskId, Name = safeName,
            RelativePath = relative, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), Size = bytes.Length };
    }
    public string Resolve(ArtifactRecord artifact)
    {
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(directory, artifact.RelativePath));
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new DomainException("PathDenied", "产物路径超出允许目录。");
        if (!File.Exists(path)) throw new DomainException("ArtifactMissing", "产物文件不存在，可能已被移动或删除。");
        return path;
    }

    public GroupFileCleanup FindUntrackedFiles(string cleanupId, IReadOnlyList<GroupFileCleanup> tracked)
    {
        var knownRuns = tracked.SelectMany(c => c.RunIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownTasks = tracked.SelectMany(c => c.TaskIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runIds = new List<string>();
        var taskIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (IsManagedDirectory(directory))
            foreach (var path in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(path);
                if (Guid.TryParseExact(name, "N", out _) && !knownRuns.Contains(name)) runIds.Add(name);
            }
        if (workspaceDataRoot is not null)
            foreach (var journalDirectory in DispatchDirectories(workspaceDataRoot))
                foreach (var path in Directory.EnumerateFiles(journalDirectory))
                {
                    var match = DispatchName.Match(Path.GetFileName(path));
                    if (match.Success && !knownTasks.Contains(match.Groups[1].Value)) taskIds.Add(match.Groups[1].Value);
                }
        return new(cleanupId, runIds.ToArray(), taskIds.ToArray());
    }

    public void RemoveGroupFiles(GroupFileCleanup cleanup)
    {
        var workspace = workspaceDataRoot is null ? null : Path.GetFullPath(workspaceDataRoot);
        if (workspace is not null && !IsManagedDirectory(workspace)) return;
        var root = Path.GetFullPath(directory);
        if (IsManagedDirectory(root))
        {
            foreach (var runId in cleanup.RunIds)
            {
                if (!Guid.TryParseExact(runId, "N", out _))
                    throw new DomainException("InvalidArtifactOwner", "本机产物归属无法核对。");
                var runDirectory = Path.GetFullPath(Path.Combine(root, runId));
                if (!string.Equals(Path.GetDirectoryName(runDirectory), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
                    throw new DomainException("PathDenied", "本机产物目录超出工作区。");
                if (IsManagedDirectory(runDirectory)) RemoveDirectory(runDirectory);
            }
        }

        if (workspace is null || cleanup.TaskIds.Length == 0) return;
        var tasks = cleanup.TaskIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var journals in DispatchDirectories(workspace))
        {
            foreach (var file in Directory.EnumerateFiles(journals))
            {
                var match = DispatchName.Match(Path.GetFileName(file));
                if (match.Success && tasks.Contains(match.Groups[1].Value))
                {
                    RefuseReparsePoint(File.GetAttributes(file));
                    File.Delete(file);
                }
            }
        }
    }

    private static IEnumerable<string> DispatchDirectories(string workspace)
    {
        if (!IsManagedDirectory(workspace)) yield break;
        foreach (var name in new[] { "dsh-dispatch", "dsh-acp-dispatch" })
        {
            var path = Path.Combine(workspace, name);
            if (IsManagedDirectory(path)) yield return path;
        }
    }

    private static bool IsManagedDirectory(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        RefuseReparsePoint(attributes);
        if (!attributes.HasFlag(FileAttributes.Directory)) throw new IOException("Managed directory has been replaced by a file.");
        return true;
    }

    private static void RemoveDirectory(string path)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            RefuseReparsePoint(attributes);
            if (attributes.HasFlag(FileAttributes.Directory)) RemoveDirectory(entry);
            else File.Delete(entry);
        }
        Directory.Delete(path);
    }

    private static void RefuseReparsePoint(FileAttributes attributes)
    {
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Managed path contains a reparse point.");
    }
}
