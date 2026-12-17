using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}
public abstract class PageViewModel(ShellViewModel shell) : ObservableObject { public ShellViewModel Shell { get; } = shell; }
public sealed class GroupCreationPageViewModel(ShellViewModel shell) : PageViewModel(shell);
public sealed class GroupLibraryPageViewModel(ShellViewModel shell) : PageViewModel(shell);
public sealed class ChatPageViewModel(ShellViewModel shell) : PageViewModel(shell);
public sealed class LogsPageViewModel(ShellViewModel shell) : PageViewModel(shell);

public sealed partial class MessageItemViewModel : ObservableObject
{
    internal static string SearchSnippet(ChatMessage message, string term)
    {
        IEnumerable<string> parts = [message.Content];
        if (message.Activity is { } activity)
            parts = parts.Concat([activity.Status, activity.Error]).Concat(activity.Operations.SelectMany(op => new[] { op.Action, op.Details, op.Error }));
        var text = parts.FirstOrDefault(s => s.Contains(term, StringComparison.OrdinalIgnoreCase)) ?? message.Content;
        int start = Math.Max(0, text.IndexOf(term, StringComparison.OrdinalIgnoreCase) - 24);
        int length = Math.Min(160, text.Length - start);
        var excerpt = string.Join(' ', text.Substring(start, length).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (start > 0 ? "…" : "") + excerpt + (start + length < text.Length ? "…" : "");
    }

    public ChatMessage Message { get; private set; }
    public string Id => Message.Id;
    public string SenderName => Message.SenderName;
    public MessageModel? Model => Reply?.Snapshot ?? Snapshot;
    public string Receipt => MessageModel.Receipt(Reply?.Message.Usage ?? Message.Usage);
    private MessageModel? Snapshot { get; set; }
    public AgentIdentity Identity { get; }
    public string Time => Message.CreatedUtc.ToLocalTime().ToString("HH:mm");
    private readonly string? _engine;
    public string? LoginEngine => SeatEngines.HasLogin(_engine) && Activity is { Active: false } activity &&
        new[] { "登录", "未授权", "Authentication required", "Unauthorized", "401" }.Any(word =>
            activity.Error.Contains(word, StringComparison.OrdinalIgnoreCase)) ? _engine : null;
    public bool IsCodex => _engine == "codex";
    [ObservableProperty] private bool _showAccountQuota;
    public bool CanViewDialogue { get; }
    public bool IsUser => Message.Kind == MessageKind.User;
    public string Preview => Content.Length <= 140 ? Content : Content[..140] + "…";
    [ObservableProperty] private bool _isAnchorSelected;
    public bool IsSystem => Message.Kind == MessageKind.System;
    public bool IsExecution => Message.Kind == MessageKind.Execution;
    public bool HasArtifact => !string.IsNullOrEmpty(ArtifactId);
    public string? ArtifactId => Reply?.Message.ArtifactId ?? Message.ArtifactId;
    public MessageItemViewModel BodySource => Reply ?? this;
    public string MarkdownBody => IsExecution ? Reply?.Content ?? LiveOutput : Message.Kind == MessageKind.Agent ? Content : "";
    public bool HasBody => !IsExecution || MarkdownBody.Length > 0;
    public bool Streaming => IsExecution && Reply is null && Activity?.Active == true;

    // Only adjacent records may share a bubble. Preserve both IDs for search and quoting.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BodySource), nameof(MarkdownBody), nameof(HasBody),
        nameof(Model), nameof(Receipt), nameof(Streaming), nameof(HasArtifact), nameof(ArtifactId), nameof(ArtifactName))]
    private MessageItemViewModel? _reply;

    public bool ContainsId(string id) => Id == id || Reply?.Id == id;
    internal bool AttachReply(MessageItemViewModel answer)
    {
        if (!IsExecution || Reply != null || Activity is not { Active: false } ||
            answer.Message.Kind != MessageKind.Agent || Message.TaskId is null ||
            Message.TaskId != answer.Message.TaskId || Message.RunId != answer.Message.RunId ||
            Message.SenderId != answer.Message.SenderId || Message.GroupId != answer.Message.GroupId) return false;
        Reply = answer;
        return true;
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoginEngine), nameof(OperationHint), nameof(TimelineStatus), nameof(Streaming))] private ExecutionActivity? _activity;
    public string TimelineStatus => Activity is { Operations.Length: > 0 } activity
        ? $"{activity.Status} · {activity.Operations.Length} 项操作"
        : Activity?.Status ?? "";
    public string OperationHint => Activity is { Operations.Length: 0, Error.Length: 0 } activity
        ? activity.Active ? "等待席位报告操作" : "此席位未报告工具或文件操作"
        : "";
    [ObservableProperty] private bool _isActivityExpanded;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MarkdownBody), nameof(HasBody))] private string _liveOutput = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MarkdownBody))] private string _content;
    private readonly string _artifactName;
    public string ArtifactName => Reply?._artifactName ?? _artifactName;
    public MessageItemViewModel(ChatMessage message, WorkspaceState? state = null)
    {
        var agent = message.Kind is MessageKind.Agent or MessageKind.Execution ? state?.Agents.FirstOrDefault(a => a.Id == message.SenderId) : null;
        var stage = message.Activity?.Stage ?? (message.Kind == MessageKind.Agent && message.TaskId is not null
            ? state?.Runs.FirstOrDefault(r => r.Id == message.RunId)?.Tasks.FirstOrDefault(t => t.Id == message.TaskId)?.Stage
            : null);
        Identity = AgentIdentity.From(agent, message.Initial, message.Color, stage);
        _engine = agent?.Seat?.Engine;
        CanViewDialogue = agent?.IsApplicationAgent == true;
        _artifactName = message.ArtifactId is { } id ? state?.Artifacts.FirstOrDefault(a => a.Id == id)?.Name ?? "查看交付文件" : "查看交付文件";
        Message = message;
        Snapshot = MessageModel.From(message.ModelId);
        _content = message.Content;
        _activity = message.Activity;
    }

    internal void RefreshExecution(ChatMessage latest)
    {
        if (latest.Activity is not { } activity) return;
        if (latest.ModelId != Message.ModelId)
        {
            Snapshot = MessageModel.From(latest.ModelId);
            OnPropertyChanged(nameof(Model));
        }
        var changed = latest.Usage != Message.Usage;
        Message = latest;
        if (changed) OnPropertyChanged(nameof(Receipt));
        ApplyActivity(activity);
    }

    public void ApplyActivity(ExecutionActivity activity)
    {
        if (Activity is not { } previous || previous.Status != activity.Status || previous.Active != activity.Active ||
            previous.Error != activity.Error || !previous.Operations.SequenceEqual(activity.Operations))
            Activity = activity;
        if (!activity.Active) LiveOutput = "";
    }
}

public sealed class AgentMemberViewModel(AgentDefinition agent, WorkspaceState state, CollaborationRun? activeRun, bool isLast = false, string? coordinatorId = null)
{
    public AgentDefinition Agent { get; } = agent;
    public string Id => Agent.Id;
    public string Name => Agent.Name;
    public AgentIdentity Identity { get; } = AgentIdentity.From(agent, agent.Initial, agent.Color);
    public string Role => Identity.Role;
    public string? LoginEngine => SeatEngines.HasLogin(Agent.Seat?.Engine) ? Agent.Seat!.Engine : null;
    public bool IsCodex => Agent.Seat?.Engine == "codex";
    public bool IsCoordinator => Agent.Id == coordinatorId || Agent.Role == "主控";
    public bool IsLast { get; } = isLast;
    public bool HasNext => !IsLast;
    public string RuntimeLabel => Agent.Seat is { IsExternal: true } seat ? SeatEngines.DisplayName(seat.Engine) : Agent.Runtime switch { RuntimeKind.LocalProcess => "本地 Agent", RuntimeKind.Remote => "远程 Agent", _ => "内置 Agent" };
    public string MemberHint => $"{Role} · {Name} · {RuntimeLabel}";
    public string ModelLabel => Agent.Seat?.IsExternal == true
        ? (Agent.Seat.Model.Length == 0 ? "默认模型" : Agent.Seat.Model)
        : Agent.Runtime != RuntimeKind.BuiltIn && !Agent.ExternalCanSelectModel ? "由外部服务管理" : Agent.ModelId;
    public string EffortLabel => (Agent.Seat?.ReasoningEffort is { Length: > 0 } se ? se : Agent.ReasoningEffort) is { Length: > 0 } eff
        ? $"思考: {eff}" : "";
    public string PermissionLabel => Agent.Seat is { } seat
        ? SeatParameterCatalog.Permissions(seat.Engine, seat.IsExternal).FirstOrDefault(o => o.Value == seat.Permission)?.Label ?? seat.Permission
        : "应用内工具";
    public string ConnectionName => Agent.Seat?.IsExternal == true
        ? (Agent.Seat.ModelSource.Length == 0 ? "客户端默认" : Agent.Seat.ModelSource)
        : state.Providers.FirstOrDefault(p => p.Id == Agent.ProviderId)?.Name ?? "未配置";
    public bool IsCurrentlyRunning => activeRun is { Status: RunStatus.Running or RunStatus.Pausing } &&
        activeRun.Tasks.Any(t => t.AgentId == Agent.Id && t.Status == WorkStatus.Running);
    public bool CanEditParameters => !IsCurrentlyRunning;
    public string EditLockHint => IsCurrentlyRunning
        ? "该成员正在运行当前步骤，请等本步完成后再修改参数。"
        : activeRun is not null && !AgentWorkspace.Domain.Scheduling.RunRules.IsTerminal(activeRun.Status)
            ? "当前未轮到该席位运行（或本步已结束），可随时修改参数并立即生效。"
            : "可直接修改该席位的引擎、模型、思考强度与权限。";
    public string Status => !IsCurrentlyRunning ? "空闲" : activeRun!.DesktopApprovalSinceUtc is not null ? "等待工具审批" : "执行中";
    public string StatusDot => !IsCurrentlyRunning ? "#4DBA87" : activeRun!.DesktopApprovalSinceUtc is not null ? "#E19A25" : "#007AFF";
}

public sealed class TaskItemViewModel(WorkTask task, WorkspaceState state)
{
    public WorkTask Task { get; } = task;
    public string Title => Task.Title;
    public string ArtifactName => state.Artifacts.FirstOrDefault(a => a.Id == Task.ArtifactId)?.Name ?? "打开交付文件";
    public string AgentName => state.Agents.FirstOrDefault(a => a.Id == Task.AgentId)?.Name ?? "成员已移除";
    public string Status => Task.Status switch { WorkStatus.Succeeded => "已交付", WorkStatus.Running => "执行中", WorkStatus.Cancelled => "已取消", WorkStatus.Failed => "失败", WorkStatus.Interrupted => "已中断", WorkStatus.WaitingInput => "等待输入", _ => "待执行" };
    public string DotColor => Task.Status switch { WorkStatus.Succeeded => "#24814C", WorkStatus.Running => "#007AFF", WorkStatus.Failed => "#C23737", _ => "#8A93A1" };
    public bool HasArtifact => !string.IsNullOrEmpty(Task.ArtifactId);
    public string? ArtifactId => Task.ArtifactId;
}

public sealed class LogItemViewModel(RunLogEntry log)
{
    public string Time => log.CreatedUtc.ToLocalTime().ToString("HH:mm:ss");
    public string Category => log.Category;
    public string Summary => log.Summary;
    public string Level => log.Level;
    public string? RunId => log.RunId;
}

public static class Labels
{
    public static string? StageName(DialogueStage? stage) => stage switch
    {
        DialogueStage.Plan => "计划", DialogueStage.Execute => "执行", DialogueStage.Review => "审查", _ => null
    };

    public static string Status(RunStatus? status) => status switch
    {
        RunStatus.Running => "执行中", RunStatus.Pausing => "正在暂停", RunStatus.Paused => "已暂停",
        RunStatus.Stopping => "正在停止", RunStatus.Stopped => "已停止", RunStatus.Completed => "已完成",
        RunStatus.Interrupted => "已中断", RunStatus.WaitingInput => "等待输入", RunStatus.Failed => "失败", _ => "准备就绪"
    };
}
