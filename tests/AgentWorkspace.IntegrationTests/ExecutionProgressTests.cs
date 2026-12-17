using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class ExecutionProgressTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupShowsLiveRoleActivityAndKeepsOneCardAfterCompletion(bool fail)
    {
        var runtime = new ProgressRuntime(fail);
        await using var fx = new EngineFixture(runtime);
        var group = (await fx.Snapshot()).State.Groups.Single();
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "在隔离环境验证执行记录", InputMode.NewTask, Mentions: [group.MemberIds[0]]));
        var running = await fx.WaitFor(s => s.Messages.Any(m => m.Activity is { Status: "输出中", Operations.Length: 1 }));
        var card = Assert.Single(running.Messages, m => m.Kind == MessageKind.Execution);
        Assert.Equal(group.MemberIds[0], card.SenderId);
        Assert.True(card.Activity!.Active);
        var operation = Assert.Single(card.Activity.Operations);
        Assert.Equal("work.txt", operation.Details);
        Assert.Equal("已完成", operation.Status);
        var previews = Assert.IsType<ExecutionPreview[]>(await fx.Command("execution.preview", new QueryRequest(group.Id)));
        Assert.Equal(new ExecutionPreview(card.Id, "正在生成工作文件"), Assert.Single(previews));
        Assert.Empty(Assert.IsType<ExecutionPreview[]>(await fx.Command("execution.preview", new QueryRequest("another-group"))));
        Assert.DoesNotContain(running.Messages, m => m.Kind == MessageKind.Agent);

        runtime.Finish.TrySetResult();
        var finished = await fx.WaitFor(s => s.Messages.Any(m => m.Id == card.Id && m.Activity is { Active: false }));
        var saved = Assert.Single(finished.Messages, m => m.Kind == MessageKind.Execution);
        Assert.Equal(card.Id, saved.Id);
        Assert.Empty(Assert.IsType<ExecutionPreview[]>(await fx.Command("execution.preview", new QueryRequest(group.Id))));
        if (fail)
        {
            Assert.Equal("执行失败", saved.Activity!.Status);
            Assert.Contains("测试故障", saved.Activity.Error);
            Assert.Contains("[已脱敏]", saved.Activity.Error);
            Assert.DoesNotContain("should-never-be-saved", JsonSerializer.Serialize(saved, WireJson.Options));
            Assert.Equal("失败", Assert.Single(saved.Activity.Operations).Status);
            Assert.DoesNotContain(finished.Messages, m => m.Kind == MessageKind.Agent);
        }
        else
        {
            Assert.Equal("已交付", saved.Activity!.Status);
            Assert.Equal("最终回复", Assert.Single(finished.Messages, m => m.Kind == MessageKind.Agent).Content);
        }
        Assert.Single(Assert.IsType<List<ChatMessage>>(await fx.Command("messages.list", new QueryRequest(group.Id, Search: "work.txt"))));
    }

    [Fact]
    public void CodexPublishesActualItemProgressAndKeepsTheLastReply()
    {
        var parser = new CliTurnResult();
        var events = new List<AgentEvent>();
        parser.Read("""{"type":"item.completed","item":{"id":"thought","type":"reasoning","text":"private input"}}""", "codex", events);
        var thought = Assert.Single(events);
        Assert.Equal("thinking", thought.Kind);
        Assert.Empty(thought.Text);
        events.Clear();
        parser.Read("""{"type":"item.started","item":{"id":"c","type":"command_execution","command":"python verify.py","status":"in_progress"}}""", "codex", events);
        parser.Read("""{"type":"item.completed","item":{"id":"c","type":"command_execution","command":"python verify.py","status":"failed","exit_code":2,"aggregated_output":"Error: invalid fixture"}}""", "codex", events);
        parser.Read("""{"type":"item.completed","item":{"id":"f","type":"file_change","changes":[{"kind":"add","path":"work.txt"}],"status":"completed"}}""", "codex", events);
        Assert.Equal(events[0].Operation!.Id, events[1].Operation!.Id);
        Assert.Contains("Error: invalid fixture", events[1].Operation!.Error);
        Assert.Contains("新增  work.txt", events[2].Operation!.Details);
        events.Clear();
        parser.Read("""{"type":"item.completed","item":{"id":"p","type":"agent_message","text":"公开进度"}}""", "codex", events);
        parser.Read("""{"type":"item.completed","item":{"id":"f","type":"agent_message","text":"最终回复"}}""", "codex", events);
        Assert.Equal(["公开进度", "最终回复"], events.Where(e => e.Kind == "preview").Select(e => e.Text));
        Assert.Equal("公开进度", Assert.Single(events, e => e.Operation is not null).Operation!.Details);
        Assert.Equal("最终回复", parser.Text);
    }

    private sealed class ProgressRuntime(bool fail) : IAgentRuntime
    {
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RuntimeCapabilities Capabilities { get; } = new(true, true, true, "test");

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services, [EnumeratorCancellation] CancellationToken ct)
        {
            await services.ReserveModelCall(ct);
            await services.ReportProgress!(new("activity", Operation: new("test-tool", "写入文件", "执行中", "work.txt")), ct);
            yield return new("activity", Operation: new("test-tool", "", "已完成"));
            yield return new("preview", "正在生成工作文件");
            await Finish.Task.WaitAsync(ct);
            if (fail)
            {
                yield return new("activity", Operation: new("test-tool", "", "失败", Error: "测试故障。password=should-never-be-saved"));
                throw new DomainException("FixtureError", "测试故障。password=should-never-be-saved");
            }
            yield return new("result", "最终回复");
            yield return new("done");
        }
    }
}
