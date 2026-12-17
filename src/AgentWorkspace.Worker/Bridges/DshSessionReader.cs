using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Processes;
using Microsoft.Win32;

namespace AgentWorkspace.Worker.Bridges;

internal static class DshSessionReader
{
    internal static string Executable()
    {
        const string subkey = @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\1bf39983-50d0-5fe0-9ef4-cece76f67c5e";
        foreach (var hive in new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" })
            if (Registry.GetValue(hive + subkey, "InstallLocation", null) is string root &&
                File.Exists(Path.Combine(root, "DeepSeek Harness.exe")))
                return Path.Combine(root, "DeepSeek Harness.exe");
        throw new DomainException("DshMissing", "未找到 DeepSeek Harness 的 Windows 安装。");
    }

    public static async Task<List<DshSessionOption>> ListAsync(string folder, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new DomainException("DshFolder", "请先选择 DSH 中已添加的本机工作目录。");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        return await ReadAsync<List<DshSessionOption>>(["list", folder], limit.Token);
    }

    public static Task<DshWorkspaceOption> WorkspaceAsync(string folder, CancellationToken ct) =>
        ReadAsync<DshWorkspaceOption>(["workspace", folder], ct);

    internal sealed record TurnStatus(bool MarkerSeen, List<DshToolApproval> Approvals);
    internal sealed record RecoveredTurn(bool MarkerSeen, string? Text, bool Ended = false, string? EndReason = null);
    private sealed record TurnMeter(string? Model, long? Input, long? Output, long? Total);

    internal static async Task<AgentEvent?> MeterAsync(string folder, string id, string marker, CancellationToken ct)
    {
        // ACP usage_update measures context occupancy. Read only the marked turn's v4 assistant records.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var meter = await ReadAsync<TurnMeter>(["meter", folder, id, marker], timeout.Token);
            return meter.Total is null ? null : new("usage", InputTokens: meter.Input, OutputTokens: meter.Output,
                ModelId: meter.Model, TotalTokens: meter.Total);
        }
        catch (Exception ex) when (ex is DomainException or IOException or JsonException or System.ComponentModel.Win32Exception
            or InvalidOperationException or OperationCanceledException) { return null; }
    }

    private sealed record Observation(string Kind, DshToolApproval? Approval, string? Text);

    public static Task<TurnStatus> StatusAsync(string folder, string id, string marker, CancellationToken ct) =>
        ReadAsync<TurnStatus>(["status", folder, id, marker], ct);

    public static Task<RecoveredTurn> RecoverAsync(string folder, string id, string marker, CancellationToken ct) =>
        ReadAsync<RecoveredTurn>(["recover", folder, id, marker], ct);

    public static async Task<string> ObserveAsync(string folder, string id, string marker,
        Func<DshToolApproval?, Task> onApproval, CancellationToken ct)
    {
        using var process = Start(["observe", folder, id, marker]);
        using var job = new ProcessJob(process);
        var error = process.StandardError.ReadToEndAsync(ct);
        string? result = null;
        while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            var item = JsonSerializer.Deserialize<Observation>(line, WireJson.Options);
            if (item?.Kind == "approval") await onApproval(item.Approval);
            if (item?.Kind == "done") result = item.Text;
        }
        await process.WaitForExitAsync(ct);
        CheckResult(process, await error);
        return result ?? throw new DomainException("DshRead", "DSH 没有返回本轮最终回复。");
    }

    private static Process Start(string[] args)
    {
        var start = new ProcessStartInfo(Executable()) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.Environment["ELECTRON_RUN_AS_NODE"] = "1";
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Bridges", "dsh-session.cjs"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new DomainException("DshRead", "无法启动 DSH 会话读取器。");
    }

    private static async Task<T> ReadAsync<T>(string[] args, CancellationToken ct)
    {
        using var process = Start(args);
        using var job = new ProcessJob(process);
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        CheckResult(process, await error);
        return JsonSerializer.Deserialize<T>(await output, WireJson.Options)
            ?? throw new DomainException("DshRead", "DSH 会话读取器返回了空结果。");
    }

    private static void CheckResult(Process process, string error)
    {
        if (process.ExitCode == 0) return;
        var detail = error.Trim();
        throw new DomainException("DshRead", detail.Length is > 0 and <= 160 ? detail : "DSH 会话读取失败，请打开 DSH 检查工作区。");
    }
}
