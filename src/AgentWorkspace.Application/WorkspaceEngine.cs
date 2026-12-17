using System.Collections.Concurrent;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;

namespace AgentWorkspace.Application;

/// <summary>Application boundary. All mutations are serialized; external execution never holds the state gate.</summary>
public sealed partial class WorkspaceEngine : IAsyncDisposable
{
    private readonly IWorkspaceStore _store;
    private readonly ICredentialStore _credentials;
    private readonly IArtifactStore _artifacts;
    private readonly IGroupLocalFiles? _groupLocalFiles;
    private readonly IModelProvider _models;
    private readonly Func<AgentDefinition, ProviderConnection, IAgentRuntime> _runtime;
    private readonly IClock _clock;
    private readonly bool _enforceCoordinator;
    private WorkspaceState _state;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _traceCopyGate = new(1, 1);
    private readonly ExecutionSlots _executionSlots = new(2);
    private readonly ConcurrentDictionary<string, byte> _activeLoops = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runCancellation = new();
    private readonly object _loopLifecycle = new();
    private readonly HashSet<Task> _backgroundTasks = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, DesktopApprovalPrompt> _desktopApprovals = new();
    private readonly List<ChatMessage> _pendingMessages = [];
    private readonly List<RunLogEntry> _pendingLogs = [];
    private readonly List<PendingTraceCopy> _pendingTraceCopies = [];
    private readonly ConcurrentQueue<PendingTraceCopy> _committedTraceCopies = new();
    private readonly object _credentialLock = new();
    private readonly Dictionary<string, int> _activeCredentialUses = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _retiredCredentialRefs = new(StringComparer.OrdinalIgnoreCase);
    public event Action<EngineEvent>? Changed;

    private sealed class CredentialLease(WorkspaceEngine owner, string? credentialRef) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (credentialRef is null || Interlocked.Exchange(ref _disposed, 1) != 0) return;
            owner.ReleaseCredentialLease(credentialRef);
        }
    }

    private IDisposable AcquireCredentialLease(string? credentialRef)
    {
        if (string.IsNullOrEmpty(credentialRef)) return new CredentialLease(this, null);
        lock (_credentialLock)
        {
            _activeCredentialUses[credentialRef] = _activeCredentialUses.GetValueOrDefault(credentialRef) + 1;
        }
        return new CredentialLease(this, credentialRef);
    }

    private void ReleaseCredentialLease(string credentialRef)
    {
        var deleteNow = false;
        lock (_credentialLock)
        {
            if (_activeCredentialUses.TryGetValue(credentialRef, out var count))
            {
                if (count <= 1)
                {
                    _activeCredentialUses.Remove(credentialRef);
                    deleteNow = _retiredCredentialRefs.Remove(credentialRef);
                }
                else
                {
                    _activeCredentialUses[credentialRef] = count - 1;
                }
            }
        }
        if (deleteNow) TryDeleteCredential(credentialRef);
    }

    private void RetireCredentialRef(string? credentialRef)
    {
        if (string.IsNullOrEmpty(credentialRef)) return;
        if (_state.Providers.Any(p => string.Equals(p.CredentialRef, credentialRef, StringComparison.OrdinalIgnoreCase)))
            return;
        var deleteNow = false;
        lock (_credentialLock)
        {
            if (_activeCredentialUses.GetValueOrDefault(credentialRef) > 0)
                _retiredCredentialRefs.Add(credentialRef);
            else
                deleteNow = true;
        }
        if (deleteNow) TryDeleteCredential(credentialRef);
    }

    private void TryDeleteCredential(string? credentialRef)
    {
        if (string.IsNullOrEmpty(credentialRef)) return;
        try { _credentials.Delete(credentialRef); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public WorkspaceEngine(IWorkspaceStore store, ICredentialStore credentials, IArtifactStore artifacts,
        IModelProvider models, Func<AgentDefinition, ProviderConnection, IAgentRuntime> runtime, IClock clock,
        IGroupLocalFiles? groupLocalFiles = null, bool enforceCoordinator = false, bool seedDemoGroup = false)
    {
        _store = store; _credentials = credentials; _artifacts = artifacts; _models = models; _runtime = runtime; _clock = clock;
        _groupLocalFiles = groupLocalFiles;
        _enforceCoordinator = enforceCoordinator;
        _state = store.Load();
        if (_state.Providers.Count == 0 && _state.Agents.Count == 0 && _state.Groups.Count == 0)
            SeedDemo(seedDemoGroup);
        foreach (var run in _state.Runs.Where(r => r.Status is RunStatus.Running or RunStatus.Pausing or RunStatus.Stopping))
        {
            run.Status = RunStatus.Interrupted;
            run.InterruptedSinceUtc = run.DesktopApprovalSinceUtc ?? _clock.UtcNow;
            run.DesktopApprovalSinceUtc = null;
            run.StatusReason = FindUncertainExternalTask(run) is null
                ? "上次进程中断。请先核对已执行操作，再选择继续或停止。"
                : ExternalOutcomeUnknown;
            run.Generation++;
            foreach (var task in run.Tasks.Where(t => t.Status == WorkStatus.Running)) task.Status = WorkStatus.Interrupted;
            AddLog(run, null, "恢复", run.StatusReason, "Warning");
        }
        Commit();
        _credentials.PruneUnreferenced(_state.Providers.Select(p => p.CredentialRef)
            .Where(r => !string.IsNullOrEmpty(r)).ToHashSet(StringComparer.OrdinalIgnoreCase));
        ProcessGroupFileCleanup();
    }

    private void SeedDemo(bool includeGroup)
    {
        _state.Providers.Add(new() { Id = "demo", Name = "离线演示", Kind = ProviderKind.Demo, DefaultModel = "demo" });
        var roles = new[] { ("规划助手", "规划", "规", "#DDEBFF"), ("执行助手", "执行", "执", "#DAF3E4"), ("审核助手", "审核", "审", "#EADFFC") };
        foreach (var (name, role, initial, color) in roles)
            _state.Agents.Add(new() { Name = name, Role = role, Initial = initial, Color = color,
                SystemPrompt = $"你是{role}助手。根据任务要求完成工作，给出具体可检查的结果。" });
        if (!includeGroup) return;
        var group = new ChatGroup { Name = "方案协作组", MemberIds = _state.Agents.Select(a => a.Id).ToList() };
        _state.Groups.Add(group);
        _pendingMessages.Add(new() { GroupId = group.Id, Kind = MessageKind.System, SenderName = "工作空间", Initial = "·",
            Content = "欢迎使用 Agent Workspace。当前成员使用离线演示：发送一个任务即可体验分工、审核、修订与结束。真实工作请先添加模型连接，再为各 Agent 选择模型。" });
    }

    private void Commit(string? commandId = null, IReadOnlyList<GroupFileCleanup>? groupPurges = null, bool clearHistory = false)
    {
        // Fixed-size group thumbnails add at most 256 KiB to a snapshot, independently of editable configuration text.
        var groups = _state.Groups.Select(g => g with { AvatarPixels = null });
        if (JsonSerializer.SerializeToUtf8Bytes(new { _state.Providers, _state.Agents, groups, _state.Settings }, WireJson.Options).Length > 400_000)
            throw new DomainException("ConfigurationTooLarge", "当前工作区配置超过400KiB限额，请减少过长提示词、参数或Agent数量。");
        _state.Revision++;
        try
        {
            _store.Commit(_state, _pendingMessages, _pendingLogs, commandId, groupPurges, clearHistory);
            foreach (var copy in _pendingTraceCopies) _committedTraceCopies.Enqueue(copy);
        }
        catch
        {
            _state = _store.Load();
            throw;
        }
        finally { _pendingMessages.Clear(); _pendingLogs.Clear(); _pendingTraceCopies.Clear(); }
        Changed?.Invoke(new() { Sequence = _state.Revision });
    }

    private void CommitAppend(string? commandId = null)
    {
        _state.Revision++;
        try
        {
            _store.CommitAppend(_state.Revision, _pendingMessages, _pendingLogs, commandId);
        }
        catch
        {
            _state = _store.Load();
            throw;
        }
        finally { _pendingMessages.Clear(); _pendingLogs.Clear(); }
        Changed?.Invoke(new() { Sequence = _state.Revision });
    }

    private void AddLog(CollaborationRun? run, WorkTask? task, string category, string text, string level = "Information")
        => _pendingLogs.Add(new() { GroupId = run?.GroupId, RunId = run?.Id, TaskId = task?.Id,
            Category = category, Summary = text, Level = level, CreatedUtc = _clock.UtcNow });

    private static T Read<T>(JsonElement payload) => payload.Deserialize<T>(WireJson.Options)
        ?? throw new DomainException("ValidationFailed", "请求数据为空。");
    private static void Require(bool condition, string message, string code = "ValidationFailed")
    { if (!condition) throw new DomainException(code, message); }

    public async Task<object> HandleAsync(string method, JsonElement payload, string commandId, CancellationToken ct = default)
    {
        if (method == "providers.test") return await TestProviderAsync(Read<ConnectionTestRequest>(payload), ct);
        if (method == "runs.copyTrace")
        {
            await RewriteTraceCopyAsync(Read<TraceCopyRequest>(payload), commandId, ct);
            return true;
        }
        var startRuns = new List<string>();
        StagedCredentialChange? stagedCredential = null;
        await _gate.WaitAsync(ct);
        try
        {
            if (method == "workspace.snapshot")
            {
                var query = payload.ValueKind == JsonValueKind.Object ? Read<QueryRequest>(payload) : new();
                var groupId = query.WorkspaceOnly ? null : query.GroupId;
                if (!query.WorkspaceOnly && (groupId is null || !_state.Groups.Any(g => g.Id == groupId && !g.IsTrashed)))
                    groupId = _state.Groups.FirstOrDefault(g => !g.Archived && !g.IsTrashed)?.Id;
                var messages = groupId is null ? [] : ReadGroupMessages(groupId);
                var older = messages.Count > 0 && _store.ReadMessages(groupId!, messages[0].Id, 1).Count > 0;
                var activeId = _state.Groups.FirstOrDefault(g => g.Id == groupId)?.ActiveRunId;
                return SnapshotProjection.Create(_state, messages, _store.ReadLogs(), groupId, older) with
                {
                    DesktopApproval = activeId is null ? null : _desktopApprovals.GetValueOrDefault(activeId),
                    PendingGroupFileCleanup = _store.CountGroupFileCleanup()
                };
            }
            if (method == "dialogues.messages")
            {
                var q = Read<DialogueQuery>(payload);
                var group = _state.Groups.SingleOrDefault(g => g.Id == q.GroupId);
                Require(group is not null && !group.IsTrashed && _state.Agents.Any(a => a.Id == q.AgentId &&
                    (a.SeatGroupId == q.GroupId || group.MemberIds.Contains(a.Id)) && a.IsApplicationAgent), "找不到该群的应用内成员。");
                return _store.ReadDialogue(q);
            }
            if (method == "messages.list")
            {
                var q = Read<QueryRequest>(payload);
                if (_state.Groups.Any(g => g.Id == q.GroupId && g.IsTrashed)) return new List<ChatMessage>();
                return ReadGroupMessages(q.GroupId ?? "", q.BeforeMessageId, q.Search);
            }
            if (method == "messages.searchWorkspace")
            {
                var term = Read<QueryRequest>(payload).Search?.Trim();
                if (string.IsNullOrEmpty(term)) return new List<ChatMessage>();
                Require(term.Length <= 160, "搜索词最多 160 个字符。");
                var ids = _state.Groups.Where(g => !g.Archived && !g.IsTrashed).Select(g => g.Id).ToArray();
                return _store.SearchWorkspaceMessages(ids, term);
            }
            if (method == "execution.preview")
            {
                var q = Read<QueryRequest>(payload);
                return _liveProgress.Values.Where(p => p.Message.GroupId == q.GroupId && p.Preview.Length > 0)
                    .Select(p => new ExecutionPreview(p.Message.Id, p.Preview.ToString())).ToArray();
            }
            if (method == "runs.choices")
            {
                var id = Read<PathRequest>(payload).Id;
                var run = _state.Runs.FirstOrDefault(r => r.Id == id) ?? throw new DomainException("RunMissing", "任务不存在。");
                RequireVisibleGroup(run.GroupId);
                return run.Tasks.FirstOrDefault(t => t.Id == run.DecisionTaskId)?.Stage == DialogueStage.Review
                    ? new[] { run.Tasks.Single(t => t.Id == run.DecisionTaskId).Result } : PlanOptions(run);
            }
            if (method is "runs.planVersions" or "runs.planOptions")
            {
                var query = Read<PlanVersionRequest>(payload);
                var run = FindDecision(query.RunId, query.TaskId, query.Generation);
                Require(run.Tasks.Any(t => t.Id == query.TaskId && t.Stage == DialogueStage.Plan), "当前没有待确认的计划。");
                return method == "runs.planVersions" ? PlanVersions(run) : ReadPlanOptions(run, query.PlanVersionId);
            }
            if (method == "runs.activity")
            {
                var query = Read<ActivityQuery>(payload);
                return _state.Runs.Any(r => r.Id == query.RunId && _state.Groups.Any(g => g.Id == r.GroupId && g.IsTrashed))
                    ? new List<RunLogEntry>() : _store.ReadActivity(query);
            }
            if (method == "runs.detail")
            {
                var query = Read<RunDetailRequest>(payload);
                var group = _state.Groups.FirstOrDefault(g => g.Id == query.GroupId);
                if (group is null || group.IsTrashed) return null!;
                var run = _state.Runs.FirstOrDefault(r => r.Id == query.RunId && r.GroupId == query.GroupId);
                if (run is null) return null!;
                var projected = run with
                {
                    ApprovedPlan = "",
                    RevisionNote = "",
                    Goal = run.Goal[..Math.Min(run.Goal.Length, 2000)],
                    Limits = run.Limits with { },
                    Tasks = run.Tasks.Select(t => t with
                    {
                        Result = "",
                        Dependencies = t.Dependencies.ToList(),
                        ToolArtifactIds = t.ToolArtifactIds.ToList(),
                        Deliveries = t.Deliveries.ToList()
                    }).ToList()
                };
                var artifacts = _state.Artifacts.Where(a => a.RunId == run.Id).Select(a => a with { }).ToArray();
                return new RunDetailView(projected, artifacts);
            }
            if (method == "artifacts.resolve")
            {
                var req = Read<PathRequest>(payload);
                var artifact = _state.Artifacts.FirstOrDefault(a => a.Id == req.Id) ?? throw new DomainException("ArtifactMissing", "找不到产物。");
                Require(!_state.Runs.Any(r => r.Id == artifact.RunId && _state.Groups.Any(g => g.Id == r.GroupId && g.IsTrashed)),
                    "请先恢复群组再打开产物。", "GroupHidden");
                return _artifacts.Resolve(artifact);
            }
            if (method == "deliveries.resolve")
                return ResolveDelivery(Read<DeliveryPathRequest>(payload));
            if (method == "workspace.backup")
            {
                var path = Read<PathRequest>(payload).Destination;
                Require(!string.IsNullOrWhiteSpace(path), "请选择备份目标。");
                _store.Backup(path!);
                return true;
            }
            if (method == "groups.storage") return BuildGroupStorage(Read<PathRequest>(payload).Id);
            if (method == "groups.locations") return ReadGroupLocations(Read<PathRequest>(payload).Id, ct);
            if (method == "storage.clearData")
                return ClearWorkspaceHistory(Read<StorageClearRequest>(payload), commandId);
            if (_store.WasProcessed(commandId)) return true;
            GroupFileCleanup? purge = null;
            bool appendOnly = false;
            switch (method)
            {
                case "groups.save": SaveGroup(Read<GroupRequest>(payload)); break;
                case "groups.updateMember": UpdateMemberSeat(Read<MemberSeatUpdateRequest>(payload)); break;
                case "groups.coordinator":
                    var coordinator = Read<GroupCoordinatorRequest>(payload);
                    ConfigureCoordinator(RequireVisibleGroup(coordinator.GroupId), coordinator.Configuration);
                    break;
                case "groups.avatar": SaveGroupAvatar(Read<GroupAvatarRequest>(payload)); break;
                case "groups.archive": ArchiveGroup(Read<PathRequest>(payload).Id); break;
                case "groups.trash": TrashGroup(Read<PathRequest>(payload).Id); break;
                case "groups.restore": RestoreGroup(Read<PathRequest>(payload).Id); break;
                case "groups.purge": purge = PurgeGroup(Read<GroupPurgeRequest>(payload), ct); break;
                case "groups.deleteFile": DeleteGroupFile(Read<GroupFileDeleteRequest>(payload), ct); break;
                case "groups.retryCleanup": ProcessGroupFileCleanup(); break;
                case "agents.save": SaveAgent(Read<AgentDefinition>(payload)); break;
                case "agents.disable": DisableAgent(Read<PathRequest>(payload).Id); break;
                case "providers.save": stagedCredential = SaveProvider(Read<SaveProviderRequest>(payload)); break;
                case "settings.save": SaveSettings(Read<AppSettings>(payload)); break;
                case "messages.send": appendOnly = SendMessage(Read<SendMessageRequest>(payload), startRuns); break;
                case "runs.decide": Decide(Read<DecisionRequest>(payload), startRuns); break;
                case "runs.control": ControlRun(Read<RunRequest>(payload), startRuns); break;
                default: throw new DomainException("UnknownMethod", "当前版本不支持此操作。");
            }
            if (appendOnly)
                CommitAppend(commandId);
            else
                Commit(commandId, purge is null ? null : [purge]);
            if (stagedCredential?.RetiredOldRef is { } retired) RetireCredentialRef(retired);
            if (purge is not null)
            {
                ProcessGroupFileCleanup();
                _store.TryCompact();
            }
        }
        catch
        {
            if (stagedCredential?.StagedNewRef is { } uncommitted) TryDeleteCredential(uncommitted);
            _state = _store.Load();
            _pendingMessages.Clear(); _pendingLogs.Clear(); _pendingTraceCopies.Clear();
            throw;
        }
        finally { _gate.Release(); }
        await FlushCommittedTraceCopiesAsync(ct);
        foreach (var id in startRuns) StartLoop(id);
        return true;
    }

    private async Task<ConnectionTestResult> TestProviderAsync(ConnectionTestRequest request, CancellationToken ct)
    {
        ProviderConnection connection;
        IDisposable? credentialLease = null;
        await _gate.WaitAsync(ct);
        try
        {
            connection = WireJson.Clone(_state.Providers.FirstOrDefault(p => p.Id == request.ProviderId)
                ?? throw new DomainException("ProviderMissing", "请先保存模型连接。"));
            credentialLease = AcquireCredentialLease(connection.CredentialRef);
        }
        finally { _gate.Release(); }
        using (credentialLease)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            return await _models.TestAsync(connection, request.ModelId ?? connection.DefaultModel, request.Inference, timeout.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        Task[] active;
        lock (_loopLifecycle) active = [.. _backgroundTasks];
        try { await Task.WhenAll(active).WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        await _gate.WaitAsync();
        try
        {
            foreach (var run in _state.Runs.Where(r => r.Status is RunStatus.Running or RunStatus.Pausing or RunStatus.Stopping))
            {
                run.Status = RunStatus.Interrupted; run.StatusReason = "程序退出时仍有未结束任务，请核对后恢复。";
                foreach (var task in run.Tasks.Where(t => t.Status == WorkStatus.Running)) task.Status = WorkStatus.Interrupted;
            }
            Commit();
        }
        finally { _gate.Release(); }
        _lifetime.Dispose();
    }
}
