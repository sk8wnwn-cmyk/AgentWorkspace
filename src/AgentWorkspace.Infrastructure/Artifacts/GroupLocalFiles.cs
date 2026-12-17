using System.Security.Cryptography;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Infrastructure.Artifacts;

public sealed class GroupLocalFiles(string dataRoot, string? codexHome = null, string? dshHome = null) : IGroupLocalFiles
{
    private readonly string _codexHome = codexHome ?? Home("CODEX_HOME", ".codex");
    private readonly string _dshHome = dshHome ?? Home("DSH_HOME", ".dsh");
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    public IReadOnlyList<GroupLocalFile> Resolve(GroupStorageIndex index, CancellationToken ct)
    {
        var locations = new List<GroupLocalFile>
        {
            new(new("群聊与应用内会话", Path.Combine(dataRoot, "data", "workspace.db"), true, Detail: "记录随群删除 · 数据库共用"))
        };
        var otherWorkspaces = (index.OtherWorkspaces ?? []).Select(Normalize).OfType<string>().ToArray();
        foreach (var workspace in index.Workspaces.Distinct(PathComparer))
        {
            var path = Normalize(workspace);
            var shared = path is not null && otherWorkspaces.Any(p => Overlaps(path, p));
            var removable = path is not null && !shared && IsProjectDirectory(path) && IsPlainPath(path, directory: true);
            locations.Add(new(new("项目工作目录", path ?? workspace, CanDelete: removable,
                Detail: shared ? "其他群或 Agent 引用了此位置" : null), removable ? new(path!, false) : null));
        }

        var sessions = index.Sessions.Where(s => SessionKey(s) is not null).GroupBy(SessionKey);
        var sharedSessions = (index.OtherSessions ?? []).Select(SessionKey).ToHashSet();
        var byEngine = sessions.ToLookup(g => g.Key!.Value.Engine);
        foreach (var engine in new[] { "codex", "dsh" })
        {
            var engineSessions = byEngine[engine].ToArray();
            if (engineSessions.Length == 0) continue;
            var ids = engineSessions.Select(g => g.Key!.Value.Id).ToHashSet();
            var sessionFiles = engine == "codex" ? CodexFiles(ids, ct) : DshDirectories(ids, ct);
            var label = engine == "codex" ? "Codex 会话文件" : "DSH 会话目录";
            foreach (var group in engineSessions)
            {
                ct.ThrowIfCancellationRequested();
                var matches = sessionFiles[group.Key!.Value.Id].Distinct(PathComparer).ToArray();
                var shared = sharedSessions.Contains(group.Key);
                var linked = group.Any(s => s.IsLinked);
                var ambiguous = engine == "dsh" && matches.Length > 1;
                foreach (var path in matches)
                {
                    var isFile = engine == "codex";
                    var session = group.First();
                    var target = shared || ambiguous || NormalizeSessionPath(path, isFile, session) is not { } verified
                        ? null : new GroupFileCleanupTarget(verified, isFile, Session: session);
                    locations.Add(new(new(label, path, isFile, target is not null,
                        shared ? "其他群或 Agent 引用了此会话" : ambiguous ? "有多处同名会话" : linked ? "手动绑定的会话" : null),
                        target, Automatic: target is not null && !linked));
                }
            }
            if (engineSessions.Any(g => !sessionFiles.Contains(g.Key!.Value.Id)))
                locations.Add(new(new($"{(engine == "codex" ? "Codex" : "DSH")} 会话位置",
                    Path.Combine(engine == "codex" ? _codexHome : _dshHome, "sessions"), Detail: "有会话未定位")));
        }

        foreach (var id in index.RunIds.Where(id => Guid.TryParseExact(id, "N", out _)))
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(dataRoot, "artifacts", id);
            if (IsPlainPath(path, directory: true)) locations.Add(new(new("应用产物目录", path, CanDelete: true), new(path, false)));
        }
        foreach (var trace in index.Traces ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (!IsPlainPath(trace.Path, directory: false))
            {
                if (Normalize(trace.Path) is { } expectedPath)
                    locations.Add(new(new("工作流程记录", expectedPath, true, false, "项目目录副本尚未同步，托管记录已保存")));
                continue;
            }
            var matches = MatchesHash(trace);
            locations.Add(new(new("工作流程记录", trace.Path, true, matches, matches ? null : "无法核对为应用生成的原件"),
                matches ? trace : null, Automatic: matches));
        }
        foreach (var delivery in index.Deliveries ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (Normalize(delivery.Path) is not { } path || !IsPlainPath(path, directory: false)) continue;
            var shared = otherWorkspaces.Any(p => IsUnder(path, p));
            var removable = !shared && IsProjectDirectory(path) && MatchesHash(delivery);
            locations.Add(new(new("项目交付文件", path, true, removable,
                Detail: shared ? "位于共用工作目录" : removable ? null : "无法核对为登记的交付文件"), removable ? delivery : null));
        }
        return locations.DistinctBy(f => f.Location.Path, PathComparer).ToArray();
    }

    public bool Delete(GroupFileCleanupTarget target)
    {
        var normalized = target.Session is { } session
            ? NormalizeSessionPath(target.Path, target.IsFile, session) : Normalize(target.Path);
        if (normalized is not { } path || PathComparer.Equals(path, Path.GetPathRoot(path)))
            throw new IOException("Invalid local file target.");
        if (!TryAttributes(path, out _)) return true;
        if (!IsPlainPath(path, directory: !target.IsFile)) throw new IOException("Unsafe local file target.");
        if (target.IsFile)
        {
            if (target.ExpectedSha256 is not null && !MatchesHash(target)) return false;
            File.Delete(path);
            return true;
        }

        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var directory))
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(child);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Directory contains a link.");
                if (attributes.HasFlag(FileAttributes.Directory)) pending.Push(child);
            }
        Directory.Delete(path, recursive: true);
        return true;
    }

    private string? NormalizeSessionPath(string path, bool isFile, EngineSessionLocation session)
    {
        if (!IsSessionPath(path, isFile, session)) return null;
        // DSH encodes a workspace in one long partition name, including literal tilde escapes.
        var partition = SessionKey(session)?.Engine == "dsh" ? Path.GetFileName(Path.GetDirectoryName(path)) : null;
        string? escapedPartition = partition is { Length: > 12 } && partition.StartsWith("--", StringComparison.Ordinal)
            ? partition : null;
        return Normalize(path, escapedPartition);
    }

    private bool IsSessionPath(string path, bool isFile, EngineSessionLocation session)
    {
        if (SessionKey(session) is not { } key) return false;
        if (key.Engine == "codex")
        {
            var parent = Path.GetDirectoryName(path)!;
            var name = Path.GetFileNameWithoutExtension(path);
            return isFile && (IsUnder(parent, Path.Combine(_codexHome, "sessions")) ||
                PathComparer.Equals(parent, Path.Combine(_codexHome, "archived_sessions"))) &&
                Path.GetExtension(path).Equals(".jsonl", StringComparison.OrdinalIgnoreCase) &&
                name.Length > 36 && name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name[^36..], "D", out var id) && id == key.Id;
        }
        var root = Path.Combine(_dshHome, "sessions");
        var folder = Path.GetDirectoryName(path);
        return key.Engine == "dsh" && !isFile && folder is not null &&
            (PathComparer.Equals(root, folder) || PathComparer.Equals(root, Path.GetDirectoryName(folder))) &&
            TrySessionId(Path.GetFileName(path), out var dshId) && dshId == key.Id;
    }

    private ILookup<Guid, string> CodexFiles(HashSet<Guid> ids, CancellationToken ct) =>
        CodexEntries(Path.Combine(_codexHome, "sessions"), 3, ids, ct)
            .Concat(CodexEntries(Path.Combine(_codexHome, "archived_sessions"), 0, ids, ct)).ToLookup(e => e.Id, e => e.Path);

    private static IEnumerable<(Guid Id, string Path)> CodexEntries(string folder, int depth, HashSet<Guid> ids, CancellationToken ct)
    {
        foreach (var entry in Entries(folder))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(entry);
            if (name.Length > 36 && name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(entry).Equals(".jsonl", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name[^36..], "D", out var id) && ids.Contains(id) && IsPlainPath(entry, directory: false))
                yield return (id, entry);
            else if (depth > 0 && Directory.Exists(entry))
                foreach (var nested in CodexEntries(entry, depth - 1, ids, ct)) yield return nested;
        }
    }

    private ILookup<Guid, string> DshDirectories(HashSet<Guid> ids, CancellationToken ct)
    {
        var root = Path.Combine(_dshHome, "sessions");
        var children = Entries(root).Where(p => IsPlainPath(p, directory: true));
        var found = new List<(Guid Id, string Path)>();
        foreach (var folder in children.SelectMany(Entries).Concat(children))
        {
            ct.ThrowIfCancellationRequested();
            if (TrySessionId(Path.GetFileName(folder), out var id) && ids.Contains(id) &&
                IsPlainPath(Path.Combine(folder, "session.v4.jsonl.zstd"), directory: false)) found.Add((id, folder));
        }
        return found.ToLookup(x => x.Id, x => x.Path);
    }

    private static (string Engine, Guid Id)? SessionKey(EngineSessionLocation session) => TrySessionId(session.Id, out var id)
        ? (session.Engine == "dsh-desktop" ? "dsh" : session.Engine, id) : null;

    private static bool TrySessionId(string name, out Guid id) => Guid.TryParseExact(
        name.StartsWith("session-", StringComparison.OrdinalIgnoreCase) ? name[8..] : name, "D", out id);

    private bool IsProjectDirectory(string path)
    {
        var home = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (home is not null && IsUnder(home, path)) return false;
        var protectedPaths = new[] { dataRoot, _codexHome, _dshHome,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) };
        return !protectedPaths.Select(Normalize).OfType<string>().Any(p => Overlaps(path, p));
    }

    private static string? Normalize(string path) => Normalize(path, null);

    private static string? Normalize(string path, string? escapedPartition)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var segments = fullPath[3..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            return segments.Any(s => s.EndsWith('.') || s.EndsWith(' ') || s.Contains('~') && !PathComparer.Equals(s, escapedPartition) ||
                s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ? null : fullPath;
        }
        catch (ArgumentException) { return null; }
    }

    private static bool Overlaps(string left, string right) => IsUnder(left, right) || IsUnder(right, left);
    private static bool IsUnder(string path, string parent) => PathComparer.Equals(path, parent) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsPlainPath(string path, bool directory)
    {
        try
        {
            if (!TryAttributes(path, out var flags) || flags.HasFlag(FileAttributes.Directory) != directory) return false;
            while (!flags.HasFlag(FileAttributes.ReparsePoint))
            {
                var parent = Path.GetDirectoryName(path);
                if (parent is null) return true;
                path = parent;
                if (!TryAttributes(path, out flags)) return false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return false;
    }

    private static bool TryAttributes(string path, out FileAttributes flags)
    {
        try { flags = File.GetAttributes(path); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { flags = default; return false; }
    }

    private static string[] Entries(string folder)
    {
        if (!IsPlainPath(folder, directory: true)) return [];
        try { return Directory.GetFileSystemEntries(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool MatchesHash(GroupFileCleanupTarget trace)
    {
        try
        {
            using var file = File.OpenRead(trace.Path);
            return file.Length <= 32 * 1024 * 1024 &&
                PathComparer.Equals(Convert.ToHexString(SHA256.HashData(file)), trace.ExpectedSha256);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string Home(string variable, string fallback)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        return configured is not null && Path.IsPathFullyQualified(configured) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)) :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback);
    }
}
