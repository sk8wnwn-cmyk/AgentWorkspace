using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

public sealed class RemoteAgentRuntime(HttpClient http, ICredentialStore credentials) : IAgentRuntime
{
    public RuntimeCapabilities Capabilities { get; } = new(false, false, true, "HTTP POST/NDJSON任务协议；停止仅终止本机接收，不保证取消远端内部工作。",
        TracksExternalDispatch: true);
    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services, [EnumeratorCancellation] CancellationToken ct)
    {
        await services.ReserveModelCall(ct);
        using var message = new HttpRequestMessage(HttpMethod.Post, request.Agent.RemoteEndpoint)
        { Content = new StringContent(JsonSerializer.Serialize(ExternalProtocol.CreateRequest(request), WireJson.Options), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(request.Connection.CredentialRef))
        {
            var key = credentials.Read(request.Connection.CredentialRef);
            if (!string.IsNullOrEmpty(key)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        if (services.MarkExternalDispatch is { } mark) await mark(ct);
        ct.ThrowIfCancellationRequested();
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new DomainException("RemoteAgentError", $"远程Agent返回HTTP {(int)response.StatusCode}。");
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var done = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var e = ExternalProtocol.Parse(line); if (e.Kind == "done") done = true;
            yield return e;
        }
        if (!done) throw new DomainException("RemoteAgentInterrupted", "远程Agent未返回结束事件，结果尚未确认。");
    }
}
