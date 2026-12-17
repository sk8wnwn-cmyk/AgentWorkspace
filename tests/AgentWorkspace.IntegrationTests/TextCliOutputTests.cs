using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class TextCliOutputTests
{
    [Fact]
    public void CodexPreviewUpdatesBeforeCompletionAndCacheIsNotAddedTwice()
    {
        var output = new TextCliOutput("codex");
        output.Read("""{"type":"thread.started","thread_id":"test"}""");
        Assert.True(output.Read("""{"type":"item.updated","item":{"id":"m","type":"agent_message","text":"正在写"}}"""));
        Assert.Equal("正在写", output.Preview);
        Assert.Null(output.Result);
        output.Read("""{"type":"item.completed","item":{"id":"m","type":"agent_message","text":"写完了"}}""");
        output.Read("""{"type":"turn.completed","usage":{"input_tokens":80,"cached_input_tokens":70,"output_tokens":8}}""");
        Assert.Equal("写完了", output.Result);
        Assert.Equal(80, Assert.Single(output.Usage).InputTokens);
    }

    [Fact]
    public void ClientMeterKeepsUnitsAndOnlyTheLastResult()
    {
        var output = new TextCliOutput("claude-haha");
        output.Read("""{"type":"assistant","message":{"model":"deepseek-flash","content":[]}}""");
        output.Read("""{"type":"result","result":"A","total_cost_usd":0.001}""");
        output.Read("""{"type":"result","result":"B","usage":{"input_tokens":10,"output_tokens":4,"cache_read_input_tokens":5},"total_cost_usd":0.002}""");
        var receipt = Assert.Single(output.Usage);
        Assert.Equal("deepseek-flash", receipt.ModelId);
        Assert.Equal(15, receipt.InputTokens);
        Assert.Equal(4, receipt.OutputTokens);
        Assert.Equal("USD", Assert.Single(receipt.Charges!).Unit);
        Assert.Equal(.002m, receipt.Charges![0].Amount);
        var buddy = new TextCliOutput("workbuddy");
        buddy.Read("""{"type":"result","result":"ok","total_cost_usd":0,"modelUsage":{"glm-5":{"inputTokens":5}},"usage":{"input_tokens":5,"output_tokens":3}}""");
        Assert.Empty(Assert.Single(buddy.Usage).Charges!);
        Assert.Equal("glm-5", buddy.Usage[0].ModelId);
        buddy.Read("""{"type":"result","result":"ok","credits":0.03}""");
        Assert.Equal("credits", Assert.Single(Assert.Single(buddy.Usage).Charges!).Unit);
        var blank = new TextCliOutput("claude");
        blank.Read("""{"type":"result","result":"ok","balance":99}""");
        Assert.Empty(blank.Usage);
    }

    private sealed class LiveReader : TextReader
    {
        public readonly System.Threading.Channels.Channel<string?> Lines =
            System.Threading.Channels.Channel.CreateUnbounded<string?>();
        public override ValueTask<string?> ReadLineAsync(CancellationToken ct) => Lines.Reader.ReadAsync(ct);
    }

    [Fact]
    public async Task PreviewIncludesBurstTailWhileProcessIsStillRunning()
    {
        using var reader = new LiveReader();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var preview = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var collect = TextCliRuntime.CollectAsync(reader, "claude-haha", (evt, _) =>
        {
            if (evt.Kind == "preview" && evt.Text.Length > 1) preview.TrySetResult(evt.Text);
            return Task.CompletedTask;
        }, timeout.Token);
        reader.Lines.Writer.TryWrite("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"你"}}}""");
        reader.Lines.Writer.TryWrite("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"好"}}}""");
        Assert.Equal("你好", await preview.Task.WaitAsync(timeout.Token));
        Assert.False(collect.IsCompleted);
        reader.Lines.Writer.TryWrite("""{"type":"result","result":"你好！","is_error":false}""");
        reader.Lines.Writer.TryWrite(null);
        Assert.Equal("你好！", await collect);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("claude-haha")]
    public void PublicDeltaArrivesBeforeFinalResultWithoutDuplication(string engine)
    {
        var stream = new TextCliOutput(engine);
        Assert.False(stream.Read("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"private"}}}"""));
        Assert.True(stream.Read("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"第一段"}}}"""));
        Assert.Equal("第一段", stream.Preview);
        Assert.Null(stream.Result);
        Assert.False(stream.Read("""{"type":"result","is_error":false,"result":"第一段，第二段"}"""));
        Assert.Equal("第一段，第二段", stream.Result);
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("deveco")]
    public void TextEventsRemainOrderedAndErrorInvalidatesPartialAnswer(string engine)
    {
        var stream = new TextCliOutput(engine);
        Assert.True(stream.Read("""{"type":"text","part":{"text":"一"}}"""));
        Assert.True(stream.Read("""{"type":"text","part":{"text":"二"}}"""));
        Assert.Equal("一\n二", stream.Preview);
        Assert.Equal(stream.Preview, stream.Result);
        stream.Read("""{"type":"error"}""");
        Assert.Null(stream.Result);
    }

    [Fact]
    public void ClaudeErrorCannotPromotePreviewToFinalText()
    {
        var stream = new TextCliOutput("claude-haha");
        stream.Read("""{"type":"result","is_error":true,"result":"error detail"}""");
        Assert.Null(stream.Result);
    }
}
