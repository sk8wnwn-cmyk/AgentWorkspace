using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed record PlanChoice(string? VersionId, int Option, string Body, string Label)
{
    public override string ToString() => Label;
}

public sealed record WorkflowReview(string RunId, string TaskId, int Generation, bool IsPlan, bool HasPlanner,
    bool HasCoordinator, PlanVersion[] Versions)
{
    public List<PlanChoice> Choices { get; } = [];
    public string[] ReviewFiles { get; set; } = [];
    public bool NeedsReadGrant { get; set; }
    public string Reviewer { get; set; } = "";
    public string? ReviewerId { get; set; }
    public int ReviewerConfig { get; set; }
    public string? ReviewFile { get; set; }
    public void AddOptions(string? id, string[] bodies)
    {
        for (int index = 0; index < bodies.Length; index++)
        {
            var body = bodies[index].Trim();
            if (body.Length == 0 || Choices.Any(c => c.Body == body)) continue;
            var heading = body.Split('\n')[0].Trim(' ', '#', '*', '\r');
            Choices.Add(new(id, index, body, $"方案 {Choices.Count + 1} · {heading[..Math.Min(40, heading.Length)]}"));
        }
    }

    public string Feedback { get; set; } = "";
    public int SelectedOption { get; set; }
    public string? SelectedVersionId { get; set; }
    public string[] Options { get; set; } = [];
}
public sealed record ChatInspection(ChatGroup Group, AgentDefinition? Member = null, WorkflowReview? Review = null, bool Files = false, string? RunId = null, string? TaskId = null);

public sealed partial class ShellViewModel
{
    [ObservableProperty] private ChatInspection? _inspection;
    private WorkflowReview? _reviewDraft;
    internal event Action<MessageItemViewModel>? MessageLocated;

    [RelayCommand]
    private void InspectRun(MessageItemViewModel? message)
    {
        if (SelectedGroup is not { } group || (message?.Message.RunId ?? ActiveRun?.Id) is not { } runId) return;
        Inspection = new(group, RunId: runId, TaskId: message?.Message.TaskId);
    }

    [RelayCommand]
    private void Search()
    {
        if (CurrentPage == HomePage)
        {
            HomePage.RequestSearch();
            return;
        }
        if (SelectedGroup is not { } group) return;
        CurrentPage = ChatPage;
        if (Inspection is { Member: null, Review: null, Files: false, RunId: null } current && current.Group.Id == group.Id)
            OnPropertyChanged(nameof(Inspection));
        else Inspection = new(group);
    }

    [RelayCommand]
    private void ViewDialogue(string? agentId)
    {
        if (SelectedGroup is { } group && State.Agents.FirstOrDefault(a => a.Id == agentId && a.IsApplicationAgent) is { } agent)
            Inspection = new(group, agent);
    }

    internal Task<List<ChatMessage>> ReadTranscriptAsync(ChatInspection request, string? before) =>
        _client.SendAsync<List<ChatMessage>>("dialogues.messages", new DialogueQuery(request.Group.Id, request.Member!.Id, before));

    internal string? ReadLiveTranscript(ChatInspection request) =>
        Messages.LastOrDefault(m => m.Activity is { Active: true } && m.Message.GroupId == request.Group.Id &&
            m.Message.SenderId == request.Member?.Id)?.LiveOutput;

    private bool IsCurrentReview(WorkflowReview review) => ActiveRun is { } run &&
        run.Id == review.RunId && run.DecisionTaskId == review.TaskId && run.Generation == review.Generation;

    internal Task<string[]> ReadPlanOptionsAsync(WorkflowReview review, string? versionId) =>
        _client.SendAsync<string[]>("runs.planOptions", new PlanVersionRequest(review.RunId, review.TaskId, review.Generation, versionId));

    internal Task<RunDetailView?> ReadRunDetailAsync(string groupId, string runId) =>
        _client.SendAsync<RunDetailView?>("runs.detail", new RunDetailRequest(groupId, runId));

    internal async Task SubmitReviewAsync(ChatInspection request, string action, int option, string feedback)
    {
        if (!ReferenceEquals(Inspection, request) || request.Review is not { } review || !IsCurrentReview(review)) return;
        var decision = new DecisionRequest(review.RunId, review.TaskId, review.Generation, action, option, feedback,
            action == "accept" ? review.SelectedVersionId : null, action == "review_file" ? review.ReviewFile : null,
            review.ReviewerId, review.ReviewerConfig);
        if (await ActAsync(() => _client.SendAsync<bool>("runs.decide", decision)) && ReferenceEquals(Inspection, request))
            Inspection = null;
    }

    internal Task<List<ChatMessage>> SearchGroupAsync(string groupId, string text, CancellationToken token) =>
        _client.SendAsync<List<ChatMessage>>("messages.list", new QueryRequest(groupId, Search: text)).WaitAsync(token);

    internal Task<List<ChatMessage>> SearchWorkspaceAsync(string text) =>
        _client.SendAsync<List<ChatMessage>>("messages.searchWorkspace", new QueryRequest(Search: text));

    internal async Task OpenWorkspaceMessageAsync(ChatMessage message)
    {
        var group = Groups.FirstOrDefault(g => g.Id == message.GroupId);
        if (group is null) { Notice = "这条消息所在的群已移出首页。"; return; }
        OpenGroup(group);
        await RefreshAsync();
        try
        {
            var row = await FindInFeedAsync(group.Id, message.Id, () => IsChatPage, CancellationToken.None);
            if (!IsChatPage || SelectedGroup?.Id != group.Id) return;
            if (row is null) Notice = "这条消息已无法定位。";
            else MessageLocated?.Invoke(row);
        }
        catch (Exception ex) { if (IsChatPage && SelectedGroup?.Id == group.Id) Notice = UserError(ex); }
    }

    internal Task<MessageItemViewModel?> FindInFeedAsync(ChatInspection request, string messageId, CancellationToken token) =>
        FindInFeedAsync(request.Group.Id, messageId, () => ReferenceEquals(request, Inspection), token);

    private async Task<MessageItemViewModel?> FindInFeedAsync(string groupId, string messageId, Func<bool> stillOpen, CancellationToken token)
    {
        while (stillOpen() && SelectedGroup?.Id == groupId)
        {
            token.ThrowIfCancellationRequested();
            if (_messageRows.GetValueOrDefault(messageId) is { } row) return row;
            if (!await PrependOlderAsync(groupId, token)) break;
        }
        return null;
    }

    private async Task<bool> PrependOlderAsync(string groupId, CancellationToken token = default)
    {
        if (Messages.FirstOrDefault()?.Id is not { } before) return false;
        var page = await _client.SendAsync<List<ChatMessage>>("messages.list", new QueryRequest(groupId, before)).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (SelectedGroup?.Id != groupId) return false;
        if (Messages.FirstOrDefault()?.Id != before) return true;
        for (int i = page.Count - 1; i >= 0; i--)
        {
            var row = new MessageItemViewModel(page[i], State);
            if (Messages.Count > 0 && row.AttachReply(Messages[0])) Messages.RemoveAt(0);
            Messages.Insert(0, row);
            IndexMessageRow(row, older: true);
        }
        HasOlderMessages = page.Count > 0;
        return HasOlderMessages;
    }
}
