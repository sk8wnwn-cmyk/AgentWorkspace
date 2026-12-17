using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Models;

/// <summary>Explicit Chat Completions-compatible and Ollama chat adapters; no vendor SDK dependency.</summary>
public sealed class HttpModelProvider(HttpClient http, ICredentialStore credentials) : IModelProvider
{
    public async Task<ConnectionTestResult> TestAsync(ProviderConnection connection, string modelId, bool inference, CancellationToken ct)
    {
        if (connection.Kind == ProviderKind.Demo)
            return new(true, "离线演示模式，不连接模型服务，也不产生API费用。");
        ValidateEndpoint(connection.BaseUrl);
        if (inference)
        {
            var text = new StringBuilder(); long? input = null, output = null;
            await foreach (var item in GenerateAsync(new(connection, modelId, [new("user", "请只回复：连接成功")], MaxOutputTokens: 32), ct))
            {
                if (item.Kind == "text") text.Append(item.Text);
                input = item.InputTokens ?? input; output = item.OutputTokens ?? output;
            }
            return new(true, "推理测试成功：" + text.ToString()[..Math.Min(text.Length, 120)], input, output);
        }
        var endpoint = connection.Kind == ProviderKind.Ollama
            ? connection.BaseUrl.TrimEnd('/').Replace("/api/chat", "", StringComparison.OrdinalIgnoreCase) + "/api/tags"
            : ChatEndpoint(connection.BaseUrl).Replace("/chat/completions", "/models", StringComparison.OrdinalIgnoreCase);
        using var request = CreateRequest(HttpMethod.Get, endpoint, connection);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw ProviderError((int)response.StatusCode);
        return new(true, "基础连接与模型列表端点可访问。尚未执行推理，不代表已验证模型工具能力。");
    }

    public async IAsyncEnumerable<ModelEvent> GenerateAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Connection.Kind == ProviderKind.Demo)
            throw new DomainException("DemoModel", "离线演示使用演示运行时，不是真实模型API。");
        ValidateEndpoint(request.Connection.BaseUrl);
        var ollama = request.Connection.Kind == ProviderKind.Ollama;
        var endpoint = ollama ? OllamaEndpoint(request.Connection.BaseUrl) : ChatEndpoint(request.Connection.BaseUrl);
        var messages = request.Messages.Select(m => MapMessage(m, ollama)).ToArray();
        var payload = new Dictionary<string, object?> { ["model"] = request.ModelId, ["messages"] = messages, ["stream"] = true };
        if (ollama)
        {
            payload["options"] = request.ContextWindow is > 0
                ? new { num_predict = request.MaxOutputTokens, num_ctx = request.ContextWindow.Value }
                : new { num_predict = request.MaxOutputTokens };
        }
        else
        {
            payload["max_tokens"] = request.MaxOutputTokens;
            payload["stream_options"] = new { include_usage = true };
            if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
                payload["reasoning_effort"] = request.ReasoningEffort;
            if (request.StructuredOutput && request.Connection.SupportsStructuredOutput)
                payload["response_format"] = new { type = "json_object" };
        }
        if (request.Tools is { Count: > 0 } && request.Connection.SupportsTools)
            payload["tools"] = request.Tools.Select(t => new { type = "function", function = new { name = t.Name, description = t.Description, parameters = t.Parameters } }).ToArray();
        using var message = CreateRequest(HttpMethod.Post, endpoint, request.Connection);
        message.Content = new StringContent(JsonSerializer.Serialize(payload, WireJson.Options), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw ProviderError((int)response.StatusCode);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var tools = new SortedDictionary<int, ToolAccumulator>();
        var finished = false; long? input = null, output = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length > 262_144) throw new DomainException("InvalidStream", "模型返回的单帧过大。");
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':')) continue;
            if (!ollama)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                line = line[5..].Trim();
                if (line == "[DONE]") { finished = true; break; }
            }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { throw new DomainException("InvalidStream", "模型流式返回不是有效JSON，可能已中断。"); }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out _)) throw new DomainException("ProviderError", "模型服务在流中返回错误，请查看服务端状态。");
                if (ollama)
                {
                    if (root.TryGetProperty("message", out var part))
                    {
                        if (part.TryGetProperty("content", out var content) && content.GetString() is { Length: > 0 } text)
                            yield return new("text", text);
                        if (part.TryGetProperty("tool_calls", out var calls))
                        {
                            var index = 0;
                            foreach (var call in calls.EnumerateArray())
                            {
                                var f = call.GetProperty("function");
                                tools[index++] = new() { Id = Guid.NewGuid().ToString("N"), Name = f.GetProperty("name").GetString() ?? "",
                                    Arguments = new StringBuilder(f.GetProperty("arguments").GetRawText()) };
                            }
                        }
                    }
                    if (root.TryGetProperty("done", out var done) && done.GetBoolean())
                    {
                        finished = true;
                        input = GetLong(root, "prompt_eval_count"); output = GetLong(root, "eval_count");
                    }
                }
                else
                {
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    { input = GetLong(usage, "prompt_tokens"); output = GetLong(usage, "completion_tokens"); }
                    if (root.TryGetProperty("choices", out var choices))
                    foreach (var choice in choices.EnumerateArray())
                    {
                        if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String) finished = true;
                        if (!choice.TryGetProperty("delta", out var delta)) continue;
                        if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 } text)
                            yield return new("text", text);
                        if (!delta.TryGetProperty("tool_calls", out var calls)) continue;
                        foreach (var call in calls.EnumerateArray())
                        {
                            var index = call.GetProperty("index").GetInt32();
                            if (!tools.TryGetValue(index, out var acc)) tools[index] = acc = new();
                            if (call.TryGetProperty("id", out var id)) acc.Id = id.GetString() ?? acc.Id;
                            if (call.TryGetProperty("function", out var function))
                            {
                                if (function.TryGetProperty("name", out var name)) acc.Name += name.GetString();
                                if (function.TryGetProperty("arguments", out var args)) acc.Arguments.Append(args.GetString());
                            }
                        }
                    }
                }
            }
        }
        if (!finished) throw new DomainException("StreamTruncated", "模型连接中断，未收到完整结束标记；本次结果未作为完成提交。");
        foreach (var tool in tools.Values)
        {
            if (tool.Arguments.Length > 131_072) throw new DomainException("ToolArgumentsTooLarge", "工具参数过大。");
            yield return new("tool", ToolCall: new(string.IsNullOrEmpty(tool.Id) ? Guid.NewGuid().ToString("N") : tool.Id, tool.Name, tool.Arguments.ToString()));
        }
        yield return new("usage", InputTokens: input, OutputTokens: output);
        yield return new("done");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string uri, ProviderConnection connection)
    {
        var message = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrEmpty(connection.CredentialRef))
        {
            var secret = credentials.Read(connection.CredentialRef);
            if (string.IsNullOrEmpty(secret)) throw new DomainException("CredentialMissing", "凭据不存在或无法读取，请重新保存API密钥。");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
        message.Headers.Accept.Add(new("application/json"));
        return message;
    }
    private static Dictionary<string, object?> MapMessage(ModelMessage message, bool ollama)
    {
        var value = new Dictionary<string, object?> { ["role"] = message.Role, ["content"] = message.Content };
        if (!ollama && message.ToolCallId is not null) value["tool_call_id"] = message.ToolCallId;
        if (message.ToolCalls is { Count: > 0 })
            value["tool_calls"] = message.ToolCalls.Select(call => new Dictionary<string, object?>
            {
                ["id"] = call.Id, ["type"] = "function",
                ["function"] = new Dictionary<string, object?> { ["name"] = call.Name,
                    ["arguments"] = ollama ? JsonSerializer.Deserialize<JsonElement>(call.Arguments) : call.Arguments }
            }).ToArray();
        return value;
    }
    public static void ValidateEndpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo))
            throw new DomainException("InvalidEndpoint", "请输入有效的HTTP/HTTPS服务地址，凭据请单独填写。");
    }
    private static string ChatEndpoint(string value) => value.TrimEnd('/').EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
        ? value.TrimEnd('/') : value.TrimEnd('/') + "/chat/completions";
    private static string OllamaEndpoint(string value) => value.TrimEnd('/').EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)
        ? value.TrimEnd('/') : value.TrimEnd('/') + "/api/chat";
    private static long? GetLong(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;
    private static DomainException ProviderError(int status) => status switch
    {
        401 or 403 => new("AuthFailed", "模型服务拒绝鉴权，请检查API密钥、权限与服务地址。"),
        429 => new("RateLimited", "模型服务限流，请稍后重试；本轮不会无限重试。"),
        404 => new("EndpointNotFound", "模型服务端点或模型不存在，请核对Base URL与模型ID。"),
        _ => new("ProviderError", $"模型服务返回HTTP {status}，请检查服务端状态。")
    };
    private sealed class ToolAccumulator
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; set; } = new();
    }
}
