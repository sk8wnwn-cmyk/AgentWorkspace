using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Contracts.Ipc;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Ipc;
using AgentWorkspace.Infrastructure.Models;
using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;
public sealed class PipeServerTests
{
    [Fact] public async Task LocalAuthenticatedPipe_HandlesFramedRequest()
    {
        var name = "AgentWorkspace.Tests." + Guid.NewGuid().ToString("N");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var server = new PipeServer(name, "local-test-token", (_, payload, _, _) => Task.FromResult<object>(payload.GetProperty("text").GetString()!));
        var serving = server.RunAsync(lifetime.Token);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(lifetime.Token);
            await FrameCodec.WriteAsync(client, new() { RequestId = "hello", Method = "hello", Payload = WireJson.Element(new { token = "local-test-token" }) }, lifetime.Token);
            Assert.Equal("hello", (await FrameCodec.ReadAsync(client, lifetime.Token))?.RequestId);
            await FrameCodec.WriteAsync(client, new() { RequestId = "echo", Method = "echo", Payload = WireJson.Element(new { text = "本机连接🙂" }) }, lifetime.Token);
            var response = await FrameCodec.ReadAsync(client, lifetime.Token);
            Assert.Equal("本机连接🙂", response!.Payload.GetString());
        }
        finally { lifetime.Cancel(); try { await serving; } catch (OperationCanceledException) { } }
    }

    [Fact]
    public async Task SlowProviderTest_ReleasesReceiveLoopForStopApprovalRequestIdMatchingAndDisconnectCleanup()
    {
        var pipeName = "AgentWorkspace.Tests." + Guid.NewGuid().ToString("N");
        const string token = "pipe-concurrency-token";
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var blockedHandler = new SignalBlockedProviderHandler();
        using var http = new HttpClient(blockedHandler);
        var modelProvider = new HttpModelProvider(http, new MemoryCredentials());
        var demoRuntime = new DemoAgentRuntime(TimeSpan.FromMilliseconds(250));
        await using var fx = new EngineFixture(demoRuntime, modelProvider);

        var provider = new ProviderConnection
        {
            Id = "slow-provider",
            Name = "慢速连接",
            Kind = ProviderKind.ChatCompletions,
            BaseUrl = "http://localhost/v1",
            DefaultModel = "fixture"
        };
        await fx.Command("providers.save", new SaveProviderRequest(provider));

        var server = new PipeServer(pipeName, token, (method, payload, id, ct) => fx.Engine.HandleAsync(method, payload, id, ct));
        var serving = server.RunAsync(lifetime.Token);

        try
        {
            await using (var client = new TestPipeClient(pipeName))
            {
                await client.ConnectAsync(token, lifetime.Token);
                var initial = await client.SendAsync<WorkspaceSnapshot>("workspace.snapshot", new QueryRequest(), lifetime.Token);
                var group = initial.State.Groups.Single();

                // 1. Start an offline task and verify it is actively Running.
                await client.SendAsync<bool>("messages.send", new SendMessageRequest(group.Id, "验证慢连接期间停止正在运行的离线任务", InputMode.NewTask), lifetime.Token);
                var runningSnap = await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Running && r.Tasks.Any(t => t.Status == WorkStatus.Running)));
                var runningRun = runningSnap.State.Runs.Single(r => r.GroupId == group.Id);

                // 2. Issue two concurrent slow providers.test calls on the SAME pipe and wait until they enter the signal-blocked handler.
                var slowTest1 = client.SendRawAsync("req-slow-1", "providers.test", new ConnectionTestRequest(provider.Id, Inference: false), lifetime.Token);
                var slowTest2 = client.SendRawAsync("req-slow-2", "providers.test", new ConnectionTestRequest(provider.Id, Inference: false), lifetime.Token);
                await blockedHandler.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await blockedHandler.SecondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(slowTest1.IsCompleted);
                Assert.False(slowTest2.IsCompleted);

                // 3. Before releasing the signal, stop the running offline task on the SAME pipe and verify it reaches Stopped!
                var stopEnv = await client.SendRawAsync("req-stop-1", "runs.control", new RunRequest(runningRun.Id, "stop"), lifetime.Token);
                Assert.Equal("req-stop-1", stopEnv.RequestId);
                Assert.Null(stopEnv.ErrorCode);
                var stoppedSnap = await client.SendAsync<WorkspaceSnapshot>("workspace.snapshot", new QueryRequest(group.Id), lifetime.Token);
                Assert.Equal(RunStatus.Stopped, stoppedSnap.State.Runs.Single(r => r.Id == runningRun.Id).Status);
                Assert.False(slowTest1.IsCompleted);
                Assert.False(slowTest2.IsCompleted);

                // 4. Also verify plan approval (runs.decide) works on the SAME pipe while providers.test is still blocked!
                var planSeat = new DialogueSeat { Name = "计划席", Stage = DialogueStage.Plan, Engine = "demo" };
                await client.SendAsync<bool>("groups.save", new GroupRequest("审批并发群", [], Seats: [planSeat], Source: DialogueSource.Application), lifetime.Token);
                var planGroup = (await client.SendAsync<WorkspaceSnapshot>("workspace.snapshot", new QueryRequest(), lifetime.Token))
                    .State.Groups.Single(g => g.Name == "审批并发群");
                await client.SendAsync<bool>("messages.send", new SendMessageRequest(planGroup.Id, "验证审批不被阻塞", InputMode.NewTask), lifetime.Token);
                var waitingPlan = (await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == planGroup.Id && r.Status == RunStatus.WaitingInput && r.DecisionTaskId != null)))
                    .State.Runs.Single(r => r.GroupId == planGroup.Id);
                Assert.True(await client.SendAsync<bool>("runs.decide",
                    new DecisionRequest(waitingPlan.Id, waitingPlan.DecisionTaskId!, waitingPlan.Generation, "accept", 0), lifetime.Token));
                await fx.WaitFor(s => s.State.Runs.Any(r => r.Id == waitingPlan.Id && r.Status == RunStatus.Completed));
                Assert.False(slowTest1.IsCompleted);

                // 5. Release the blocked endpoint and verify both concurrent providers.test calls return matching RequestId & ConnectionTestResult!
                blockedHandler.ReleaseAll.TrySetResult();
                var env1 = await slowTest1;
                var env2 = await slowTest2;
                Assert.Equal("req-slow-1", env1.RequestId);
                Assert.Equal("req-slow-2", env2.RequestId);
                Assert.True(env1.Payload.Deserialize<ConnectionTestResult>(WireJson.Options)!.Success);
                Assert.True(env2.Payload.Deserialize<ConnectionTestResult>(WireJson.Options)!.Success);
            }

            // 6. Reconnect, start another blocked providers.test, then disconnect client abruptly -> handler token cancels & server accepts next client!
            blockedHandler.ResetForDisconnectCheck();
            await using (var disconnectingClient = new TestPipeClient(pipeName))
            {
                await disconnectingClient.ConnectAsync(token, lifetime.Token);
                _ = disconnectingClient.SendAsync<ConnectionTestResult>("providers.test", new ConnectionTestRequest(provider.Id, Inference: false), lifetime.Token);
                await blockedHandler.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            Assert.True(await blockedHandler.DisconnectCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            blockedHandler.ReleaseAll.TrySetResult();
            await using (var nextClient = new TestPipeClient(pipeName))
            {
                await nextClient.ConnectAsync(token, lifetime.Token);
                var snap = await nextClient.SendAsync<WorkspaceSnapshot>("workspace.snapshot", new QueryRequest(), lifetime.Token);
                Assert.NotEmpty(snap.State.Groups);
            }
        }
        finally
        {
            blockedHandler.ReleaseAll.TrySetResult();
            lifetime.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
    }

    private sealed class TestPipeClient(string pipeName) : IAsyncDisposable
    {
        private readonly NamedPipeClientStream _pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<PipeEnvelope>> _pending = new();
        private Task? _reader;

        public async Task ConnectAsync(string token, CancellationToken ct)
        {
            await _pipe.ConnectAsync(ct);
            var hello = new PipeEnvelope { RequestId = "hello", Method = "hello", Payload = WireJson.Element(new { token }) };
            await FrameCodec.WriteAsync(_pipe, hello, ct);
            var reply = await FrameCodec.ReadAsync(_pipe, ct);
            Assert.Equal("hello", reply?.RequestId);
            _reader = Task.Run(async () =>
            {
                try
                {
                    while (await FrameCodec.ReadAsync(_pipe, _cts.Token) is { } frame)
                    {
                        if (frame.Kind == "response" && _pending.TryRemove(frame.RequestId, out var tcs))
                            tcs.TrySetResult(frame);
                    }
                }
                catch (Exception ex)
                {
                    foreach (var item in _pending.Values) item.TrySetException(ex);
                }
            });
        }

        public async Task<PipeEnvelope> SendRawAsync(string requestId, string method, object payload, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<PipeEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[requestId] = tcs;
            await _writeLock.WaitAsync(ct);
            try
            {
                await FrameCodec.WriteAsync(_pipe, new PipeEnvelope { RequestId = requestId, Method = method, Payload = WireJson.Element(payload) }, ct);
            }
            finally { _writeLock.Release(); }
            return await tcs.Task.WaitAsync(ct);
        }

        public async Task<T> SendAsync<T>(string method, object payload, CancellationToken ct)
        {
            var env = await SendRawAsync(Guid.NewGuid().ToString("N"), method, payload, ct);
            if (env.ErrorCode is not null) throw new DomainException(env.ErrorCode, env.ErrorMessage ?? "");
            return env.Payload.Deserialize<T>(WireJson.Options)!;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            await _pipe.DisposeAsync();
            if (_reader is not null) { try { await _reader; } catch { } }
            _cts.Dispose();
            _writeLock.Dispose();
        }
    }

    private sealed class SignalBlockedProviderHandler : HttpMessageHandler
    {
        private int _count;
        private bool _disconnectPhase;
        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseAll { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DisconnectEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> DisconnectCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResetForDisconnectCheck()
        {
            _disconnectPhase = true;
            ReleaseAll = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (_disconnectPhase)
            {
                DisconnectEntered.TrySetResult();
                try
                {
                    await ReleaseAll.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    DisconnectCancelled.TrySetResult(true);
                    throw;
                }
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            var index = Interlocked.Increment(ref _count);
            if (index == 1) FirstEntered.TrySetResult();
            if (index >= 2) SecondEntered.TrySetResult();
            await ReleaseAll.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
