using System.Diagnostics;
using System.Net;
using System.Text;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;
public sealed class ExternalRuntimeTests
{
    private sealed class RemoteHandler : HttpMessageHandler
    {
        public string RequestBody { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"kind\":\"text\",\"text\":\"远程协议验证\"}\n{\"kind\":\"done\"}\n", Encoding.UTF8, "application/x-ndjson") };
        }
    }
    private static ExecutionRequest Request(AgentDefinition agent) => new(Guid.NewGuid().ToString("N"), agent, new() { CredentialRef = "never-export-credential-reference" }, "目标", new() { Title = "任务" }, [new("user", "上下文")], 1, 1);
    [Fact] public async Task RemoteProtocol_StreamsAndDoesNotLeakCredentialReferenceOrUnsupportedModel()
    {
        var handler = new RemoteHandler(); using var http = new HttpClient(handler);
        var runtime = new RemoteAgentRuntime(http, new MemoryCredentials());
        var events = new List<AgentEvent>(); var agent = new AgentDefinition { Runtime = RuntimeKind.Remote, RemoteEndpoint = "http://localhost/execute", ModelId = "not-selectable", ExternalCanSelectModel = false };
        await foreach (var e in runtime.ExecuteAsync(Request(agent), new(_ => Task.CompletedTask, (_, _) => Task.FromResult(new ToolResult(false, "unused"))), default)) events.Add(e);
        Assert.Contains(events, e => e.Text == "远程协议验证"); Assert.DoesNotContain("never-export", handler.RequestBody); Assert.DoesNotContain("not-selectable", handler.RequestBody);
        Assert.False(runtime.Capabilities.CanCancel);
    }
    [Fact] public async Task LocalProtocol_ExecutesSampleProcessAndReceivesDone()
    {
        var root = FindRoot(); var worker = Path.Combine(root, $"src/AgentWorkspace.Worker/bin/{new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name}/net10.0-windows/AgentWorkspace.Worker.dll");
        var agent = new AgentDefinition { Runtime = RuntimeKind.LocalProcess, ExternalCommand = Path.Combine(root, ".tools/dotnet/dotnet.exe"), ExternalArguments = [worker, "--protocol-sample"] };
        var events = new List<AgentEvent>(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var e in new LocalProcessAgentRuntime().ExecuteAsync(Request(agent), new(_ => Task.CompletedTask, (_, _) => Task.FromResult(new ToolResult(false, "unused"))), timeout.Token)) events.Add(e);
        Assert.Contains(events, e => e.Kind == "done"); Assert.Contains(events, e => e.Text.Contains("本地协议样例", StringComparison.Ordinal));
    }
    private static string FindRoot()
    {
        for (var p = new DirectoryInfo(AppContext.BaseDirectory); p is not null; p = p.Parent)
            if (File.Exists(Path.Combine(p.FullName, "AgentWorkspace.sln"))) return p.FullName;
        throw new DirectoryNotFoundException();
    }
}
