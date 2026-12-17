using System.Text;
using System.Text.Json;
using AgentWorkspace.Domain;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Infrastructure.Runtimes;

internal sealed class TextCliOutput(string engine, bool native = false)
{
    private readonly CliTurnResult? _codex = engine == "codex" ? new() : null;
    private readonly bool _claude = engine is "claude" or "claude-haha" || SeatEngines.IsWorkBuddy(engine);
    private readonly StringBuilder _text = new();
    private string? _final;
    private bool _failed;
    private string? _model;
    public List<AgentEvent> Usage { get; } = [];
    public string Preview => _text.ToString();
    public string? Result => _failed ? null : _codex is not null
        ? _codex is { Completed: true, HasSession: true, ErrorCode: "", ErrorMessage: "" } ? _codex.Text : null
        : _claude ? _final : Preview.Trim();

    // Only public assistant text can reach the preview. The final Claude result
    // replaces the preview, never appends a second copy to the conversation.
    public bool Read(string line)
    {
        if (_failed || string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) return false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            static string? Field(JsonElement node, string key) =>
                node.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            string? type = Field(root, "type");
            if (type is "assistant" or "result" or "error" && SeatEngines.IsWorkBuddy(engine) &&
                (line.Contains("Authentication required", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("AuthenticationRequiredError", StringComparison.Ordinal)))
                throw new DomainException("CliLogin", "请先在对应的 CodeBuddy CLI 中使用 /login 登录，再刷新本机 Agent。");
            if (type == "error" && line.Contains("ModelNotFound", StringComparison.Ordinal))
                throw new DomainException("CliModel", "客户端未找到指定模型，请检查模型来源与 ID。");
            if (type == "error" || !native && type == "tool_use") { _failed = true; return false; }
            if (!native && type == "assistant" && root.TryGetProperty("message", out var message) &&
                message.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array &&
                blocks.EnumerateArray().Any(block => Field(block, "type") == "tool_use"))
            { _failed = true; return false; }
            if (_codex is not null)
            {
                if (type is "turn.failed" || type is "item.started" or "item.completed" &&
                    root.TryGetProperty("item", out var item) && Field(item, "type") is "command_execution" or "file_change" or "mcp_tool_call")
                { _failed = true; return false; }
                List<AgentEvent> events = [];
                _codex.Read(line, "codex", events);
                Usage.AddRange(events.Where(e => e.Kind == "usage"));
                var snapshot = events.LastOrDefault(e => e.Kind == "preview");
                if (snapshot is null || snapshot.Text == Preview) return false;
                _text.Clear().Append(snapshot.Text);
                return true;
            }
            string? text;
            if (_claude)
            {
                if (type == "assistant" && root.TryGetProperty("message", out var assistant))
                    _model = Field(assistant, "model") ?? _model;
                if (type == "result" || (type is null && root.TryGetProperty("result", out _)))
                {
                    _failed = root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
                    _final = Field(root, "result");
                    // A CLI may emit several cumulative result snapshots.
                    Usage.Clear();
                    if (CliMeter.Read(root, _model, claude: true) is { } receipt) Usage.Add(receipt);
                    return false;
                }
                if (type != "stream_event" || !root.TryGetProperty("event", out var evt) ||
                    Field(evt, "type") != "content_block_delta" || !evt.TryGetProperty("delta", out var delta) ||
                    Field(delta, "type") != "text_delta") return false;
                text = Field(delta, "text");
            }
            else
            {
                if (!root.TryGetProperty("part", out var part)) return false;
                if (type == "step_finish" && CliMeter.Read(part, step: true) is { } receipt) Usage.Add(receipt);
                if (type != "text") return false;
                text = Field(part, "text");
            }
            if (string.IsNullOrEmpty(text)) return false;
            if (!_claude && _text.Length > 0) _text.Append('\n');
            _text.Append(text);
            if (_text.Length > 64000) throw new DomainException("CliOutputLimit", "本机 Agent 返回内容过长。");
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _failed = true;
            return false;
        }
    }
}
