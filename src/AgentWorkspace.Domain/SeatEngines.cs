namespace AgentWorkspace.Domain;

public static class SeatEngines
{
    public const string ReviewedTools = "reviewed-tools";
    public const string NativeTools = "native";
    public const string TextOnly = "text-only";
    public static bool SupportsReviewedTools(string? engine) =>
        IsTextCli(engine) || engine is "codex" or "dsh" || !IsExternal(engine) && !string.IsNullOrEmpty(engine) && engine != "demo";
    // DSH uses its own ACP approval channel. Other clients submit proposals to the workspace.
    public static bool UsesReviewedTools(DialogueSeat? seat) => seat is not null &&
        (seat.Permission == ReviewedTools && seat.Engine != "dsh" && SupportsReviewedTools(seat.Engine) ||
         seat.Permission == "read-only" && IsTextCli(seat.Engine));
    public static bool UsesNativeTools(DialogueSeat seat) => IsTextCli(seat.Engine) && seat.Permission == NativeTools;

    public static string PermissionFor(string engine, string permission)
    {
        if (permission is "" or "official") return IsExternal(engine) ? "read-only" : "official";
        if (permission == ReviewedTools && SupportsReviewedTools(engine)) return permission;
        if (IsTextCli(engine) && permission is TextOnly or "read-only" or NativeTools) return permission;
        if (engine is "codex" or "dsh" or "dsh-desktop" && permission is "read-only" or "workspace-write" or "danger-full-access")
            return permission;
        if (!IsExternal(engine) && engine != "demo" && permission == TextOnly) return permission;
        throw new DomainException("InvalidPermission", "所选引擎不支持该操作权限，请重新选择。");
    }

    public static bool HasPermissionMode(string? id) => IsWorkBuddy(id) || id is "claude" or "claude-haha";
    public static bool CanUseMode(string? id, string mode) => mode.Length == 0 ||
        HasPermissionMode(id) && mode is "dontAsk" or "default" or "plan" or "acceptEdits" ||
        IsWorkBuddy(id) && mode == "auto";
    public static bool IsWorkBuddy(string? id) => id is "workbuddy" or "workbuddy-ai";
    public static bool IsTextCli(string? id) => IsWorkBuddy(id) || id is "claude" or "claude-haha" or "deveco" or "opencode";
    public static bool IsExternal(string? id) => id is "dsh" or "dsh-desktop" or "codex" || IsTextCli(id);

    public static string DisplayName(string id) => id is "deveco" or "opencode" or "claude" ? Name(id) + "（CLI）" : Name(id);
    public static bool HasLogin(string? id) => id is "dsh" or "dsh-desktop" or "codex" || IsTextCli(id);

    public static string Name(string id) => id switch
    {
        "dsh" => "DeepSeek Harness",
        "dsh-desktop" => "DeepSeek Harness（已有会话）",
        "codex" => "Codex",
        "claude" => "Claude Code",
        "claude-haha" => "Claude Code Haha",
        "deveco" => "DevEco Code",
        "opencode" => "OpenCode",
        "workbuddy" => "WorkBuddy",
        "workbuddy-ai" => "WorkBuddy AI",
        "antigravity" => "Antigravity",
        "qoder" => "Qoder",
        "qoder-cn" => "Qoder CN",
        "zcode" => "ZCode",
        "doubao" => "豆包",
        "cursor" => "Cursor",
        "windsurf" => "Windsurf",
        "trae" => "Trae",
        "kiro" => "Kiro",
        _ => id
    };
}
