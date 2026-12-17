using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using static AgentWorkspace.Worker.Bridges.DshAcpConnection;

namespace AgentWorkspace.Worker.Bridges;

internal sealed class DshAcpRuntime(string dataRoot) : IAgentRuntime, IExternalTurnRecovery
{
    private readonly ConcurrentDictionary<string, PendingApproval> _pending = new();
    private sealed record PendingApproval(DshToolApproval Prompt)
    {
        internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public RuntimeCapabilities Capabilities { get; } = new(true, true, true, "通过 DeepSeek Harness 官方 ACP 接收公开消息、工具事件与人工审批。",
        TracksExternalDispatch: true);

    internal async Task<bool> DecideApprovalAsync(DesktopApprovalDecision decision, CancellationToken ct)
    {
        if (!_pending.TryGetValue(decision.ExecutionId, out var entry) || entry.Prompt.Id != decision.ApprovalId)
            throw Error("这项 DSH 审批已变化，请重新查看当前请求。");
        if (decision.Approve && !entry.Prompt.CanApprove) throw Error("DSH 没有提供完整的操作详情，只可拒绝此请求。");
        if (!entry.Decision.TrySetResult(decision.Approve)) throw Error("这项 DSH 审批正在提交或已处理。");
        Serilog.Log.Information("DSH ACP approval choice received from Agent Workspace");
        await entry.Sent.Task.WaitAsync(ct);
        return true;
    }

    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var workspace = request.Agent.WorkspacePath;
        var journal = DispatchJournal(request, "dsh-acp-dispatch");
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        var prior = await ReadOriginalResultAsync(request, ct);
        if (prior is not null)
        {
            yield return new("text", prior); yield return new("done"); yield break;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(8));
        await using var connection = new DshAcpConnection(request.Agent);
        string sessionId;
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(limit.Token))
        {
            setup.CancelAfter(TimeSpan.FromSeconds(25));
            await connection.InitializeAsync(setup.Token);
            var existing = request.Agent.SessionId;
            var result = Guid.TryParseExact(existing, "D", out _)
                ? await connection.RequestAsync("session/resume", new { cwd = workspace, sessionId = existing, mcpServers = Array.Empty<object>() }, setup.Token)
                : await connection.RequestAsync("session/new", new { cwd = workspace, mcpServers = Array.Empty<object>() }, setup.Token);
            sessionId = Guid.TryParseExact(existing, "D", out _) ? existing : ReadString(result, "sessionId");
            if (!Guid.TryParseExact(sessionId, "D", out _)) throw Error("DSH 返回了无效的后台会话 ID。");
            if (request.Agent.Seat is { } seat)
            {
                if (seat.Model.Length > 0 || seat.ModelSource.Length > 0)
                {
                    var routeVal = JsonSerializer.Serialize(new[] { connection.Route.Provider, connection.Route.Model });
                    await connection.RequestAsync("session/set_config_option",
                        new { sessionId, configId = "model", value = routeVal }, setup.Token);
                }
                if (seat.ReasoningEffort.Length > 0)
                {
                    await connection.RequestAsync("session/set_config_option",
                        new { sessionId, configId = "reasoning_effort", value = seat.ReasoningEffort }, setup.Token);
                }
            }
        }
        if (request.Agent.SessionId != sessionId) yield return new("session", sessionId);
        await services.ReserveModelCall(limit.Token);
        if (services.MarkExternalDispatch is { } mark) await mark(limit.Token);
        limit.Token.ThrowIfCancellationRequested();
        string marker = $"[AW-{Guid.NewGuid():N}]";
        using (var file = new FileStream(journal, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.ASCII.GetBytes(marker));
            file.Flush(flushToDisk: true);
        }
        var context = JsonSerializer.Serialize(request.Context.Select(m => new { m.Role, m.Content }), WireJson.Options);
        var prompt = marker + " 群聊任务。请按以下 JSON 中的分工与任务执行，并保留交付或审查标记。 " + context;
        var turn = new AcpTurn(this, connection, request.ExecutionId, sessionId, services, limit);
        string answer;
        try { answer = await turn.RunAsync(prompt); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw Error("DSH 后台请求超时或被中止。继续时只查原会话结果。"); }
        if (string.IsNullOrWhiteSpace(answer)) throw Error("DSH 已结束后台请求，但没有可交付的文本。");
        if (await DshSessionReader.MeterAsync(workspace, sessionId, marker, ct) is { } usage) yield return usage;
        else if (!string.IsNullOrWhiteSpace(connection.Route.Model)) yield return new("usage", ModelId: connection.Route.Model);
        if (services.ReportProgress is null) yield return new("text", answer);
        yield return new("done");
    }

    private string DispatchJournal(ExecutionRequest request, string directory) =>
        Path.Combine(dataRoot, directory, $"{request.Task.Id}-{request.Task.Revision}-{request.InputRevision}.txt");

    public async Task<string?> ReadOriginalResultAsync(ExecutionRequest request, CancellationToken ct)
    {
        var journal = DispatchJournal(request, "dsh-acp-dispatch");
        var legacy = DispatchJournal(request, "dsh-dispatch");
        bool background = File.Exists(journal);
        if (!background && !File.Exists(legacy)) return null;
        string record = await File.ReadAllTextAsync(background ? journal : legacy, ct);
        const string prepared = "prepared ";
        bool transmissionUnknown = !background && record.StartsWith(prepared, StringComparison.Ordinal);
        var marker = transmissionUnknown ? record[prepared.Length..] : record;
        var session = background ? request.Task.EngineSessionId ?? request.Agent.SessionId : request.Agent.Seat!.DesktopSessionId;
        var oldTurn = await DshSessionReader.RecoverAsync(request.Task.ExecutionWorkspace ?? request.Agent.WorkspacePath, session, marker, ct);
        if (oldTurn.Text is not null) return oldTurn.Text;
        if (transmissionUnknown && !oldTurn.MarkerSeen) return null;
        if (oldTurn.Ended)
            throw new DomainException("ExternalTurnAborted",
                "DSH 原轮执行已中止（可能已取消工具审批或手动中断），未返回完整回复。请先确认工作目录内容；如需接着后续步骤完成，请点击「重跑本步」。");
        throw Error(background ? "这条任务已发给 DSH，原轮尚无完整结果。为避免重复执行，本轮没有重新发送。"
            : "这条任务已交给旧版 DSH 桌面会话，原轮尚未完整结束。后台接口不能接管旧请求的审批。");
    }

    private sealed class AcpTurn(DshAcpRuntime owner, DshAcpConnection connection, string executionId, string sessionId,
        ExecutionServices services, CancellationTokenSource limit)
    {
        private readonly List<Task> _approvals = [];
        private readonly ConcurrentDictionary<string, string> _toolInputs = new(StringComparer.Ordinal);
        private readonly StringBuilder _output = new();
        private readonly SemaphoreSlim _approvalGate = new(1, 1);

        internal async Task<string> RunAsync(string prompt)
        {
            try
            {
                var result = await connection.RequestAsync("session/prompt", new { sessionId, prompt = new[] { new { type = "text", text = prompt } } }, limit.Token, ReceiveAsync);
                if (ReadString(result, "stopReason") != "end_turn") throw Error("DSH 后台会话未正常完成。请查看群聊状态或模型连接。");
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try { await connection.RequestAsync("session/close", new { sessionId }, close.Token); }
                catch (Exception ex) when (ex is OperationCanceledException or DomainException or IOException) { }
                return _output.ToString();
            }
            catch { await connection.CancelAsync(sessionId); throw; }
            finally
            {
                limit.Cancel();
                try { await Task.WhenAll(_approvals); } catch (OperationCanceledException) { }
                _approvalGate.Dispose();
            }
        }

        private async Task ReceiveAsync(JsonElement frame)
        {
            string method = ReadString(frame, "method");
            var args = frame.GetProperty("params");
            if (method == "session/update" && ReadString(args, "sessionId") == sessionId)
            {
                var update = args.GetProperty("update");
                var kind = ReadString(update, "sessionUpdate");
                if (kind == "agent_message_chunk" && update.TryGetProperty("content", out var content) && ReadString(content, "type") == "text")
                {
                    var text = ReadString(content, "text");
                    _output.Append(text);
                    if (_output.Length > 64_000) throw Error("本次 DSH 输出过长，请拆分任务。");
                    await ReportAsync(new("text", text));
                }
                else if (kind == "agent_thought_chunk") await ReportAsync(new("thinking"));
                else if (kind is "tool_call" or "tool_call_update")
                {
                    var idOfTool = ReadString(update, "toolCallId");
                    if (Input(update) is { } input) _toolInputs[idOfTool] = input;
                    if (DshToolProgress.Read(update, idOfTool) is { } operation)
                        await ReportAsync(new("activity", Operation: operation));
                }
            }
            if (!frame.TryGetProperty("id", out var id)) return;
            if (method != "session/request_permission" || ReadString(args, "sessionId") != sessionId)
            {
                await connection.UnsupportedAsync(id, limit.Token);
                return;
            }
            _approvals.RemoveAll(t => t.IsCompletedSuccessfully);
            if (_approvals.Count >= 12) throw Error("DSH 同时发出过多工具审批，已中止本轮。");
            _approvals.Add(RespondToPermissionAsync(id.Clone(), args.Clone()));
        }

        private Task ReportAsync(AgentEvent item) => services.ReportProgress?.Invoke(item, limit.Token) ?? Task.CompletedTask;

        private async Task RespondToPermissionAsync(JsonElement id, JsonElement args)
        {
            await _approvalGate.WaitAsync(limit.Token);
            PendingApproval? entry = null;
            try
            {
                var tool = args.GetProperty("toolCall");
                var toolId = ReadString(tool, "toolCallId");
                string title = ReadString(tool, "title");
                string details = Input(tool) ?? _toolInputs.GetValueOrDefault(toolId) ?? "";
                string yes = FindOption(args, "allow_once"), no = FindOption(args, "reject_once");
                var notify = services.DesktopApprovalChanged ?? throw Error("当前工作区不能处理 DSH 工具审批。");
                entry = new(new(Guid.NewGuid().ToString("N"), "DSH 工具", Shorten(title, 500), Shorten(details, 8000),
                    title.Length <= 500 && details.Length is > 0 and <= 8000 && yes.Length > 0));
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                owner._pending[executionId] = entry;
                await notify(entry.Prompt, limit.Token);
                var operation = DshToolProgress.Read(tool, toolId);
                if (operation is not null)
                    await ReportAsync(new("activity", Operation: operation));
                bool allow = await entry.Decision.Task.WaitAsync(limit.Token);
                var option = allow ? yes : no;
                object outcome = option.Length == 0 ? new { outcome = "cancelled" } : new { outcome = "selected", optionId = option };
                await connection.ReplyAsync(id, new { outcome }, limit.Token);
                Serilog.Log.Information("DSH ACP approval choice written to the current request");
                entry.Sent.TrySetResult();
                if (toolId.Length is > 0 and <= 160 && services.ReportProgress is { } report)
                    await report(new("activity", Operation: new("dsh-approval:" + toolId, "工具审批", allow ? "允许一次" : "已拒绝",
                        operation?.Details ?? "")), CancellationToken.None);
            }
            catch
            {
                entry?.Sent.TrySetException(Error("DSH 没有收到这次审批决定。"));
                limit.Cancel();
                throw;
            }
            finally
            {
                try
                {
                    if (entry is not null)
                    {
                        owner._pending.TryRemove(executionId, out _);
                        if (!limit.IsCancellationRequested) limit.CancelAfter(TimeSpan.FromMinutes(8));
                        if (services.DesktopApprovalChanged is { } notify) await notify(null, CancellationToken.None);
                    }
                }
                finally { _approvalGate.Release(); }
            }
        }
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";
    private static string ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    private static string? Input(JsonElement tool) => tool.TryGetProperty("rawInput", out var raw) &&
        raw.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ? JsonSerializer.Serialize(raw, new JsonSerializerOptions { WriteIndented = true }) : null;
    private static string FindOption(JsonElement args, string kind)
    {
        var values = args.GetProperty("options").EnumerateArray().Where(option => ReadString(option, "kind") == kind)
            .Select(option => ReadString(option, "optionId")).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return values.Length == 1 ? values[0] : "";
    }
}
