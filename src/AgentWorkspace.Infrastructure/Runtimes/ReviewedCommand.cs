using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AgentWorkspace.Infrastructure.Processes;

namespace AgentWorkspace.Infrastructure.Runtimes;

internal static class ReviewedCommand
{
    internal static string Resolve(string root, ToolProposal proposal)
    {
        if (proposal.Program is not ("git" or "dotnet" or "node" or "python" or "python3" or "where") ||
            proposal.Args is not { Length: <= 48 } args || proposal.Content is not null || proposal.Path != "" ||
            args.Any(a => a is null || a.Length > 2048 || a.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) ||
            args.Sum(a => a.Length) > 8192)
            throw ReviewedWorkspace.Denied("仅可直接启动 git、dotnet、node、python、python3 或 where，参数须为单行数组。");
        foreach (var folder in new[] { Environment.SystemDirectory }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)))
        {
            string dir = folder.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir) || dir.StartsWith(@"\\") || dir.Contains('%')) continue;
            string path = Path.GetFullPath(Path.Combine(dir, proposal.Program + ".exe"));
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            string relative = Path.GetRelativePath(root, path);
            if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            return path;
        }
        throw ReviewedWorkspace.Denied("未找到工作区外可直接运行的本机程序。");
    }

    internal static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    internal static async Task<(string, int?)> RunAsync(ReviewedWorkspace action, CancellationToken ct)
    {
        var start = new ProcessStartInfo(action.Target)
        {
            WorkingDirectory = action.Root, RedirectStandardOutput = true, RedirectStandardInput = true,
            RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false
        };
        foreach (var arg in action.Proposal.Args!) start.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw ReviewedWorkspace.Denied("无法启动已批准的程序。");
        try
        {
            using var job = new ProcessJob(process);
            process.StandardInput.Close();
            var stdout = DrainAsync(process.StandardOutput, token);
            var stderr = DrainAsync(process.StandardError, token);
            await process.WaitForExitAsync(token);
            await Task.WhenAll(stdout, stderr);
            return ($"退出码 {process.ExitCode}\n{await stdout}\n{await stderr}", process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        char[] buffer = new char[2048];
        var text = new StringBuilder();
        int count;
        bool clipped = false;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            int take = Math.Min(8192 - text.Length, count);
            text.Append(buffer, 0, take);
            clipped |= take != count;
        }
        return clipped ? text.Append("\n（输出已截断）").ToString() : text.ToString();
    }
}
