using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;
using CommunityToolkit.Mvvm.Input;
using System.Windows.Threading;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ShellViewModel
{
    private readonly Dictionary<string, ChatDraft> _drafts;
    private readonly ChatDraftStore _draftStore;
    private readonly DispatcherTimer _draftTimer;
    private bool _draftsChanged;
    private bool _restoringDraft;
    private ChatDraft? _pendingDraft;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        if (!CanSend() || SelectedGroup is not { } group) return;
        if (ShowCoordinatorSetup) { await ConfigureCoordinatorAsync(); return; }

        var quote = QuotedMessage;
        var request = new SendMessageRequest(group.Id, Draft, SendMode, quote?.Id, ResolveMentions(group, Draft));
        // Keep the pending copy recoverable on disk, but hide it even when switching groups.
        var pending = new ChatDraft(request.Content, IsDiscussion);
        _drafts[group.Id] = _pendingDraft = pending;
        Draft = "";
        QuotedMessage = null;

        bool accepted = false;
        try
        {
            await ActAsync(async () =>
            {
                accepted = await _client.SendAsync<bool>("messages.send", request);
                if (!accepted) throw new DomainException("SendRejected", "消息未发送，请检查后重试。");
                // A second draft may contain exactly the same text. Only retire this submission.
                if (ReferenceEquals(_drafts.GetValueOrDefault(group.Id), pending))
                {
                    _drafts.Remove(group.Id);
                    _draftsChanged = true;
                    SaveDrafts();
                }
            });
        }
        finally
        {
            _pendingDraft = null;
            if (!accepted && !_disposed && _displayedGroupId == group.Id &&
                ReferenceEquals(_drafts.GetValueOrDefault(group.Id), pending))
            {
                RestoreDraft(group);
                QuotedMessage ??= quote;
            }
        }
    }

    public string ComposerRoute
    {
        get
        {
            if (!IsConnected) return "后台连接已断开 · 草稿仍可编辑";
            if (SelectedGroup is not { } group) return "";
            if (IsDiscussion) return "发送后仅保存为群内留言，不会启动协作。";
            if (IsAcknowledgementOnly(group, Draft)) return "这条简短确认会保存为留言，不会启动协作。";
            if (NeedsCoordinatorSetup) return "配置主控席后即可发起协作，草稿会保留。";
            if (ActiveRun is { } run && !RunRules.IsTerminal(run.Status))
            {
                if (CoordinatorClarification) return "回复会交给主控席，由主控继续梳理目标。";
                if (IsWaitingForManualStart) return "此补充会计入待开始任务，仍由你手动开始。";
                if (WorkflowMonitor.RequiresOriginalResult(run)) return "请先核对原执行结果。群内留言仍可发送。";
                if (HasDecision) return "请在上方处理计划或审查意见。群内留言仍可发送。";
                return RunRules.CanSupplementGoal(group, run)
                    ? "补充会更新本轮目标，并按新目标继续协作。"
                    : "本轮协作已经开始。这时可切换为「仅留言」。";
            }

            var members = ResolveMembers(group).Where(a => a.Id != group.CoordinatorId);
            if (group.CoordinatorId is null && !group.DialogueWorkflow)
            {
                var mentions = ResolveMentions(group, Draft);
                if (mentions.Count > 0) members = members.Where(a => mentions.Contains(a.Id));
            }
            var first = group.CoordinatorId is not null
                ? ResolveMembers(group).FirstOrDefault(a => a.Id == group.CoordinatorId)
                : (group.DialogueWorkflow ? members.OrderBy(a => a.Seat?.Stage) : members).FirstOrDefault();
            if (first is null) return "请先在群组设置中添加可用席位。";
            return group.AutoCollaborate
                ? $"发送后 · {first.Name}先接手"
                : $"发送后等你点「开始任务」· {first.Name}先接手";
        }
    }

    private IEnumerable<AgentDefinition> ResolveMembers(ChatGroup group) => group.MemberIds
        .Select(id => State.Agents.FirstOrDefault(a => a.Enabled && a.Id == id))
        .OfType<AgentDefinition>();

    private List<string> ResolveMentions(ChatGroup group, string content) => ResolveMembers(group)
        .Where(member => content.Contains("@" + member.Name, StringComparison.Ordinal))
        .Select(member => member.Id).ToList();

    private bool IsAcknowledgementOnly(ChatGroup group, string content) =>
        !CoordinatorClarification && RunRules.IsAcknowledgement(content) && ResolveMentions(group, content).Count == 0;

    partial void OnDraftChanged(string value)
    {
        OnPropertyChanged(nameof(ComposerRoute));
        OnPropertyChanged(nameof(ShowCoordinatorSetup));
        CaptureDraft();
    }

    private void CaptureDraft()
    {
        if (_restoringDraft || _displayedGroupId is not { } id) return;
        var previous = _drafts.GetValueOrDefault(id);
        bool pending = previous is not null && ReferenceEquals(previous, _pendingDraft);
        if (string.IsNullOrWhiteSpace(Draft))
        {
            if (pending) return;
            if (_drafts.Remove(id)) ScheduleDraftSave();
            return;
        }
        var draft = new ChatDraft(Draft, IsDiscussion);
        if (!pending && previous == draft) return;
        _drafts[id] = draft;
        ScheduleDraftSave();
    }

    private void RestoreDraft(ChatGroup? group)
    {
        _restoringDraft = true;
        try
        {
            _displayedGroupId = group?.Id;
            var draft = group is null ? null : _drafts.GetValueOrDefault(group.Id);
            if (ReferenceEquals(draft, _pendingDraft)) draft = null;
            Draft = draft?.Text ?? "";
            SendMode = draft?.Discussion == true ? InputMode.Discussion :
                ActiveRun is { } run && !RunRules.IsTerminal(run.Status) ? InputMode.Supplement : InputMode.NewTask;
        }
        finally { _restoringDraft = false; }
    }

    private void ScheduleDraftSave()
    {
        _draftsChanged = true;
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void SaveDrafts()
    {
        _draftTimer.Stop();
        if (!_draftsChanged) return;
        if (_draftStore.TrySave(_drafts)) _draftsChanged = false;
        else if (!_disposed) Notice = "本机草稿暂时无法保存，当前文本仍保留在窗口。";
    }

    private void PruneDrafts()
    {
        var groupIds = State.Groups.Select(group => group.Id).ToHashSet();
        var removed = _drafts.Keys.Where(id => !groupIds.Contains(id)).ToArray();
        if (removed.Length == 0) return;
        foreach (var id in removed) _drafts.Remove(id);
        _draftsChanged = true;
        SaveDrafts();
    }
}
