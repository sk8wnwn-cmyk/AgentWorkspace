using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

internal static class CodexToolProgress
{
    internal static AgentEvent? Read(JsonElement item, bool completed)
    {
        var kind = Field(item, "type");
        if (kind == "reasoning") return new("thinking");
        var id = Field(item, "id");
        if (id.Length is 0 or > 160) return null;
        var action = kind switch
        {
            "command_execution" => "运行命令",
            "file_change" => "文件改动",
            "mcp_tool_call" => "调用工具",
            "web_search" => "搜索网页",
            "error" => "Codex 错误",
            _ => ""
        };
        if (action.Length == 0) return null;
        int? exit = Child(item, "exit_code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var value) ? value : null;
        var failed = kind == "error" || Field(item, "status") == "failed" || exit is not (null or 0);
        var error = Field(Child(item, "error"), "message");
        if (kind == "error") error = Field(item, "message");
        if (failed && kind == "command_execution")
        {
            error = exit is { } exitCode ? $"命令退出码 {exitCode}。" : "Codex 报告命令执行失败。";
            var diagnostic = Field(item, "aggregated_output").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(line => line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("failed", StringComparison.OrdinalIgnoreCase) || line.Contains("错误", StringComparison.Ordinal));
            if (diagnostic is not null) error += " " + diagnostic;
        }
        var details = kind switch
        {
            "command_execution" => PublicExecutionText.CommandName(Field(item, "command")),
            "file_change" => Changes(Child(item, "changes")),
            "mcp_tool_call" => Field(item, "tool"),
            _ => ""
        };
        return new("activity", Operation: new("codex:" + id, action,
            failed ? "失败" : completed ? "已完成" : "执行中", details, error));
    }

    private static string Changes(JsonElement changes) => changes.ValueKind == JsonValueKind.Array
        ? string.Join("\n", changes.EnumerateArray().Take(8).Select(change =>
        {
            string action = Field(change, "kind") switch { "add" => "新增", "delete" => "删除", "update" => "修改", _ => "改动" };
            return $"{action}  {Field(change, "path")}";
        }))
        : "";

    private static JsonElement Child(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) ? child : default;
    internal static string Field(JsonElement value, string name) =>
        Child(value, name) is { ValueKind: JsonValueKind.String } child ? child.GetString() ?? "" : "";
}
