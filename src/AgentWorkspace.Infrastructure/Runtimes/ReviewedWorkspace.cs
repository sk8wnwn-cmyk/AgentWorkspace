using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

internal sealed record ToolProposal(string Tool, string Path = "", string? Content = null,
    string? Program = null, string[]? Args = null);

internal sealed record ReviewedWorkspace(string Root, ToolProposal Proposal, string Target, string? Before, string? After)
{
    internal static DomainException Denied(string reason) => new("ToolDenied", reason);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static ReviewedWorkspace Prepare(string workspace, ToolProposal proposal)
    {
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace) || workspace.StartsWith(@"\\"))
            throw Denied("请选择有效的本地工作区。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw Denied("工作区不能位于链接目录。");
        if (proposal.Tool == "command")
        {
            var program = ReviewedCommand.Resolve(root, proposal);
            return new(root, proposal, program, ReviewedCommand.Hash(program), null);
        }
        if (proposal.Tool is not ("list" or "read" or "write") || proposal.Args is not null ||
            proposal.Program is not null || (proposal.Tool == "write") != (proposal.Content is not null))
            throw Denied("请检查工具类型和参数。");
        var relative = proposal.Path;
        if (proposal.Tool == "list" && relative is "" or ".") return new(root, proposal, root, null, null);
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 240 || Path.IsPathRooted(relative) ||
            relative.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw Denied("只能使用工作区内的相对路径。");
        string target = root;
        foreach (string part in relative.Split('/', '\\'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part != part.Trim() ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                System.Text.RegularExpressions.Regex.IsMatch(part, @"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                throw Denied("不允许路径穿越、设备名或数据流。");
            target = Path.Combine(target, part);
            try
            {
                if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw Denied("不能访问链接或重解析点。");
            }
            catch (FileNotFoundException) when (proposal.Tool == "write") { }
            catch (DirectoryNotFoundException) when (proposal.Tool == "write") { }
        }
        if (proposal.Tool == "list")
        {
            if (!Directory.Exists(target)) throw Denied("目录不存在。");
            return new(root, proposal, target, null, null);
        }
        if (Directory.Exists(target) || proposal.Tool == "read" && !File.Exists(target))
            throw Denied("目标不是可用的文件。");
        string? before = File.Exists(target) ? Digest(ReadBytes(target)) : null;
        if (proposal.Content is { } content && Utf8.GetByteCount(content) > 65536)
            throw Denied("单次写入上限为 64 KiB。");
        string? after = proposal.Content is { } body ? Digest(Utf8.GetBytes(body)) : null;
        return new(root, proposal, target, before, after);
    }

    private static byte[] ReadBytes(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 65536) throw Denied("单个文件上限为 64 KiB。");
        byte[] data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    internal void CheckUnchanged()
    {
        if (Prepare(Root, Proposal) != this) throw Denied("审批后目标已变化，已取消本次操作。");
    }

    internal async Task<(string Result, int? Exit)> ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckUnchanged();
        if (Proposal.Tool == "command") return await ReviewedCommand.RunAsync(this, ct);
        if (Proposal.Tool == "list")
        {
            var names = Directory.EnumerateFileSystemEntries(Target).Take(128).Select(Path.GetFileName);
            return (JsonSerializer.Serialize(names), null);
        }
        if (Proposal.Tool == "read")
        {
            byte[] data = ReadBytes(Target);
            if (Digest(data) != Before) throw Denied("批准后文件发生变化。");
            return (Utf8.GetString(data), null);
        }

        var bytes = Utf8.GetBytes(Proposal.Content!);
        string directory = Path.GetDirectoryName(Target)!;
        Directory.CreateDirectory(directory);
        CheckUnchanged();
        string temporary = Path.Combine(directory, ".aw-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await stream.WriteAsync(bytes, ct);
                stream.Flush(true);
            }
            CheckUnchanged();
            ct.ThrowIfCancellationRequested();
            if (Before is null) File.Move(temporary, Target);
            else File.Replace(temporary, Target, null);
            created = false;
            if (Prepare(Root, Proposal).Before != After) throw Denied("写入后文件哈希不匹配。");
            return ("文件已写入并核验。", null);
        }
        finally { if (created) File.Delete(temporary); }
    }
}
