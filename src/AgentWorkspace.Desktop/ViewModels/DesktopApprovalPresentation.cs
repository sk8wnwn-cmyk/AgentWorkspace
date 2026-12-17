using System.Text.Json;
using AgentWorkspace.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class DesktopApprovalPresentation : ObservableObject
{
    public DesktopApprovalPrompt Request { get; }
    public string Summary { get; }
    public string Purpose { get; }
    public string Permission { get; }
    public string Target { get; }
    public string Command { get; }
    public string Details { get; }
    public string ProposedContent { get; } = "";

    [ObservableProperty] private bool _isExpanded;

    public DesktopApprovalPresentation(DesktopApprovalPrompt request)
    {
        Request = request;
        var approval = request.Approval;
        JsonElement arguments = default;
        try { arguments = JsonSerializer.Deserialize<JsonElement>(approval.Details, WireJson.Options); }
        catch (JsonException) { }
        Command = Read(arguments, "command");
        Target = FirstText(Read(arguments, "path"), Read(arguments, "file_path"), Read(arguments, "filePath"));
        var operation = Command.Length > 0 ? "运行命令" : Target.Length > 0 ? "文件操作" : FirstText(approval.ToolName, "工具操作");
        Permission = Read(arguments, "sandbox_permissions") switch
        {
            "danger-full-access" => "完全访问（这次操作不受工作区限制）",
            "workspace-write" => "工作区读写",
            "read-only" => "只读",
            "" => "沿用当前席位的权限",
            var other => other
        };
        Purpose = FirstText(Read(arguments, "justification"), approval.Reason, Read(arguments, "description"));
        if (approval.Id.StartsWith("workspace:", StringComparison.Ordinal))
        {
            IsExpanded = true;
            if (approval.ToolName == "write" && arguments.TryGetProperty("content", out var body))
                ProposedContent = body.GetString() is { Length: > 0 } value ? value : "（写入空文件）";
            operation = approval.ToolName switch
            {
                "write" => "写入文件", "read" => "读取文件", "list" => "列出目录", _ => operation
            };
            Summary = $"等待审批 · {request.AgentName} · {operation}";
        }
        else Summary = $"等待 DSH 审批 · {request.AgentName} · {operation}";
        Details = approval.Details;
    }

    private static string Read(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? "" : "";

    private static string FirstText(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
}
