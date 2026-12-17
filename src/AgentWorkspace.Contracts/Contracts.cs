using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Contracts;

public static class WireJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        MaxDepth = 48
    };
    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
}

public sealed record WorkspaceSnapshot(WorkspaceState State, List<ChatMessage> Messages, List<RunLogEntry> Logs, bool HasOlderMessages, int CurrentGroupRound = 0, DesktopApprovalPrompt? DesktopApproval = null, int PendingGroupFileCleanup = 0);
public sealed record ActivityQuery(string RunId, string? AfterId = null);
public sealed record SendMessageRequest(string GroupId, string Content, InputMode Mode, string? ReplyToId = null, List<string>? Mentions = null);
public sealed record SaveProviderRequest(ProviderConnection Provider, string? ApiKey = null);
public sealed record CoordinatorConfig(string Connection, string Model = "", int RequestLimit = 6,
    string ModelSource = "", string ReasoningEffort = "", string Permission = "", string NativeMode = "");
public sealed record GroupCoordinatorRequest(string GroupId, CoordinatorConfig Configuration);
public sealed record MemberSeatUpdateRequest(string GroupId, string AgentId, string Engine,
    string ModelSource = "", string Model = "", string ReasoningEffort = "", int? ContextWindow = null,
    string Permission = "", int? CoordinatorRequestLimit = null, string NativeMode = "");
public sealed record GroupRequest(string Name, List<string> MemberIds, string? Id = null, bool AutoCollaborate = true, int? AvatarIndex = null, List<DialogueSeat>? Seats = null, string Workspace = "", DialogueSource? Source = null, string? AvatarPixels = null, CoordinatorConfig? Coordinator = null);
public sealed record GroupAvatarRequest(string Id, int AvatarIndex, string? AvatarPixels = null);
public sealed record GroupPurgeRequest(string Id, string ConfirmedName);
public sealed record GroupFileCleanup(string GroupId, string[] RunIds, string[] TaskIds, GroupFileCleanupTarget[]? LocalFiles = null);
public sealed record GroupFileCleanupTarget(string Path, bool IsFile, string? ExpectedSha256 = null, EngineSessionLocation? Session = null);
public sealed record EngineSessionLocation(string Engine, string Id, bool IsLinked = false);
public sealed record GroupStorageIndex(string[] RunIds, string[] Workspaces, EngineSessionLocation[] Sessions,
    string[]? OtherWorkspaces = null, EngineSessionLocation[]? OtherSessions = null, GroupFileCleanupTarget[]? Traces = null,
    GroupFileCleanupTarget[]? Deliveries = null);
public sealed record StorageLocation(string Label, string Path, bool IsFile = false, bool CanDelete = false, string? Detail = null);
public sealed record GroupFileDeleteRequest(string GroupId, string Path);
public sealed record GroupLocalFile(StorageLocation Location, GroupFileCleanupTarget? Target = null, bool Automatic = false);

public interface IGroupLocalFiles
{
    IReadOnlyList<GroupLocalFile> Resolve(GroupStorageIndex index, CancellationToken ct);
    bool Delete(GroupFileCleanupTarget target);
}
public sealed record StorageSection(string Label, long Bytes);
public sealed record StorageUsage(StorageSection[] Sections, string Volume, long VolumeBytes, long FreeBytes, int Skipped);
public sealed record StorageCleanupResult(int PendingGroups, bool DatabaseCompacted);
public sealed record StorageClearRequest(bool Confirmed);
public sealed record DecisionRequest(string RunId, string TaskId, int Generation, string Action, int Option = 0, string Feedback = "",
    string? PlanVersionId = null, string? ReviewFile = null, string? ReviewerId = null, int? ReviewerConfig = null);
public sealed record PlanVersionRequest(string RunId, string TaskId, int Generation, string? PlanVersionId = null);
public sealed record PlanVersion(string Id, int Revision, string SeatName, bool IsCurrent);
public sealed record PlanResultReference(string Id, string TaskId, string SeatName, string ArtifactId, int? Revision);
public sealed record RunRequest(string RunId, string Action);
public sealed record TraceCopyRequest(string RunId, int? ExpectedRevision = null);
public sealed record RunDetailRequest(string GroupId, string RunId);
public sealed record RunDetailView(CollaborationRun Run, ArtifactRecord[] Artifacts);
public sealed record DshDesktopModelQuery(string Workspace, string SessionId);
public sealed record DshDesktopModelOption(string Provider, string Model, bool IsCurrent);
public sealed record DshSessionOption(string Id, string Title, string WorkspaceTitle, string Permission, bool Busy, bool IsBlank = false);
public sealed record DshToolApproval(string Id, string ToolName, string Reason, string Details, bool CanApprove);
public sealed record DesktopApprovalPrompt(string ExecutionId, string AgentName, DshToolApproval Approval);
public sealed record DesktopApprovalDecision(string ExecutionId, string ApprovalId, bool Approve);
public sealed record DshWorkspaceOption(bool Registered, string Title, List<DshSessionOption> Sessions);
public enum ExternalAgentAvailability { Available, Missing, NeedsLogin, Unavailable, CliDetected, DesktopOnly }
public sealed record AgentReasoningOption(string Value, string Label);
public sealed record AgentModelEntry(string SourceId, string SourceLabel, bool IsOfficialAccount, string ModelId, string DisplayName,
    AgentReasoningOption[]? ReasoningOptions = null, string DefaultReasoningEffort = "", int? DefaultContextWindow = null,
    bool SupportsCustomContextWindow = false);
public sealed record ExternalAgentProbe(string Engine, ExternalAgentAvailability Status, string[]? Models = null,
    AgentModelEntry[]? Entries = null, string[]? PermissionModes = null, string? Origin = null, string? ActiveSourceId = null);
public sealed record QuotaWindow(int? Minutes, decimal UsedPercent, long? ResetUtc);
public sealed record AccountQuota(QuotaWindow[] Windows, decimal? Balance = null, string? Unit = null, bool Unlimited = false);

public sealed record ExternalAgentCatalog(DateTimeOffset CheckedUtc, ExternalAgentProbe[] Engines);
public sealed record ExternalAgentCatalogStatus(ExternalAgentCatalog? Catalog, bool IsRefreshing = false, bool RefreshFailed = false);
public sealed record DialogueQuery(string GroupId, string AgentId, string? BeforeMessageId = null);
public sealed record QueryRequest(string? GroupId = null, string? BeforeMessageId = null, string? Search = null, bool WorkspaceOnly = false);
public sealed record ExecutionPreview(string ExecutionId, string Text);
public sealed record PathRequest(string Id, string? Destination = null);
public sealed record DeliveryPathRequest(string RunId, string TaskId, string RelativePath);
public sealed record ConnectionTestRequest(string ProviderId, string? ModelId = null, bool Inference = false);
public sealed record ConnectionTestResult(bool Success, string Message, long? InputTokens = null, long? OutputTokens = null);

public sealed record EngineEvent
{
    public string Type { get; init; } = "state.changed";
    public long Sequence { get; init; }
    public string? GroupId { get; init; }
    public string? RunId { get; init; }
    public string? TaskId { get; init; }
    public string? AgentId { get; init; }
    public string? ExecutionId { get; init; }
    public string Text { get; init; } = "";
}

public sealed record PipeEnvelope
{
    public int ProtocolVersion { get; init; } = 1;
    public string Kind { get; init; } = "request";
    public string RequestId { get; init; } = Guid.NewGuid().ToString("N");
    public string Method { get; init; } = "";
    public JsonElement Payload { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record ModelMessage(string Role, string Content, string? ToolCallId = null, List<ModelToolCall>? ToolCalls = null);
public sealed record ModelToolCall(string Id, string Name, string Arguments);
public sealed record ToolDefinition(string Name, string Description, JsonElement Parameters);
public sealed record ModelRequest(ProviderConnection Connection, string ModelId, List<ModelMessage> Messages,
    List<ToolDefinition>? Tools = null, bool StructuredOutput = false, int MaxOutputTokens = 4096,
    string ReasoningEffort = "", int? ContextWindow = null);
public sealed record ModelEvent(string Kind, string Text = "", ModelToolCall? ToolCall = null,
    long? InputTokens = null, long? OutputTokens = null);
public sealed record RuntimeCapabilities(bool CanSelectModel, bool CanCancel, bool CanStream, string Description,
    bool TracksExternalDispatch = false);
public sealed record ExecutionRequest(string ExecutionId, AgentDefinition Agent, ProviderConnection Connection,
    string Goal, WorkTask Task, List<ModelMessage> Context, int InputRevision, int Generation, string? ReviewPath = null);
public sealed record AgentEvent(string Kind, string Text = "", ModelToolCall? ToolCall = null,
    long? InputTokens = null, long? OutputTokens = null, bool RequestsRevision = false, ExecutionOperation? Operation = null,
    string? ModelId = null, long? TotalTokens = null, ReportedCharge[]? Charges = null, ReportedCharge? Balance = null);
public sealed record ToolResult(bool Success, string Content, ArtifactRecord? Artifact = null);
public sealed record ExecutionServices(Func<CancellationToken, Task> ReserveModelCall,
    Func<ModelToolCall, CancellationToken, Task<ToolResult>> ExecuteTool,
    Func<string, CancellationToken, Task>? BindDesktopSession = null,
    Func<DshToolApproval?, CancellationToken, Task>? DesktopApprovalChanged = null,
    Func<AgentEvent, CancellationToken, Task>? ReportProgress = null,
    Func<CancellationToken, Task>? MarkExternalDispatch = null,
    Func<ReviewedOperation, CancellationToken, Task>? RecordReviewedOperation = null);

public interface IModelProvider
{
    IAsyncEnumerable<ModelEvent> GenerateAsync(ModelRequest request, CancellationToken ct);
    Task<ConnectionTestResult> TestAsync(ProviderConnection connection, string modelId, bool inference, CancellationToken ct);
}
public interface IAgentRuntime
{
    RuntimeCapabilities Capabilities { get; }
    IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services, CancellationToken ct);
}

public interface IExternalTurnRecovery
{
    // This operation may read the original result, but must never send another prompt.
    Task<string?> ReadOriginalResultAsync(ExecutionRequest request, CancellationToken ct);
}
public interface IWorkspaceStore : IDisposable
{
    WorkspaceState Load();
    void Commit(WorkspaceState state, IReadOnlyList<ChatMessage>? messages = null, IReadOnlyList<RunLogEntry>? logs = null,
        string? commandId = null, IReadOnlyList<GroupFileCleanup>? groupPurges = null, bool clearHistory = false);
    void CommitAppend(long revision, IReadOnlyList<ChatMessage>? messages = null, IReadOnlyList<RunLogEntry>? logs = null,
        string? commandId = null);
    List<GroupFileCleanup> ReadGroupFileCleanup();
    int CountGroupFileCleanup();
    void CompleteGroupFileCleanup(string groupId);
    bool WasProcessed(string commandId);
    List<ChatMessage> ReadDialogue(DialogueQuery query, int count = 24);
    List<ChatMessage> ReadMessages(string groupId, string? beforeId = null, int count = 50, string? search = null);
    List<ChatMessage> SearchWorkspaceMessages(IReadOnlyList<string> groupIds, string search);
    ChatMessage? ReadMessage(string groupId, string id);
    List<PlanResultReference> ReadPlanResults(string groupId, string runId);
    List<RunLogEntry> ReadLogs(int count = 100);
    List<RunLogEntry> ReadActivity(ActivityQuery query);
    bool TryClaimExecution(string key, string executionId, string runId, string taskId, string agentId);
    void FinishExecution(string executionId, string status);
    void Backup(string destination);
    bool TryCompact();
}
public interface ICredentialStore
{
    string Save(string reference, string value);
    string? Read(string reference);
    void Delete(string reference);
    void PruneUnreferenced(IReadOnlySet<string> activeReferences) { }
}
public interface IClock { DateTimeOffset UtcNow { get; } }
public interface IArtifactStore
{
    ArtifactRecord Write(string runId, string taskId, string name, string content);
    string Resolve(ArtifactRecord artifact);
    GroupFileCleanup FindUntrackedFiles(string cleanupId, IReadOnlyList<GroupFileCleanup> tracked);
    void RemoveGroupFiles(GroupFileCleanup cleanup);
}
public interface IWorkspaceClient : IAsyncDisposable
{
    event Action<EngineEvent>? EventReceived;
    Task<T> SendAsync<T>(string method, object? payload = null, CancellationToken ct = default);
}
