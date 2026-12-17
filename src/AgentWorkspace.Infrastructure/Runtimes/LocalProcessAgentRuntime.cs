using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Processes;

namespace AgentWorkspace.Infrastructure.Runtimes;

public sealed class LocalProcessAgentRuntime : IAgentRuntime
{
    public RuntimeCapabilities Capabilities { get; } = new(false, true, true, "本项目NDJSON进程协议；内部模型与费用由外部程序管理，选模型需外部手动声明支持。",
        TracksExternalDispatch: true);
    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services, [EnumeratorCancellation] CancellationToken ct)
    {
        await services.ReserveModelCall(ct);
        var start = new ProcessStartInfo(request.Agent.ExternalCommand)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Directory.Exists(request.Agent.WorkspacePath) ? request.Agent.WorkspacePath : Environment.CurrentDirectory
        };
        if (request.Agent.ExternalArguments.Count > 64) throw new DomainException("ExternalArguments", "外部进程参数过多。");
        foreach (var argument in request.Agent.ExternalArguments) start.ArgumentList.Add(argument);
        if (!File.Exists(start.FileName)) throw new DomainException("ExternalStart", "外部Agent可执行文件已失效，请重新配置。");
        if (services.MarkExternalDispatch is { } mark) await mark(ct);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new DomainException("ExternalStart", "无法启动外部Agent。");
        ProcessJob? job = null;
        try
        {
            job = new(process);
            using var cancel = ct.Register(() => KillOwned(process));
            var stderr = DrainErrorAsync(process.StandardError, ct);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(ExternalProtocol.CreateRequest(request), WireJson.Options));
            process.StandardInput.Close();
            var done = false;
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var e = ExternalProtocol.Parse(line);
                if (e.Kind == "done") done = true;
                yield return e;
            }
            await process.WaitForExitAsync(ct); await stderr;
            if (!done || process.ExitCode != 0) throw new DomainException("ExternalInterrupted", "外部Agent没有完整结束，或返回了非零退出码；请检查其状态。");
        }
        finally { job?.Dispose(); KillOwned(process); }
    }
    private static async Task DrainErrorAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[1024];
        while (await reader.ReadAsync(buffer.AsMemory(), ct) > 0) { } // Drain without persisting potentially sensitive stderr.
    }
    private static void KillOwned(Process process)
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
