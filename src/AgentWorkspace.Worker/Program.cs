using AgentWorkspace.Worker.Bridges;
using System.Diagnostics;
using System.Text.Json;
using AgentWorkspace.Application;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Infrastructure.Artifacts;
using AgentWorkspace.Infrastructure.Ipc;
using AgentWorkspace.Infrastructure.Models;
using AgentWorkspace.Infrastructure.Persistence;
using AgentWorkspace.Infrastructure.Runtimes;
using AgentWorkspace.Infrastructure.Security;
using AgentWorkspace.Worker;
using Serilog;

static string? Argument(string[] values, string name)
{
    var index = Array.IndexOf(values, name);
    return index >= 0 && index + 1 < values.Length ? values[index + 1] : null;
}

var dataRoot = Path.GetFullPath(Argument(args, "--data") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentWorkspace"));
if (args.Contains("--protocol-sample"))
{
    var input = await Console.In.ReadLineAsync() ?? "{}";
    using var sample = JsonDocument.Parse(input);
    Console.WriteLine(JsonSerializer.Serialize(new AgentEvent("text", "【本地协议样例】已收到工作项。这是适配器连通性示例，不是真实AI推理。"), WireJson.Options));
    Console.WriteLine(JsonSerializer.Serialize(new AgentEvent("done"), WireJson.Options));
    return;
}
Directory.CreateDirectory(Path.Combine(dataRoot, "logs"));
Log.Logger = new LoggerConfiguration().MinimumLevel.Information()
    .WriteTo.File(Path.Combine(dataRoot, "logs/worker-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14, fileSizeLimitBytes: 10_000_000, rollOnFileSizeLimit: true)
    .CreateLogger();
try
{
    using var store = new SqliteWorkspaceStore(Path.Combine(dataRoot, "data/workspace.db"));
    var credentials = new DpapiCredentialStore(Path.Combine(dataRoot, "secrets"));
    var artifacts = new ArtifactStore(Path.Combine(dataRoot, "artifacts"), dataRoot);
    var storage = new WorkspaceStorage(dataRoot);
    using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    var provider = new HttpModelProvider(http, credentials);
    var builtin = new BuiltinAgentRuntime(provider);
    var demo = new DemoAgentRuntime();
    var cliRuntime = new DialogueCliRuntime();
    var textCli = new TextCliRuntime();
    var dshRuntime = new DshAcpRuntime(dataRoot);
    var localRuntime = new LocalProcessAgentRuntime();
    var remoteRuntime = new RemoteAgentRuntime(http, credentials);
    IAgentRuntime Resolve(AgentDefinition agent, ProviderConnection connection)
    {
        if (agent.Seat?.Engine is "dsh" or "dsh-desktop") return dshRuntime;
        if (agent.Seat?.Engine == "codex" && !SeatEngines.UsesReviewedTools(agent.Seat)) return cliRuntime;
        if (SeatEngines.IsTextCli(agent.Seat?.Engine) || agent.Seat?.Engine == "codex") return textCli;
        if (agent.Runtime == RuntimeKind.LocalProcess) return localRuntime;
        if (agent.Runtime == RuntimeKind.Remote) return remoteRuntime;
        return connection.Kind == ProviderKind.Demo ? demo : builtin;
    }
    bool selfTest = args.Contains("--self-test");
    await using var engine = new WorkspaceEngine(store, credentials, artifacts, provider, Resolve, new SystemClock(),
        new GroupLocalFiles(dataRoot), enforceCoordinator: true, seedDemoGroup: selfTest || args.Contains("--demo-workspace"));
    if (selfTest)
    {
        var snapshot = (WorkspaceSnapshot)await engine.HandleAsync("workspace.snapshot", WireJson.Element(new QueryRequest()), Guid.NewGuid().ToString("N"));
        var group = snapshot.State.Groups[0];
        await engine.HandleAsync("messages.send", WireJson.Element(new SendMessageRequest(group.Id, "验证原生桌面协作流程与结束条件", InputMode.NewTask)), Guid.NewGuid().ToString("N"));
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(50))
        {
            await Task.Delay(150);
            var current = (WorkspaceSnapshot)await engine.HandleAsync("workspace.snapshot", WireJson.Element(new QueryRequest(group.Id)), Guid.NewGuid().ToString("N"));
            if (current.State.Runs.Last().Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Interrupted)
            {
                var run = current.State.Runs.Last();
                Console.WriteLine(JsonSerializer.Serialize(new { run.Status, Tasks = run.Tasks.Count, run.ExecutionCount, Artifacts = current.State.Artifacts.Count }, WireJson.Options));
                if (run.Status != RunStatus.Completed) Environment.ExitCode = 1;
                return;
            }
        }
        throw new TimeoutException("Offline self test did not complete.");
    }
    var pipeName = Argument(args, "--pipe") ?? throw new ArgumentException("Missing --pipe");
    using var lifetime = new CancellationTokenSource();
    var catalog = new ExternalAgentCatalogStore(dataRoot, ExternalAgentDiscovery.DetectAsync, lifetime.Token);
    using var bootstrap = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var token = await Console.In.ReadLineAsync(bootstrap.Token) ?? throw new ArgumentException("Missing bootstrap token");
    var parentId = int.Parse(Argument(args, "--parent") ?? "0");
    var monitor = Task.Run(async () =>
    {
        try
        {
            using var parent = Process.GetProcessById(parentId);
            await parent.WaitForExitAsync(lifetime.Token); lifetime.Cancel();
        }
        catch (ArgumentException) { lifetime.Cancel(); }
        catch (OperationCanceledException) { }
    });
    var server = new PipeServer(pipeName, token, async (method, payload, id, ct) =>
    {
        if (method == "worker.shutdown") { lifetime.CancelAfter(100); return true; }
        if (method == "engines.quota")
        {
            if (payload.Deserialize<PathRequest>(WireJson.Options)?.Id != "codex") return new AccountQuota([]);
            try { return await CodexQuota.ReadAsync(ct); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or
                System.ComponentModel.Win32Exception or OperationCanceledException or UnauthorizedAccessException)
            { return new AccountQuota([]); }
        }
        if (method == "engines.login")
        {
            var engineId = payload.Deserialize<PathRequest>(WireJson.Options)!.Id;
            return AgentWorkspace.Infrastructure.Runtimes.AgentLogin.Open(engineId, DshSessionReader.Executable);
        }
        if (method == "engines.initialize") return catalog.Start(force: false);
        if (method == "engines.refresh") return catalog.Start(force: true);
        if (method == "engines.catalog") return catalog.Current;
        if (method == "engines.probe") return catalog.Current.Catalog?.Engines ?? [];
        if (method == "storage.scan") return await Task.Run(() => storage.Scan(ct), ct);
        if (method == "storage.clearCache") return await Task.Run(() => storage.ClearCache(ct), ct);
        if (method == "dsh.approval")
        {
            var decision = payload.Deserialize<DesktopApprovalDecision>(WireJson.Options)!;
            if (decision.ApprovalId.StartsWith("workspace:model:", StringComparison.Ordinal)) return builtin.Decide(decision);
            return decision.ApprovalId.StartsWith("workspace:", StringComparison.Ordinal)
                ? textCli.Decide(decision)
                : await dshRuntime.DecideApprovalAsync(decision, ct);
        }
        if (method == "dsh.sessions")
            return await DshSessionReader.ListAsync(payload.Deserialize<PathRequest>(WireJson.Options)!.Id, ct);
        return await engine.HandleAsync(method, payload, id, ct);
    });
    engine.Changed += server.Publish;
    try { await server.RunAsync(lifetime.Token); }
    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    finally { lifetime.Cancel(); engine.Changed -= server.Publish; }
    await monitor;
}
catch (Exception ex)
{
    Log.Error(ex, "Worker terminated unexpectedly");
    Console.Error.WriteLine("Worker failed: " + ex.GetType().Name + ". See local logs.");
    Environment.ExitCode = 1;
}
finally { Log.CloseAndFlush(); }
