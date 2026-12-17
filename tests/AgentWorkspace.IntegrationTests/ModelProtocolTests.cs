using System.Net;
using System.Text;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Models;
using Xunit;

namespace AgentWorkspace.IntegrationTests;
public sealed class ModelProtocolTests
{
    private sealed class StubHandler(string content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8) });
    }
    private static ModelRequest Request(ProviderKind kind = ProviderKind.ChatCompletions) => new(new() { Kind = kind, BaseUrl = "http://localhost:12345/v1" }, "test-model", [new("user", "测试")]);
    [Fact] public async Task ChatStream_MapsUnicodeUsageAndFinish()
    {
        var data = "data: {\"choices\":[{\"delta\":{\"content\":\"中文🙂\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3}}\n\ndata: [DONE]\n\n";
        using var http = new HttpClient(new StubHandler(data)); var provider = new HttpModelProvider(http, new MemoryCredentials());
        var events = new List<ModelEvent>(); await foreach (var e in provider.GenerateAsync(Request(), default)) events.Add(e);
        Assert.Contains(events, e => e.Kind == "text" && e.Text == "中文🙂");
        Assert.Contains(events, e => e.InputTokens == 12 && e.OutputTokens == 3); Assert.Equal("done", events[^1].Kind);
    }
    [Fact] public async Task IncompleteStream_IsNotTreatedAsSuccessfulOutput()
    {
        using var http = new HttpClient(new StubHandler("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n"));
        var provider = new HttpModelProvider(http, new MemoryCredentials());
        var error = await Assert.ThrowsAsync<DomainException>(async () => { await foreach (var _ in provider.GenerateAsync(Request(), default)) { } });
        Assert.Equal("StreamTruncated", error.Code);
    }
    [Fact] public async Task Unauthorized_IsNotExposedAsRawServerBody()
    {
        using var http = new HttpClient(new StubHandler("server echoed sensitive test key", HttpStatusCode.Unauthorized));
        var provider = new HttpModelProvider(http, new MemoryCredentials());
        var error = await Assert.ThrowsAsync<DomainException>(async () => { await foreach (var _ in provider.GenerateAsync(Request(), default)) { } });
        Assert.Equal("AuthFailed", error.Code); Assert.DoesNotContain("sensitive", error.Message);
    }
    [Fact] public async Task OllamaStream_MapsContentAndCounts()
    {
        using var http = new HttpClient(new StubHandler("{\"message\":{\"content\":\"本地回复\"},\"done\":false}\n{\"message\":{\"content\":\"\"},\"done\":true,\"prompt_eval_count\":7,\"eval_count\":4}\n"));
        var provider = new HttpModelProvider(http, new MemoryCredentials()); var events = new List<ModelEvent>();
        await foreach (var e in provider.GenerateAsync(Request(ProviderKind.Ollama), default)) events.Add(e);
        Assert.Contains(events, e => e.Text == "本地回复"); Assert.Contains(events, e => e.InputTokens == 7 && e.OutputTokens == 4);
    }
}
