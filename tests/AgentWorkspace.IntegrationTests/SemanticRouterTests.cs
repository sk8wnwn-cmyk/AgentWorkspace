using System.Runtime.CompilerServices;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using Xunit;

namespace AgentWorkspace.IntegrationTests;
public sealed class SemanticRouterTests
{
    private sealed class RouterProvider(string output) : IModelProvider
    {
        public int Calls { get; private set; }
        public List<ModelRequest> Requests { get; } = [];
        public Task<ConnectionTestResult> TestAsync(ProviderConnection c, string m, bool i, CancellationToken ct) => Task.FromResult(new ConnectionTestResult(true, "test"));
        public async IAsyncEnumerable<ModelEvent> GenerateAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
        { Calls++; Requests.Add(request); await Task.Yield(); ct.ThrowIfCancellationRequested(); yield return new("text", output); yield return new("done"); }
    }
    private static async Task Configure(EngineFixture f)
    {
        await f.Command("providers.save", new SaveProviderRequest(new() { Id = "router", Name = "路由测试", Kind = ProviderKind.ChatCompletions, BaseUrl = "http://localhost/v1", DefaultModel = "router", SupportsStructuredOutput = true }));
        var s = await f.Snapshot();
        await f.Command("settings.save", s.State.Settings with { UseSemanticRouter = true, RouterProviderId = "router", RouterModelId = "router" });
    }
    [Fact] public async Task Gate_NoAction_DoesNotStartTargetAgent()
    {
        var provider = new RouterProvider("{\"action\":\"no_action\",\"reason\":\"当前没有新行动\"}");
        await using var f = new EngineFixture(modelProvider: provider); await Configure(f); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "检查是否有必要执行", InputMode.NewTask));
        var waiting = await f.WaitFor(x => x.State.Runs.LastOrDefault()?.Status == RunStatus.WaitingInput);
        Assert.Equal(0, waiting.State.Runs.Single().ExecutionCount); Assert.Equal(1, waiting.State.Runs.Single().ModelRequestCount); Assert.Equal(1, provider.Calls);
    }
    [Fact] public async Task Gate_Dispatch_IsCountedAndFinite()
    {
        var provider = new RouterProvider("{\"action\":\"dispatch\",\"reason\":\"当前工作项尚未完成\"}");
        await using var f = new EngineFixture(modelProvider: provider); await Configure(f); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "执行有限协作", InputMode.NewTask));
        var done = await f.WaitFor(x => x.State.Runs.LastOrDefault()?.Status == RunStatus.Completed);
        Assert.Equal(5, provider.Calls); Assert.Equal(10, done.State.Runs.Single().ModelRequestCount); Assert.Equal(5, done.State.Runs.Single().ExecutionCount);
    }
    [Fact] public async Task Gate_InvalidJson_DoesNotRepeatedlyRetryOrDispatch()
    {
        var provider = new RouterProvider("不是合法JSON");
        await using var f = new EngineFixture(modelProvider: provider); await Configure(f); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "验证错误路由", InputMode.NewTask));
        var stopped = await f.WaitFor(x => x.State.Runs.LastOrDefault()?.Status == RunStatus.Interrupted);
        Assert.Equal(1, provider.Calls); Assert.Equal(0, stopped.State.Runs.Single().ExecutionCount);
    }
    [Fact] public async Task Gate_SeesTheCandidateInputAndPreviousDeliverables()
    {
        var provider = new RouterProvider("{\"action\":\"dispatch\",\"reason\":\"输入具备可执行内容\"}");
        await using var f = new EngineFixture(modelProvider: provider); await Configure(f); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "核实审核检查点能看到前序交付内容", InputMode.NewTask));
        await f.WaitFor(x => x.State.Runs.LastOrDefault()?.Status == RunStatus.Completed);
        Assert.Equal(5, provider.Requests.Count);
        Assert.Contains("输入版本：1", provider.Requests[0].Messages.Last().Content);
        Assert.Contains("核实审核检查点能看到前序交付内容", provider.Requests[0].Messages.Last().Content);
        Assert.Contains("前序结果", provider.Requests[1].Messages.Last().Content);
        Assert.Contains("离线演示", provider.Requests[1].Messages.Last().Content);
        Assert.All(provider.Requests, request => Assert.Equal(2, request.Messages.Count));
    }
    [Fact] public async Task Gate_LongInputRetainsTheGoalTailWithinBoundedContext()
    {
        var provider = new RouterProvider("{\"action\":\"wait_input\",\"reason\":\"请明确验收\"}");
        await using var f = new EngineFixture(modelProvider: provider); await Configure(f); var s = await f.Snapshot();
        var goal = "目标开头标记" + new string('文', 14000) + "目标尾部标记";
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, goal, InputMode.NewTask));
        await f.WaitFor(x => x.State.Runs.LastOrDefault()?.Status == RunStatus.WaitingInput);
        var routed = Assert.Single(provider.Requests).Messages.Last().Content;
        Assert.Contains("目标开头标记", routed); Assert.Contains("目标尾部标记", routed);
        Assert.True(routed.Length < 12500); Assert.Equal(1, provider.Calls);
    }
}
