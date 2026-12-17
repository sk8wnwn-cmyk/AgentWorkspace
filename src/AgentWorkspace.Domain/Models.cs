namespace AgentWorkspace.Domain;

public enum RuntimeKind { BuiltIn, LocalProcess, Remote }
public enum ProviderKind { Demo, ChatCompletions, Ollama }
public enum RunStatus { Running, Pausing, Paused, Stopping, Stopped, Completed, Failed, Interrupted, WaitingInput }
public enum WorkStatus { Pending, Ready, Running, Succeeded, Failed, Cancelled, Interrupted, WaitingInput }
public enum MessageKind { User, Agent, System, Execution }
public enum InputMode { NewTask, Supplement, Discussion }
public enum CoordinatorStep { Intake, Delivery, Dispatch }
public enum ExecutionRuntimeKind { Application, Dsh, Codex, LocalProcess, Remote }

public sealed record ProviderConnection
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新模型连接";
    public ProviderKind Kind { get; set; }
    public string BaseUrl { get; set; } = "";
    public string DefaultModel { get; set; } = "";
    public string CredentialRef { get; set; } = "";
    public bool SupportsTools { get; set; }
    public bool SupportsStructuredOutput { get; set; }
    public bool Enabled { get; set; } = true;
    public override string ToString() => Name;
}

public sealed record AgentDefinition
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新 Agent";
    public string Role { get; set; } = "执行";
    public string Initial { get; set; } = "助";
    public string Color { get; set; } = "#E0ECFF";
    public RuntimeKind Runtime { get; set; }
    public string ProviderId { get; set; } = "demo";
    public string ModelId { get; set; } = "demo";
    public string SystemPrompt { get; set; } = "根据任务要求完成工作，提供可检查的结果。";
    public string WorkspacePath { get; set; } = "";
    public bool AllowRead { get; set; }
    public bool AllowWrite { get; set; }
    public bool AllowCommands { get; set; }
    public string? SeatGroupId { get; set; }
    public DialogueSeat? Seat { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsApplicationAgent => Runtime == RuntimeKind.BuiltIn && Seat?.IsExternal != true;
    public string SessionId { get; set; } = "";
    public string ExternalCommand { get; set; } = "";
    public List<string> ExternalArguments { get; set; } = [];
    public string RemoteEndpoint { get; set; } = "";
    public bool ExternalCanSelectModel { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string ReasoningEffort { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ContextWindow { get; set; }
    public int ConfigVersion { get; set; } = 1;
    public bool Enabled { get; set; } = true;
}

public sealed record ChatGroup
{
    public const int MaxMembers = 16;
    public const int AvatarCount = 6;
    public const int AvatarImageSize = 32;
    public const int AvatarImageStride = AvatarImageSize * 3;
    public const int AvatarImageBytes = AvatarImageSize * AvatarImageStride;
    public const int AvatarImageEncodedLength = AvatarImageBytes * 4 / 3;
    private int? _avatarIndex;
    public int AvatarIndex
    {
        get => _avatarIndex ?? (int)(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Id))) % AvatarCount);
        set => _avatarIndex = value;
    }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AvatarPixels { get; set; }
    public const string DefaultBaseName = "新的群聊";
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = DefaultBaseName;

    public static string NextDefaultName(IEnumerable<string> existingNames)
    {
        bool hasBase = false;
        int maxNumber = 0;
        foreach (var raw in existingNames)
        {
            var name = raw?.Trim() ?? "";
            if (string.Equals(name, DefaultBaseName, StringComparison.Ordinal))
            {
                hasBase = true;
                continue;
            }
            const string prefix = DefaultBaseName + "-";
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                var suffix = name[prefix.Length..];
                if (suffix.Length > 0 && suffix.All(char.IsAsciiDigit) && int.TryParse(suffix, out int n) && n >= 1)
                    maxNumber = Math.Max(maxNumber, n);
            }
        }
        if (maxNumber > 0) return $"{DefaultBaseName}-{maxNumber + 1:D2}";
        return hasBase ? $"{DefaultBaseName}-01" : DefaultBaseName;
    }
    public List<string> MemberIds { get; set; } = [];
    public DialogueSource? Source { get; set; }
    public bool DialogueWorkflow { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CoordinatorId { get; set; }
    public int CoordinatorRequestLimit { get; set; } = 6;
    public string Workspace { get; set; } = "";
    public bool AutoCollaborate { get; set; } = true;
    public string? ActiveRunId { get; set; }
    public bool Archived { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TrashedUtc { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTrashed => TrashedUtc.HasValue;
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ReportedCharge(decimal Amount, string Unit);
public sealed record MessageUsage(long? InputTokens, long? OutputTokens, long? TotalTokens, ReportedCharge[] Charges, ReportedCharge? Balance = null);

public sealed record ChatMessage
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string GroupId { get; init; } = "";
    public string? RunId { get; init; }
    public string? TaskId { get; init; }
    public string? DialogueAgentId { get; init; }
    public string? SenderId { get; init; }
    public string SenderName { get; init; } = "我";
    public string Initial { get; init; } = "我";
    public string Color { get; init; } = "#E1EDFF";
    public MessageKind Kind { get; init; }
    public string Content { get; set; } = "";
    public string? ReplyToId { get; init; }
    public List<string> Mentions { get; init; } = [];
    public string? ArtifactId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? PlanRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MessageUsage? Usage { get; init; }
    public ExecutionActivity? Activity { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ExecutionActivity(DialogueStage? Stage, string Status, bool Active, ExecutionOperation[] Operations, string Error = "");
public sealed record ExecutionOperation(string Id, string Action, string Status, string Details = "", string Error = "");

public sealed record RunLimits
{
    public int MaxExecutions { get; set; } = 12;
    public int MaxModelRequests { get; set; } = 40;
    public int MaxToolCalls { get; set; } = 24;
    public int MaxMinutes { get; set; } = 15;
    public void Validate()
    {
        if (MaxExecutions is < 1 or > 128 || MaxModelRequests is < 1 or > 512 ||
            MaxToolCalls is < 0 or > 256 || MaxMinutes is < 1 or > 120)
            throw new DomainException("InvalidLimits", "限额超出允许范围，请检查执行次数、请求数、工具次数和时长。");
    }
}

public sealed record CollaborationRun
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string GroupId { get; init; } = "";
    public string Goal { get; set; } = "";
    public RunStatus Status { get; set; } = RunStatus.Running;
    public string StatusReason { get; set; } = "";
    public int InputRevision { get; set; } = 1;
    public int Generation { get; set; } = 1;
    public DateTimeOffset? DecisionSinceUtc { get; set; }
    public TimeSpan DecisionWait { get; set; }
    public DateTimeOffset? DesktopApprovalSinceUtc { get; set; }
    public DateTimeOffset? InterruptedSinceUtc { get; set; }
    public string? DecisionTaskId { get; set; }
    public string ApprovedPlan { get; set; } = "";
    public string RevisionNote { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DialogueStage? RevisionFeedbackStage { get; set; }
    public string? TraceArtifactId { get; set; }
    public string TraceMarkdown { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int TraceRevision { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TraceCopyError { get; set; }
    public int ExecutionCount { get; set; }
    public int ModelRequestCount { get; set; }
    public int CoordinatorRequestCount { get; set; }
    public int CoordinatorRequestLimit { get; set; } = 6;
    public int ToolCallCount { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public bool UsageKnown { get; set; }
    public RunLimits Limits { get; set; } = new();
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public List<WorkTask> Tasks { get; set; } = [];
}

public enum ReviewedStep { Requested, Started, Completed, Rejected }
public sealed record ReviewedOperation(string Id, string Tool, ReviewedStep Step, string Path = "",
    string Sha256 = "", int? ExitCode = null);
public sealed record WorkspaceDelivery(string RelativePath, string Sha256, long Bytes);

public enum ExternalDispatchState { Prepared, PossiblySent, Confirmed }
public sealed record ExternalDispatch(ExternalDispatchState State, int Generation);

public sealed record WorkTask
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string AgentId { get; set; } = "";
    public WorkStatus Status { get; set; } = WorkStatus.Pending;
    public List<string> Dependencies { get; set; } = [];
    public List<ReviewedOperation> ReviewedOperations { get; set; } = [];
    public List<string> ToolArtifactIds { get; set; } = [];
    public List<WorkspaceDelivery> Deliveries { get; set; } = [];
    public string? DeliveryWorkspace { get; set; }
    public string? ExecutionWorkspace { get; set; }
    public string? SessionEngine { get; set; }
    public string? EngineSessionId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionRuntimeKind? ExecutionRuntime { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExternalDispatch? Dispatch { get; set; }
    public DialogueStage? Stage { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoordinatorStep? Coordination { get; set; }
    public string Acceptance { get; set; } = "提供与任务目标一致、可检查的结果。";
    public string Result { get; set; } = "";
    public string? ExecutionId { get; set; }
    public string? ArtifactId { get; set; }
    public int Revision { get; set; } = 1;
    public int Attempt { get; set; }
    public int InputRevision { get; set; }
    public string Error { get; set; } = "";
}

public sealed record ArtifactRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string RunId { get; init; } = "";
    public string TaskId { get; init; } = "";
    public string Name { get; init; } = "";
    public string RelativePath { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record RunLogEntry
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string? GroupId { get; init; }
    public string? RunId { get; init; }
    public string? TaskId { get; init; }
    public string Level { get; init; } = "Information";
    public string Category { get; init; } = "系统";
    public string Summary { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public string Theme { get; set; } = "WarmDark";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string AccentTone { get; set; } = "Graphite";
    public string[] IdleColors { get; set; } = AuroraPalette.DefaultIdle();
    public string[] RunningColors { get; set; } = AuroraPalette.DefaultRunning();
    public string FontFamily { get; set; } = "HarmonyOS";
    public string IconPack { get; set; } = "Lucide";
    public const int DefaultGlassTransparency = 65;
    public int GlassTransparency { get; set; } = DefaultGlassTransparency;
    public bool ReduceMotion { get; set; }
    public bool UseSemanticRouter { get; set; } = true;
    public string RouterProviderId { get; set; } = "demo";
    public string RouterModelId { get; set; } = "demo";
    public RunLimits DefaultLimits { get; set; } = new();
}

public sealed record WorkspaceState
{
    public int SchemaVersion { get; set; } = 1;
    public long Revision { get; set; }
    public List<ProviderConnection> Providers { get; set; } = [];
    public List<AgentDefinition> Agents { get; set; } = [];
    public List<ChatGroup> Groups { get; set; } = [];
    public List<CollaborationRun> Runs { get; set; } = [];
    public List<ArtifactRecord> Artifacts { get; set; } = [];
    public AppSettings Settings { get; set; } = new();
}

public sealed class DomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
