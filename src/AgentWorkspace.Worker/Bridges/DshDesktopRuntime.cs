using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Worker.Bridges;

internal sealed class DshDesktopRuntime(string dataRoot) : IAgentRuntime
{
    private const string DispatchMutexName = @"Local\AgentWorkspace.DshDesktop.Dispatch";

    private readonly ConcurrentDictionary<string, PendingApproval> _pending = new();

    private sealed record PendingApproval(string Workspace, string SessionId, string Marker, DshToolApproval Approval,
        CancellationToken Lifetime)
    {
        public int Sending;
    }

    public Task<bool> DecideApprovalAsync(DesktopApprovalDecision decision, CancellationToken ct) => Task.Run(() =>
    {
        if (!_pending.TryGetValue(decision.ExecutionId, out var entry) || decision.ApprovalId != entry.Approval.Id)
            throw new DomainException("DshApproval", "这项 DSH 审批已变化，请重新查看当前请求。");
        if (decision.Approve && !entry.Approval.CanApprove)
            throw new DomainException("DshApproval", "DSH 没有提供完整操作详情，请在原会话核对。");
        if (Interlocked.CompareExchange(ref entry.Sending, 1, 0) != 0)
            throw new DomainException("DshApproval", "这项审批已发送，正在等待 DSH 确认。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Lifetime);
        var clicked = false;
        void VerifyPending()
        {
            linked.Token.ThrowIfCancellationRequested();
            if (!_pending.TryGetValue(decision.ExecutionId, out var current) || !ReferenceEquals(entry, current))
                throw new DomainException("DshApproval", "DSH 已处理这项审批。");
            var native = DshSessionReader.StatusAsync(entry.Workspace, entry.SessionId, entry.Marker, linked.Token).GetAwaiter().GetResult();
            if (native.Approvals.Count != 1 || native.Approvals[0] != entry.Approval)
                throw new DomainException("DshApproval", "DSH 原审批已经变化。");
        }
        try
        {
            VerifyPending();
            var session = ResolveSession(entry.Workspace, entry.SessionId, linked.Token, allowBusy: true);
            DshDesktopWindow.DecideApproval(session, entry.Approval, decision.Approve, VerifyPending, () => clicked = true, linked.Token);
            return true;
        }
        finally { if (!clicked) Volatile.Write(ref entry.Sending, 0); }
    }, ct);

    public Task<List<DshDesktopModelOption>> ListModelsAsync(DshDesktopModelQuery query, CancellationToken ct) => Task.Run(() =>
    {
        using var mutex = new Mutex(false, DispatchMutexName);
        try
        {
            if (!mutex.WaitOne(0)) throw new DomainException("DshBusy", "DSH 正在执行任务，结束后可以刷新模型列表。");
        }
        catch (AbandonedMutexException) { /* this thread now owns the mutex */ }
        try
        {
            var session = query.SessionId.Length == 0 ? null : ResolveSession(query.Workspace, query.SessionId, ct);
            return DshDesktopWindow.ListModels(session, ct);
        }
        finally { mutex.ReleaseMutex(); }
    }, ct);

    private static DshSessionOption ResolveSession(string workspace, string id, CancellationToken ct, bool allowBusy = false)
    {
        var options = DshSessionReader.WorkspaceAsync(workspace, ct).GetAwaiter().GetResult().Sessions;
        var session = options.SingleOrDefault(o => o.Id == id)
            ?? throw new DomainException("DshSession", "绑定的 DSH 会话已移动或归档，请重新选择。");
        if (options.Count(o => o.Title == session.Title) != 1 || (session.Busy && !allowBusy))
            throw new DomainException("DshSession", "会话名称重复或仍在运行，请在 DSH 中核对。");
        return session;
    }

    public RuntimeCapabilities Capabilities { get; } = new(false, true, false, "前台投递到绑定的 DSH 会话，按会话 ID 回收公开回复。");

    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        (string Text, string Marker) result;
        try { result = await Task.Run(() => RunSerialized(request, services, timeout), timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new DomainException("DshWait", "等候 DSH 会话超时。请核对原会话，再点继续收取原回复。"); }
        if (await DshSessionReader.MeterAsync(request.Agent.WorkspacePath, request.Agent.Seat!.DesktopSessionId,
            result.Marker, ct) is { } usage) yield return usage;
        yield return new("text", result.Text);
        yield return new("done");
    }

    private (string, string) RunSerialized(ExecutionRequest request, ExecutionServices services, CancellationTokenSource timeout)
    {
        var ct = timeout.Token;
        using var mutex = new Mutex(false, DispatchMutexName);
        try { while (!mutex.WaitOne(200)) ct.ThrowIfCancellationRequested(); }
        catch (AbandonedMutexException) { /* ownership transfers after a crashed Worker */ }
        try
        {
            ct.ThrowIfCancellationRequested();
            var seat = request.Agent.Seat!;
            var sessionId = seat.DesktopSessionId;
            var directory = Path.Combine(dataRoot, "dsh-dispatch");
            Directory.CreateDirectory(directory);
            var journal = Path.Combine(directory, $"{request.Task.Id}-{request.Task.Revision}-{request.InputRevision}.txt");
            var exists = File.Exists(journal);
            var record = exists ? File.ReadAllText(journal) : "";
            var prepared = record.StartsWith("prepared ", StringComparison.Ordinal);
            var marker = exists ? (prepared ? record["prepared ".Length..] : record) : $"[AW-{Guid.NewGuid():N}]";
            if (!System.Text.RegularExpressions.Regex.IsMatch(marker, @"^\[AW-[0-9a-f]{32}\]$") || (exists && sessionId.Length == 0))
                throw new DomainException("DshJournal", "投递记录不完整，已停止重复发送。");

            var workspace = request.Agent.WorkspacePath;
            var submitted = exists && (!prepared ||
                DshSessionReader.StatusAsync(workspace, sessionId, marker, ct).GetAwaiter().GetResult().MarkerSeen);
            if (!submitted)
            {
                var session = sessionId.Length == 0 ? null : ResolveSession(workspace, sessionId, ct);
                if (session is not null && !seat.DesktopSessionManaged && session.Permission != seat.Permission)
                    throw new DomainException("DshSession", "DSH 访问权限与群内配置不符，请核对后继续。");
                var context = JsonSerializer.Serialize(request.Context.Select(m => new { m.Role, m.Content }), WireJson.Options);
                var prompt = marker + " 群聊任务。请按以下 JSON 中的分工与任务执行，保留要求的交付或审查标记。 " + context;
                DshDesktopWindow.Deliver(workspace, session, seat, prompt, id =>
                {
                    var bind = services.BindDesktopSession ?? throw new InvalidOperationException("Desktop session binding callback missing.");
                    bind(id, ct).GetAwaiter().GetResult();
                    sessionId = id;
                }, () =>
                {
                    if (!exists) SaveJournal(journal, "prepared " + marker);
                }, () =>
                {
                    services.ReserveModelCall(ct).GetAwaiter().GetResult();
                    SaveJournal(journal, marker);
                }, ct);
            }

            async Task OnApproval(DshToolApproval? approval)
            {
                if (approval is not null)
                {
                    timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    _pending[request.ExecutionId] = new(workspace, sessionId, marker, approval, ct);
                }
                else
                {
                    _pending.TryRemove(request.ExecutionId, out _);
                    timeout.CancelAfter(TimeSpan.FromMinutes(8));
                }
                if (services.DesktopApprovalChanged is { } notify) await notify(approval, ct);
            }
            try
            {
                return (DshSessionReader.ObserveAsync(workspace, sessionId, marker, OnApproval, ct).GetAwaiter().GetResult(), marker);
            }
            finally
            {
                if (_pending.TryRemove(request.ExecutionId, out _) && services.DesktopApprovalChanged is { } notify)
                    notify(null, CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void SaveJournal(string path, string value)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(System.Text.Encoding.ASCII.GetBytes(value));
                file.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
