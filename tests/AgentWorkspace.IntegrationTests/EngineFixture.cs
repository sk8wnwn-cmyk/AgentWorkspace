using System.Runtime.CompilerServices;
using AgentWorkspace.Application;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Infrastructure.Artifacts;
using AgentWorkspace.Infrastructure.Models;
using AgentWorkspace.Infrastructure.Persistence;
using AgentWorkspace.Infrastructure.Runtimes;

namespace AgentWorkspace.IntegrationTests;

public sealed class MemoryCredentials : ICredentialStore
{
    private readonly Dictionary<string, string> _values = [];
    public string Save(string reference, string value) { var id = string.IsNullOrEmpty(reference) ? Guid.NewGuid().ToString("N") : reference; _values[id] = value; return id; }
    public string? Read(string reference) => _values.GetValueOrDefault(reference);
    public void Delete(string reference) => _values.Remove(reference);
}
public sealed class EngineFixture : IAsyncDisposable
{
    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "AgentWorkspace.Tests", Guid.NewGuid().ToString("N"));
    public WorkspaceEngine Engine { get; private set; }
    public SqliteWorkspaceStore Store { get; private set; }
    private readonly HttpClient _http = new();
    private readonly ICredentialStore _credentials;
    private readonly IAgentRuntime _runtime;
    private readonly Func<AgentDefinition, ProviderConnection, IAgentRuntime>? _runtimeFactory;
    private readonly IModelProvider _modelProvider;
    private readonly IClock _clock;
    private readonly bool _enforceCoordinator;
    private readonly bool _seedDemoGroup;
    public EngineFixture(IAgentRuntime? runtime = null, IModelProvider? modelProvider = null, bool enforceCoordinator = false, bool seedDemoGroup = true,
        Func<AgentDefinition, ProviderConnection, IAgentRuntime>? runtimeFactory = null, IClock? clock = null, ICredentialStore? credentialStore = null)
    {
        Directory.CreateDirectory(DirectoryPath);
        Store = new(Path.Combine(DirectoryPath, "workspace.db"));
        _credentials = credentialStore ?? new MemoryCredentials();
        _runtime = runtime ?? new DemoAgentRuntime(TimeSpan.Zero);
        _runtimeFactory = runtimeFactory;
        _modelProvider = modelProvider ?? new HttpModelProvider(_http, _credentials);
        _clock = clock ?? new SystemClock();
        _enforceCoordinator = enforceCoordinator;
        _seedDemoGroup = seedDemoGroup;
        Engine = CreateEngine();
    }
    private WorkspaceEngine CreateEngine() => new(Store, _credentials,
        new ArtifactStore(Path.Combine(DirectoryPath, "artifacts"), DirectoryPath), _modelProvider,
        _runtimeFactory ?? ((_, _) => _runtime), _clock, new GroupLocalFiles(DirectoryPath,
            Path.Combine(DirectoryPath, "codex-test"), Path.Combine(DirectoryPath, "dsh-test")), _enforceCoordinator, _seedDemoGroup);

    public async Task RestartAsync(Action<WorkspaceState>? prepareSavedState = null)
    {
        await Engine.DisposeAsync();
        if (prepareSavedState is not null)
        {
            var state = Store.Load();
            prepareSavedState(state);
            Store.Commit(state);
        }
        Store.Dispose();
        Store = new(Path.Combine(DirectoryPath, "workspace.db"));
        Engine = CreateEngine();
    }
    public async Task<WorkspaceSnapshot> Snapshot() => (WorkspaceSnapshot)await Engine.HandleAsync("workspace.snapshot", WireJson.Element(new QueryRequest()), Guid.NewGuid().ToString("N"));
    public Task<object> Command(string method, object value, string? id = null) => Engine.HandleAsync(method, WireJson.Element(value), id ?? Guid.NewGuid().ToString("N"));
    public async Task<WorkspaceSnapshot> WaitFor(Func<WorkspaceSnapshot, bool> condition, TimeSpan? timeoutAfter = null)
    {
        using var timeout = new CancellationTokenSource(timeoutAfter ?? TimeSpan.FromSeconds(8));
        while (true)
        {
            var state = await Snapshot(); if (condition(state)) return state;
            await Task.Delay(20, timeout.Token);
        }
    }
    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync(); Store.Dispose(); _http.Dispose();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AgentWorkspace.Tests")) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(DirectoryPath);
        if (target.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target)) Directory.Delete(target, true);
    }
}
public sealed class BlockingRuntime : IAgentRuntime
{
    public RuntimeCapabilities Capabilities { get; } = new(true, true, true, "test");
    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services, [EnumeratorCancellation] CancellationToken ct)
    {
        await services.ReserveModelCall(ct); yield return new("text", "处理中");
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }
}
