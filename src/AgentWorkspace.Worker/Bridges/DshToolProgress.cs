using System.Text.Json;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Worker.Bridges;

internal static class DshToolProgress
{
    internal static ExecutionOperation? Read(JsonElement update, string id)
    {
        if (id.Length is 0 or > 160) return null;
        var input = Child(update, "rawInput");
        var kind = Field(update, "kind");
        var name = Field(update, "name");
        if (name.Length == 0)
        {
            var title = Field(update, "title");
            if (title.Length is > 0 and <= 60 && title.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) name = title;
        }
        var action = kind switch
        {
            "read" => "读取文件", "edit" => "修改文件", "delete" => "删除文件", "move" => "移动文件",
            "execute" => "运行命令", "search" => "搜索", "fetch" => "获取内容",
            _ => name switch
            {
                "read" or "read_file" or "fs_read" => "读取文件",
                "write" or "write_file" or "fs_write" => "写入文件",
                "edit" or "replace" or "apply_patch" => "修改文件",
                _ => Field(input, "command").Length > 0 ? "运行命令" : name
            }
        };
        var paths = new List<string>();
        foreach (var key in new[] { "path", "file", "file_path", "filePath" })
            if (Field(input, key) is { Length: > 0 } path) paths.Add(path);
        foreach (var file in Elements(update, "locations").Concat(Elements(update, "content")).Take(12))
            if (Field(file, "path") is { Length: > 0 } path) paths.Add(path);
        var command = Field(input, "command");
        var details = paths.Count > 0
            ? string.Join("\n", paths.Distinct().Take(6))
            : command.Length > 0 ? AgentWorkspace.Contracts.PublicExecutionText.CommandName(command) : "";
        var status = Field(update, "status") switch
        {
            "pending" => "等待执行", "in_progress" => "执行中", "completed" => "已完成", "failed" => "失败", _ => ""
        };
        var output = Child(update, "rawOutput");
        var error = "";
        if (status == "失败")
        {
            error = Field(output, "error");
            if (error.Length == 0) error = Field(Child(output, "error"), "message");
            if (error.Length == 0) error = Field(output, "message");
            if (error.Length == 0) error = "DSH 报告工具执行失败。";
        }
        return new("dsh:" + id, action, status, details, error);
    }

    private static JsonElement Child(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) ? child : default;
    private static string Field(JsonElement value, string name) =>
        Child(value, name) is { ValueKind: JsonValueKind.String } child ? child.GetString() ?? "" : "";
    private static IEnumerable<JsonElement> Elements(JsonElement value, string name) =>
        Child(value, name) is { ValueKind: JsonValueKind.Array } child ? child.EnumerateArray() : [];
}
