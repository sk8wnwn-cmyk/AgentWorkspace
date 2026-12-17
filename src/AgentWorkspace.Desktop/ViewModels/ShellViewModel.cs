using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly IWorkspaceClient _client;
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _monitorTimer;
    private readonly DispatcherTimer _streamTimer;
    private readonly DispatcherTimer _noticeTimer;
    private bool _readingPreview;
    private bool _refreshing;
    private bool _disposed;
    public bool IsRefreshing => _refreshing;
    private string? _displayedGroupId;
    private string? _lastActiveRunId;
    public WorkspaceState State { get; private set; } = new();
    public string DataRoot { get; }
    public ObservableCollection<ChatGroup> Groups { get; } = [];
    public ObservableCollection<AgentDefinition> Agents { get; } = [];
    public ObservableCollection<ProviderConnection> Providers { get; } = [];
    public ObservableCollection<MessageItemViewModel> Messages { get; } = [];
    // Index only the currently displayed group. An execution and its answer can share one row.
    private readonly Dictionary<string, MessageItemViewModel> _messageRows = new(StringComparer.Ordinal);
    private MessageItemViewModel? _quotaRow;

    private void IndexMessageRow(MessageItemViewModel row, bool older = false)
    {
        _messageRows[row.Id] = row;
        if (row.Reply is { } reply) _messageRows[reply.Id] = row;
        if (!row.IsCodex || row.Reply is null && row.Message.Kind != MessageKind.Agent) return;
        if (older && _quotaRow != null && row.Reply != _quotaRow) return;
        if (_quotaRow != null) _quotaRow.ShowAccountQuota = false;
        _quotaRow = row;
        row.ShowAccountQuota = true;
        if (!older) _ = ExternalAgents.UpdateQuotaAsync();
    }
    public ObservableCollection<AgentMemberViewModel> Members { get; } = [];
    public ObservableCollection<AgentMemberViewModel> AvatarStackMembers { get; } = [];
    public ObservableCollection<TaskItemViewModel> CurrentTasks { get; } = [];
    public ObservableCollection<LogItemViewModel> Logs { get; } = [];
    public IReadOnlyList<Choice<InputMode>> InputModes { get; } = [new(InputMode.NewTask, "新建任务"), new(InputMode.Supplement, "补充当前任务"), new(InputMode.Discussion, "仅讨论")];
    public HomePageViewModel HomePage { get; }
    public GroupCreationPageViewModel CreationPage { get; }
    private PageViewModel? _beforeCreation;
    public GroupLibraryPageViewModel GroupLibraryPage { get; }
    public ChatPageViewModel ChatPage { get; }
    public AgentsPageViewModel AgentsPage { get; }
    public ProvidersPageViewModel ProvidersPage { get; }
    public TasksPageViewModel TasksPage { get; }
    public SettingsPageViewModel SettingsPage { get; }
    public ExternalAgentCatalogViewModel ExternalAgents { get; }
    public LogsPageViewModel LogsPage { get; }
    [ObservableProperty] private PageViewModel _currentPage;
    [ObservableProperty] private ChatGroup? _selectedGroup;
    [ObservableProperty] private AgentMemberViewModel? _selectedMember;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))] private string _draft = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApproveToolCommand), nameof(RejectToolCommand), nameof(SaveMemberParametersCommand))] private bool _isBusy;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private string _connectionText = "正在连接本机后台…";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Monitor), nameof(ComposerRoute))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApproveToolCommand), nameof(RejectToolCommand), nameof(SaveMemberParametersCommand))] private bool _isConnected = true;
    [ObservableProperty] private bool _hasOlderMessages;
    [ObservableProperty] private InputMode _sendMode;
    [ObservableProperty] private MessageItemViewModel? _quotedMessage;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDeliveryFiles), nameof(DeliveryFilePreview), nameof(DeliveryFilesLabel), nameof(DeliveryCompactLabel), nameof(DeliveryFilesSummary))]
    private IReadOnlyList<RunDeliveryFile> _deliveryFiles = [];

    public CollaborationRun? ActiveRun => State.Runs.LastOrDefault(r => r.Id == SelectedGroup?.ActiveRunId);
    private const int DeliveryPreviewCount = 2;
    public bool HasDeliveryFiles => DeliveryFiles.Count > 0;
    public IEnumerable<RunDeliveryFile> DeliveryFilePreview => DeliveryFiles.Take(DeliveryPreviewCount);
    public string DeliveryFilesLabel => $"交付文件 · {DeliveryFiles.Count}";
    public string DeliveryCompactLabel => $"交付 {DeliveryFiles.Count}";
    public string DeliveryFilesSummary => DeliveryFiles.Count == 0
        ? "暂无交付文件"
        : $"本轮交付文件（{DeliveryFiles.Count}）\n" +
          string.Join("\n", DeliveryFiles.Take(6).Select(f => $"· {f.Name}")) +
          (DeliveryFiles.Count > 6 ? $"\n…等共 {DeliveryFiles.Count} 个文件" : "") +
          "\n点击查看并打开全部交付";

    private void RefreshDeliveryFiles()
    {
        var files = RunDeliveryFile.From(ActiveRun, State);
        if (!DeliveryFiles.SequenceEqual(files)) DeliveryFiles = files;
    }
    public ChatActivity Activity { get; } = new();
    public int RoundNumber { get; private set; }
    public bool HasRound => RoundNumber > 0;
    public string RoundLabel => RoundNumber > 0 ? $"第 {RoundNumber} 轮" : "尚未开始";
    public WorkflowMonitor Monitor => WorkflowMonitor.From(ActiveRun, IsConnected, _desktopApproval);
    // A chat reflects its own group. Other pages reflect any active, visible group.
    internal bool ShowExecutionLight => IsChatPage ? Monitor.Signal == WorkflowSignal.Running :
        IsConnected && State.Runs.Any(run => run.Status == RunStatus.Running &&
            Groups.Any(group => group.ActiveRunId == run.Id) &&
            WorkflowMonitor.From(run, IsConnected, _desktopApproval).Signal == WorkflowSignal.Running);

    public string RunResponsibility => WorkflowMonitor.Responsibility(ActiveRun, State, _desktopApproval);
    public bool IsWaitingForManualStart => RunRules.IsWaitingForManualStart(ActiveRun);
    public string ResumeLabel => IsWaitingForManualStart ? "开始任务" :
        WorkflowMonitor.RequiresOriginalResult(ActiveRun) ? "核对原执行" : "继续";
    public string DecisionSummary => ActiveRun is { } run && run.Tasks.FirstOrDefault(t => t.Id == run.DecisionTaskId) is { } task
        ? task.Stage == DialogueStage.Plan ? "等待你确认方案" : "等待你处理审查意见"
        : "";
    private void UpdateRound(int number)
    {
        RoundNumber = number;
        OnPropertyChanged(nameof(HasRound));
        OnPropertyChanged(nameof(RoundLabel));
    }
    public string GroupName => SelectedGroup?.Name ?? "工作空间";
    public bool ShowRunReason => !IsWaitingForManualStart &&
        ActiveRun is { Status: RunStatus.Failed or RunStatus.Interrupted or RunStatus.Pausing or RunStatus.Paused };
    public string ActivityLabel => CanPause ? RunActivityText : "协作步骤";
    public bool HasRun => ActiveRun is not null;
    public bool ShowWelcome => SelectedGroup is not null && !HasRun && Messages.All(m => m.IsSystem) && !HasOlderMessages;
    public string MemberButton => $"成员  {Members.Count}";
    public string ExtraMemberCount => Members.Count > 4 ? $"+{Members.Count - 4}" : "";
    public bool IsDiscussion { get => SendMode == InputMode.Discussion; set { if (value) SendMode = InputMode.Discussion; } }
    public bool IsTaskMode { get => !IsDiscussion; set { if (value) SendMode = CanStop ? InputMode.Supplement : InputMode.NewTask; } }
    public string TaskModeLabel => CanStop ? "追加要求" : "派发任务";
    public string DiscussionModeLabel => "自由讨论";
    public string SendLabel => SendMode switch
    {
        InputMode.Discussion => "发送消息",
        InputMode.Supplement => "提交追加",
        _ when SelectedGroup?.AutoCollaborate == false => "提交任务",
        _ => "发起任务"
    };
    public string ComposerHint => SendMode switch
    {
        InputMode.Discussion => "在群内自由讨论或记录想法… (Shift+Enter 换行)",
        InputMode.Supplement when CoordinatorClarification => "回复主控席的问题… (Shift+Enter 换行)",
        InputMode.Supplement => "追加本轮任务的要求… (Shift+Enter 换行)",
        _ when SelectedGroup?.AutoCollaborate == false => "写下目标，提交后由你开始任务…",
        _ => "写下希望交付的结果… (Shift+Enter 换行)"
    };
    partial void OnSendModeChanged(InputMode value)
    {
        OnPropertyChanged(nameof(SendLabel)); OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ComposerRoute));
        OnPropertyChanged(nameof(ShowCoordinatorSetup));
        OnPropertyChanged(nameof(IsDiscussion)); OnPropertyChanged(nameof(IsTaskMode));
        CaptureDraft();
    }
    [RelayCommand] private void OpenRun(string? id)
    {
        if (TasksPage.Runs.FirstOrDefault(r => r.Id == id) is not { } run) return;
        TasksPage.SelectedRun = run;
        CurrentPage = TasksPage;
    }
    public string GroupSubtitle => $"{Members.Count} 位 AI 成员 · 本机协作";
    public string RunStatusText => Labels.Status(ActiveRun?.Status);
    public string RunTitle => ActiveRun?.Goal.Split('\n')[0] ?? "发送一个目标，开始协作";
    public string RunReason => _desktopApproval is not null && !ShowRunReason
        ? $"{_desktopApproval.AgentName}正在等待工具审批。"
        : ActiveRun?.StatusReason ?? "消息保存在本机，只有明确工作项会触发执行。";
    public string ProgressText => ActiveRun is { } run ? $"{run.Tasks.Count(t => t.Status == WorkStatus.Succeeded)} / {run.Tasks.Count}" : "0 / 0";
    public double RunProgress => ActiveRun is { Tasks.Count: > 0 } run ? 100.0 * run.Tasks.Count(t => t.Status == WorkStatus.Succeeded) / run.Tasks.Count : 0;

    public double BudgetRatio
    {
        get
        {
            if (ActiveRun is not { } run) return 0;
            double reqRatio = run.Limits.MaxModelRequests > 0 ? (double)run.ModelRequestCount / run.Limits.MaxModelRequests : 0;
            double execRatio = run.Limits.MaxExecutions > 0 ? (double)run.ExecutionCount / run.Limits.MaxExecutions : 0;
            double toolRatio = run.Limits.MaxToolCalls > 0 ? (double)run.ToolCallCount / run.Limits.MaxToolCalls : 0;
            double timeRatio = run.Limits.MaxMinutes > 0 && !RunRules.IsWaitingBeforeFirstExecution(run)
                ? RunRules.ElapsedDuration(run, DateTimeOffset.UtcNow).TotalMinutes / run.Limits.MaxMinutes
                : 0;
            return Math.Clamp(Math.Max(Math.Max(reqRatio, execRatio), Math.Max(toolRatio, timeRatio)), 0, 1);
        }
    }
    public double BudgetFillWidth => Math.Round(32.0 * BudgetRatio, 1);
    public bool IsBudgetTight => BudgetRatio >= 0.75;
    public string BudgetPillText => ActiveRun is { } run ? $"请求 {run.ModelRequestCount}/{run.Limits.MaxModelRequests}" : "";
    public string BudgetRequestsText => ActiveRun is { } run ? $"{run.ModelRequestCount} / {run.Limits.MaxModelRequests}" : "0 / 0";
    public string BudgetExecutionsText => ActiveRun is { } run ? $"{run.ExecutionCount} / {run.Limits.MaxExecutions}" : "0 / 0";
    public string BudgetToolsText => ActiveRun is { } run ? $"{run.ToolCallCount} / {run.Limits.MaxToolCalls}" : "0 / 0";
    public string BudgetTimeText
    {
        get
        {
            if (ActiveRun is not { } run) return "0 / 0 分钟";
            if (RunRules.IsWaitingBeforeFirstExecution(run)) return $"待开始 · 上限 {run.Limits.MaxMinutes} 分钟";
            var now = run.EndedUtc ?? DateTimeOffset.UtcNow;
            var mins = Math.Max(0, RunRules.ElapsedDuration(run, now).TotalMinutes);
            return $"{mins:0.#} / {run.Limits.MaxMinutes} 分钟";
        }
    }
    public bool HasTokenUsage => ActiveRun?.UsageKnown == true;
    public string BudgetTokensText => ActiveRun is { UsageKnown: true } run
        ? $"输入 {run.InputTokens:N0} · 输出 {run.OutputTokens:N0}"
        : "";
    public bool HasSharedFolder => SelectedGroup is { DialogueWorkflow: true, Workspace.Length: > 0 };
    [RelayCommand] private void OpenSharedFolder()
    {
        if (SelectedGroup is { DialogueWorkflow: true } g && System.IO.Directory.Exists(g.Workspace))
            Process.Start(new ProcessStartInfo(g.Workspace) { UseShellExecute = true });
        else Notice = "共享目录已移动或不可用。";
    }
    private DesktopApprovalPrompt? _desktopApproval;
    public DesktopApprovalPresentation? ToolApproval { get; private set; }
    public bool CoordinatorClarification => ActiveRun is { Status: RunStatus.WaitingInput } run &&
        run.Tasks.Any(t => t.Id == run.DecisionTaskId && t.Coordination == CoordinatorStep.Intake);
    public bool ShowCoordinatorSetup => !IsDiscussion && NeedsCoordinatorSetup &&
        SelectedGroup is { } group && !IsAcknowledgementOnly(group, Draft);
    private bool NeedsCoordinatorSetup => SelectedGroup is { CoordinatorId: null } current &&
        (ActiveRun is null || RunRules.IsTerminal(ActiveRun.Status)) &&
        State.Agents.Any(a => a.Enabled && current.MemberIds.Contains(a.Id) &&
            (a.Seat?.IsExternal == true || a.Runtime != RuntimeKind.BuiltIn ||
                State.Providers.Any(p => p.Id == a.ProviderId && p.Kind != ProviderKind.Demo)));
    public bool HasDecision => ActiveRun is { Status: RunStatus.WaitingInput, DecisionTaskId: not null } && !CoordinatorClarification;
    public bool HasTraceArtifact => !string.IsNullOrEmpty(ActiveRun?.TraceArtifactId);
    public string TraceCopyWarning => ActiveRun?.TraceCopyError ?? "";
    public bool HasTraceCopyWarning => !string.IsNullOrWhiteSpace(ActiveRun?.TraceCopyError);
    [RelayCommand] private async Task RewriteTraceCopyAsync()
    {
        if (ActiveRun is not { } run) return;
        await ActAsync(() => _client.SendAsync<bool>("runs.copyTrace", new TraceCopyRequest(run.Id)), "项目流程日志副本已同步。");
    }
    public string DecisionLabel => ActiveRun?.Tasks.FirstOrDefault(t => t.Id == ActiveRun.DecisionTaskId)?.Stage == DialogueStage.Plan ? "选择或修改方案" : "处理审查意见";
    public bool CanPause => IsConnected && ActiveRun?.Status == RunStatus.Running;
    public bool CanResume => IsConnected && ActiveRun is { } run && run.DecisionTaskId is null && !RunRules.IsTerminal(run.Status) && run.Status is not (RunStatus.Running or RunStatus.Pausing);
    public bool CanRetryInterrupted => IsConnected && ActiveRun is { Status: RunStatus.Interrupted, DecisionTaskId: null } run && WorkflowMonitor.RequiresOriginalResult(run);
    public bool CanStop => IsConnected && ActiveRun is { } run && !RunRules.IsTerminal(run.Status);
    public bool IsDemoGroup => Members.Count > 0 && Members.All(m => m.Agent.Seat?.IsExternal != true && m.Agent.Runtime == RuntimeKind.BuiltIn && State.Providers.FirstOrDefault(p => p.Id == m.Agent.ProviderId)?.Kind == ProviderKind.Demo);
    public string ModeHint => IsDemoGroup ? "离线演示 · 使用固定示例" : "按成员配置执行";
    public string RunActivityText
    {
        get
        {
            if (ActiveRun is not { } run) return "协作步骤 · 等待一个明确目标";
            var current = run.Tasks.FirstOrDefault(t => t.Status == WorkStatus.Running);
            if (current is not null) return $"{State.Agents.FirstOrDefault(a => a.Id == current.AgentId)?.Name ?? "Agent"}正在处理 · {current.Title}";
            return $"{run.Tasks.Count(t => t.Status == WorkStatus.Succeeded)} / {run.Tasks.Count} 项已交付 · {Labels.Status(run.Status)}";
        }
    }
    public bool IsChatPage => CurrentPage == ChatPage;
    public string CurrentNavigation => CurrentPage == HomePage ? "home" : CurrentPage == CreationPage ? "create" : CurrentPage == GroupLibraryPage ? "library" : CurrentPage == ChatPage ? "chat" : CurrentPage == AgentsPage ? "agents" : CurrentPage == ProvidersPage ? "providers" : CurrentPage == TasksPage ? "tasks" : CurrentPage == SettingsPage ? "settings" : "logs";

    public ShellViewModel(IWorkspaceClient client, string dataRoot)
    {
        _client = client; DataRoot = dataRoot; _dispatcher = System.Windows.Application.Current.Dispatcher;
        _draftStore = new(dataRoot);
        _drafts = _draftStore.Load();
        _draftTimer = new(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => SaveDrafts(), _dispatcher);
        _draftTimer.Stop();
        ExternalAgents = new(client, message => Notice = message);
        SubscribeMemberCatalogUpdates();
        GroupLibraryPage = new(this);
        CreationPage = new(this);
        HomePage = new(this); ChatPage = new(this); AgentsPage = new(this); ProvidersPage = new(this);
        TasksPage = new(this); SettingsPage = new(this); LogsPage = new(this);
        _currentPage = HomePage;
        _refreshTimer = new(TimeSpan.FromMilliseconds(160), DispatcherPriority.Background, async (sender, _) => { ((DispatcherTimer)sender!).Stop(); await RefreshAsync(); }, _dispatcher);
        _refreshTimer.Stop();
        _monitorTimer = new(TimeSpan.FromSeconds(2), DispatcherPriority.Background, async (_, _) =>
        {
            if (CurrentPage == HomePage) HomePage.UpdateGreeting();
            if (IsChatPage && !_refreshTimer.IsEnabled && _refreshLock.CurrentCount > 0 &&
                ActiveRun is { } run && !RunRules.IsTerminal(run.Status)) await RefreshAsync(onlyIfChanged: true);
        }, _dispatcher);
        _monitorTimer.Stop();
        _streamTimer = new(TimeSpan.FromMilliseconds(40), DispatcherPriority.Background, async (_, _) => await RefreshPreviewAsync(), _dispatcher);
        _streamTimer.Stop();
        _noticeTimer = new(TimeSpan.FromMilliseconds(4500), DispatcherPriority.Background, (sender, _) => { ((DispatcherTimer)sender!).Stop(); Notice = ""; }, _dispatcher);
        _noticeTimer.Stop();
        _client.EventReceived += OnEngineEvent;
    }

    partial void OnNoticeChanged(string value)
    {
        _noticeTimer.Stop();
        if (!string.IsNullOrWhiteSpace(value)) _noticeTimer.Start();
    }

    public async Task InitializeAsync() { await RefreshAsync(); _monitorTimer.Start(); }
    private void OnEngineEvent(EngineEvent e)
    {
        if (_disposed) return;
        if (_dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (e.Type == "connection.lost")
            {
                _streamTimer.Stop(); IsConnected = false; ConnectionText = "后台连接已断开"; Notice = e.Text;
                foreach (var item in Messages.Where(m => m.Activity is { Active: true }))
                    item.ApplyActivity(item.Activity! with { Status = "后台连接已断开", Active = false });
            }
            else _refreshTimer.Start();
        });
    }
    private async Task RefreshPreviewAsync()
    {
        if (_disposed || !IsConnected || !IsChatPage || _readingPreview || SelectedGroup is not { } group ||
            !Messages.Any(m => m.Activity is { Active: true })) return;
        _readingPreview = true;
        try
        {
            var previews = await _client.SendAsync<ExecutionPreview[]>("execution.preview", new QueryRequest(group.Id));
            if (_disposed || !IsConnected || group.Id != SelectedGroup?.Id) return;
            foreach (var item in Messages.Where(m => m.Activity is { Active: true }))
                if (previews.FirstOrDefault(p => p.ExecutionId == item.Id) is { } preview)
                    item.LiveOutput = preview.Text;
        }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException or DomainException or ObjectDisposedException)
        {
            if (!_disposed && IsConnected) _refreshTimer.Start();
        }
        finally { _readingPreview = false; }
    }

    public async Task RefreshAsync(bool onlyIfChanged = false)
    {
        if (!IsConnected || _disposed) return;
        await _refreshLock.WaitAsync();
        try
        {
            var selectedId = SelectedGroup?.Id;
            var snapshot = await _client.SendAsync<WorkspaceSnapshot>("workspace.snapshot", new QueryRequest(selectedId, WorkspaceOnly: selectedId is null));
            if (_disposed) return;
            if (selectedId != SelectedGroup?.Id) { _refreshTimer.Start(); return; }
            if (onlyIfChanged && snapshot.State.Revision == State.Revision && snapshot.DesktopApproval == _desktopApproval) return;
            SetToolApproval(selectedId is null ? null : snapshot.DesktopApproval);
            State = snapshot.State;
            RefreshHiddenGroups(snapshot.PendingGroupFileCleanup);
            _refreshing = true;
            var draftProviderId = AgentsPage.ProviderId;
            var routerProviderId = SettingsPage.RouterProviderId;
            var desiredGroups = State.Groups.Where(g => !g.Archived && !g.IsTrashed).ToList();
            // Keep existing item containers and scroll position across ordinary page refreshes.
            for (int index = 0; index < desiredGroups.Count; index++)
            {
                var next = desiredGroups[index];
                if (index == Groups.Count) { Groups.Add(next); continue; }
                if (Groups[index].Id != next.Id)
                {
                    var match = Groups.FirstOrDefault(g => g.Id == next.Id);
                    if (match is null) Groups.Insert(index, next);
                    else Groups.Move(Groups.IndexOf(match), index);
                }
                var current = Groups[index];
                if (current.Name != next.Name || current.AvatarIndex != next.AvatarIndex || current.AvatarPixels != next.AvatarPixels || current.ActiveRunId != next.ActiveRunId ||
                    current.Workspace != next.Workspace || current.AutoCollaborate != next.AutoCollaborate || current.CoordinatorId != next.CoordinatorId ||
                    current.CoordinatorRequestLimit != next.CoordinatorRequestLimit || !current.MemberIds.SequenceEqual(next.MemberIds))
                    Groups[index] = next;
            }
            while (Groups.Count > desiredGroups.Count) Groups.RemoveAt(Groups.Count - 1);
            HomePage.RemoveHiddenResults();
            SelectedGroup = Groups.FirstOrDefault(g => g.Id == selectedId);
            if (SelectedGroup is null && IsChatPage) CurrentPage = HomePage;
            HomePage.IsReady = true;
            Agents.Clear(); foreach (var agent in State.Agents.Where(a => a.Enabled && a.SeatGroupId is null)) Agents.Add(agent);
            Providers.Clear(); foreach (var provider in State.Providers) Providers.Add(provider);
            AgentsPage.ProviderId = draftProviderId;
            SettingsPage.RouterProviderId = routerProviderId;
            AgentsPage.SyncListSelection(); ProvidersPage.SyncListSelection();
            _refreshing = false;
            SwitchDisplayedGroup(SelectedGroup);
            PruneDrafts();
            if (Inspection?.Review is { } review && !IsCurrentReview(review)) Inspection = null;
            if (_reviewDraft is not null && !IsCurrentReview(_reviewDraft)) _reviewDraft = null;
            if (SelectedGroup is not null && selectedId == SelectedGroup.Id)
            {
                foreach (var message in snapshot.Messages)
                {
                    _messageRows.TryGetValue(message.Id, out var existing);
                    if (existing is null)
                    {
                        var row = new MessageItemViewModel(message, State);
                        if (Messages.LastOrDefault()?.AttachReply(row) != true) Messages.Add(row);
                        IndexMessageRow(Messages[^1]);
                    }
                    else if (message.Activity is not null) existing.RefreshExecution(message);
                }
                HasOlderMessages = snapshot.HasOlderMessages;
            }
            else
            {
                HasOlderMessages = false;
                if (selectedId is not null) _refreshTimer.Start();
            }
            SyncPreviewTimer();
            var memberId = SelectedMember?.Id;
            Members.Clear();
            AvatarStackMembers.Clear();
            var resolvedMembers = SelectedGroup is { } group ? ResolveMembers(group).ToList() : [];
            for (int i = 0; i < resolvedMembers.Count; i++)
            {
                var vm = new AgentMemberViewModel(resolvedMembers[i], State, ActiveRun, i == resolvedMembers.Count - 1, SelectedGroup?.CoordinatorId);
                Members.Add(vm);
                if (i < 4) AvatarStackMembers.Add(vm);
            }
            SelectedMember = Members.FirstOrDefault(m => m.Id == memberId) ?? Members.FirstOrDefault(m => m.Status == "执行中") ?? Members.FirstOrDefault();
            CurrentTasks.Clear(); foreach (var task in ActiveRun?.Tasks ?? []) CurrentTasks.Add(new(task, State));
            Logs.Clear(); foreach (var entry in snapshot.Logs) Logs.Add(new(entry));
            if (_lastActiveRunId != ActiveRun?.Id || ActiveRun is { } completed && RunRules.IsTerminal(completed.Status))
            {
                if (SendMode != InputMode.Discussion) SendMode = ActiveRun is { } active && !RunRules.IsTerminal(active.Status) ? InputMode.Supplement : InputMode.NewTask;
                _lastActiveRunId = ActiveRun?.Id;
            }
            ConnectionText = "本机后台已连接 · 数据保存在本机";
            RefreshDeliveryFiles();
            OnPropertyChanged(nameof(ShowCoordinatorSetup));
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(ComposerRoute));
            OnPropertyChanged(nameof(SendLabel));
            OnPropertyChanged(nameof(IsWaitingForManualStart));
            TasksPage.Refresh();
            foreach (var name in new[] { nameof(ShowRunReason), nameof(ActivityLabel), nameof(ShowWelcome), nameof(MemberButton), nameof(ExtraMemberCount), nameof(TaskModeLabel), nameof(HasRun), nameof(State), nameof(GroupName), nameof(GroupSubtitle), nameof(ActiveRun), nameof(RunStatusText), nameof(RunTitle), nameof(RunReason), nameof(ProgressText), nameof(RunProgress), nameof(BudgetRatio), nameof(BudgetFillWidth), nameof(IsBudgetTight), nameof(BudgetPillText), nameof(BudgetRequestsText), nameof(BudgetExecutionsText), nameof(BudgetToolsText), nameof(BudgetTimeText), nameof(HasTokenUsage), nameof(BudgetTokensText), nameof(HasSharedFolder), nameof(HasDecision), nameof(HasTraceArtifact), nameof(TraceCopyWarning), nameof(HasTraceCopyWarning), nameof(DecisionLabel), nameof(DecisionSummary), nameof(RunResponsibility), nameof(ResumeLabel), nameof(CanPause), nameof(CanResume), nameof(CanRetryInterrupted), nameof(CanStop), nameof(IsDemoGroup), nameof(ModeHint), nameof(RunActivityText) }) OnPropertyChanged(name);
            SendCommand.NotifyCanExecuteChanged();
            UpdateRound(SelectedGroup is null ? 0 : snapshot.CurrentGroupRound);
            OnPropertyChanged(nameof(Monitor));
            await Activity.RefreshAsync(ActiveRun?.Id, _client);
        }
        catch (Exception ex) { Notice = UserError(ex); }
        finally { _refreshing = false; _refreshLock.Release(); }
    }

    partial void OnSelectedGroupChanged(ChatGroup? value)
    {
        if (_refreshing) return;
        Activity.Select(null);
        SetToolApproval(null);
        RefreshDeliveryFiles();
        OnPropertyChanged(nameof(Monitor));
        OnPropertyChanged(nameof(HasDecision));
        OnPropertyChanged(nameof(ShowCoordinatorSetup));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ComposerRoute));
        OnPropertyChanged(nameof(SendLabel));
        OnPropertyChanged(nameof(DecisionLabel));
        UpdateRound(0);
        SwitchDisplayedGroup(value);
        CurrentPage = value is null ? HomePage : ChatPage;
        _lastActiveRunId = null; _refreshTimer.Start(); SendCommand.NotifyCanExecuteChanged();
    }

    private void SwitchDisplayedGroup(ChatGroup? group)
    {
        if (_displayedGroupId == group?.Id) return;
        Inspection = null;
        _reviewDraft = null;
        RestoreDraft(group);
        _messageRows.Clear();
        _quotaRow = null;
        Messages.Clear(); QuotedMessage = null;
    }
    partial void OnCurrentPageChanging(PageViewModel? oldValue, PageViewModel newValue)
    {
        if (oldValue == ChatPage) Inspection = null;
        if (oldValue is SettingsPageViewModel)
        {
            Services.ThemeService.ApplyIconPack(State.Settings.IconPack);
            Services.ThemeService.ApplyFont(State.Settings.FontFamily);
            Services.ThemeService.PreviewGlass(State.Settings.GlassTransparency);
        }
    }
    private void SyncPreviewTimer() =>
        _streamTimer.IsEnabled = !_disposed && IsConnected && IsChatPage && Messages.Any(m => m.Streaming);

    partial void OnCurrentPageChanged(PageViewModel value)
    {
        SyncPreviewTimer();
        if (value == HomePage) HomePage.UpdateGreeting();
        OnPropertyChanged(nameof(IsChatPage)); OnPropertyChanged(nameof(CurrentNavigation));
    }

    public async Task<bool> ActAsync(Func<Task> action, string? success = null)
    {
        if (!IsConnected) { Notice = "后台未连接，请重新启动软件。"; return false; }
        IsBusy = true;
        try { await action(); if (success is not null) Notice = success; await RefreshAsync(); return true; }
        catch (Exception ex) { Notice = UserError(ex); return false; }
        finally { IsBusy = false; }
    }
    public Task<T> CallAsync<T>(string method, object? payload = null) => _client.SendAsync<T>(method, payload);
    private bool CanSend() => !IsBusy && IsConnected && SelectedGroup is not null && !string.IsNullOrWhiteSpace(Draft);
    [RelayCommand] private void ClearNotice() => Notice = "";
    [RelayCommand] private void ClearQuote() => QuotedMessage = null;
    [RelayCommand] private void Quote(MessageItemViewModel? message) { if (message is not null && !message.IsSystem) QuotedMessage = message.BodySource; }
    [RelayCommand] private void Mention(AgentMemberViewModel? member) { if (member is not null) Draft += "@" + member.Name + " "; }
    [RelayCommand] private void CopyMessage(MessageItemViewModel? message) { if (message is not null) Clipboard.SetText(message.BodySource.Content); }
    private void SetToolApproval(DesktopApprovalPrompt? prompt)
    {
        if (_desktopApproval == prompt) return;
        _desktopApproval = prompt;
        ToolApproval = prompt is null ? null : new DesktopApprovalPresentation(prompt);
        OnPropertyChanged(nameof(ToolApproval));
        OnPropertyChanged(nameof(RunResponsibility));
        ApproveToolCommand.NotifyCanExecuteChanged();
        RejectToolCommand.NotifyCanExecuteChanged();
    }

    private bool CanRejectTool(DesktopApprovalPrompt? prompt) =>
        prompt is not null && prompt == _desktopApproval && IsConnected && !IsBusy;

    private bool CanApproveTool(DesktopApprovalPrompt? prompt) =>
        CanRejectTool(prompt) && prompt!.Approval.CanApprove;

    [RelayCommand(CanExecute = nameof(CanApproveTool))]
    private async Task ApproveToolAsync(DesktopApprovalPrompt? prompt)
    {
        if (CanApproveTool(prompt)) await SubmitToolDecisionAsync(prompt!, true);
    }

    [RelayCommand(CanExecute = nameof(CanRejectTool))]
    private async Task RejectToolAsync(DesktopApprovalPrompt? prompt)
    {
        if (CanRejectTool(prompt)) await SubmitToolDecisionAsync(prompt!, false);
    }

    private async Task SubmitToolDecisionAsync(DesktopApprovalPrompt prompt, bool approve)
    {
        var decision = new DesktopApprovalDecision(prompt.ExecutionId, prompt.Approval.Id, approve);
        if (!await ActAsync(async () => await _client.SendAsync<bool>("dsh.approval", decision)))
        {
            await RefreshAsync();
            return;
        }
        if (_desktopApproval == prompt) SetToolApproval(null);
    }

    [RelayCommand] private async Task DecideAsync()
    {
        if (SelectedGroup is not { } group || ActiveRun is not { DecisionTaskId: { } taskId } run) return;
        if (Inspection?.Review is { } opened && IsCurrentReview(opened)) return;
        if (_reviewDraft is not null && IsCurrentReview(_reviewDraft))
        {
            Inspection = new(group, Review: _reviewDraft);
            return;
        }
        var generation = run.Generation;
        await ActAsync(async () =>
        {
            var stage = run.Tasks.Single(t => t.Id == taskId).Stage;
            var versions = stage == DialogueStage.Plan
                ? await _client.SendAsync<PlanVersion[]>("runs.planVersions", new PlanVersionRequest(run.Id, taskId, generation))
                : [];
            var review = new WorkflowReview(run.Id, taskId, generation, stage == DialogueStage.Plan,
                run.Tasks.Any(t => t.Stage == DialogueStage.Plan), run.Tasks.Any(t => t.Coordination == CoordinatorStep.Intake), versions);
            review.SelectedVersionId = versions.FirstOrDefault(v => v.IsCurrent)?.Id;
            if (review.IsPlan)
            {
                if (versions.Length == 0) review.AddOptions(null, await ReadPlanOptionsAsync(review, null));
                foreach (var version in versions.OrderByDescending(v => v.IsCurrent))
                {
                    if (!IsCurrentReview(review) || SelectedGroup?.Id != group.Id) return;
                    review.AddOptions(version.Id, await ReadPlanOptionsAsync(review, version.Id));
                }
            }
            else
            {
                review.Options = await _client.SendAsync<string[]>("runs.choices", new PathRequest(run.Id));
                var reviewer = State.Agents.FirstOrDefault(a => a.Id == run.Tasks.Single(t => t.Id == taskId).AgentId);
                if (reviewer is not null)
                {
                    review.NeedsReadGrant = SeatEngines.IsTextCli(reviewer.Seat?.Engine);
                    review.ReviewerId = reviewer.Id;
                    review.ReviewerConfig = reviewer.ConfigVersion;
                    review.Reviewer = reviewer.Seat?.Engine is { Length: > 0 } engine ? SeatEngines.DisplayName(engine) : reviewer.Name;
                    review.ReviewFiles = run.Tasks.Where(t => t.Stage == DialogueStage.Execute && t.Status == WorkStatus.Succeeded)
                        .SelectMany(t => t.Deliveries).Select(f => f.RelativePath).ToArray();
                }
            }
            if (SelectedGroup?.Id == group.Id && CurrentPage == ChatPage && IsCurrentReview(review))
            {
                _reviewDraft = review;
                Inspection = new(group, Review: review);
            }
        });
    }
    [RelayCommand] private async Task PauseAsync() { if (ActiveRun is { } run) await ActAsync(async () => await _client.SendAsync<bool>("runs.control", new RunRequest(run.Id, "pause"))); }
    [RelayCommand] private async Task ResumeAsync() { if (ActiveRun is { } run) await ActAsync(async () => await _client.SendAsync<bool>("runs.control", new RunRequest(run.Id, "resume"))); }
    [RelayCommand] private async Task RetryAsync() { if (ActiveRun is { } run) await ActAsync(async () => await _client.SendAsync<bool>("runs.control", new RunRequest(run.Id, "retry"))); }
    [RelayCommand] private async Task StopAsync() { if (ActiveRun is { } run) await ActAsync(async () => await _client.SendAsync<bool>("runs.control", new RunRequest(run.Id, "stop"))); }
    [RelayCommand] private async Task LoadOlderAsync()
    {
        if (SelectedGroup is null || Messages.Count == 0) return;
        var groupId = SelectedGroup.Id;
        await ActAsync(async () => await PrependOlderAsync(groupId));
    }
    [RelayCommand] private async Task OpenArtifactAsync(string? id)
    {
        if (id is null) return;
        await ActAsync(async () =>
        {
            var path = await _client.SendAsync<string>("artifacts.resolve", new PathRequest(id));
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        });
    }
    [RelayCommand] private Task OpenDeliveryFileAsync(RunDeliveryFile? file) => AccessDeliveryFileAsync(file, reveal: false);
    [RelayCommand] private Task ShowDeliveryFileAsync(RunDeliveryFile? file) => AccessDeliveryFileAsync(file, reveal: true);

    private async Task AccessDeliveryFileAsync(RunDeliveryFile? file, bool reveal)
    {
        if (file is null) return;
        await ActAsync(async () =>
        {
            var path = file.WorkspaceFile is { } workspaceFile
                ? await _client.SendAsync<string>("deliveries.resolve", workspaceFile)
                : await _client.SendAsync<string>("artifacts.resolve", new PathRequest(file.ArtifactId!));
            if (!System.IO.File.Exists(path))
                throw new DomainException("FileMissing", "交付文件已移动或删除。");
            try
            {
                var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                var start = reveal ? new ProcessStartInfo(explorer, $"/select,\"{path}\"") : new ProcessStartInfo(path);
                start.UseShellExecute = true;
                Process.Start(start);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new DomainException("DeliveryOpenFailed", reveal ? "系统无法打开交付文件所在的文件夹。" : "系统无法打开交付文件，请检查访问权限或关联程序。");
            }
        });
    }
    [RelayCommand] private void Navigate(string? page)
    {
        if (page == "create") { NewGroup(); return; }
        if (page == "home") SelectedGroup = null;
        if (page == "chat")
        {
            if (SelectedGroup is null) OpenGroup(Groups.FirstOrDefault());
            else CurrentPage = ChatPage;
            return;
        }
        if (page == "library") Notice = "";
        CurrentPage = page switch { "library" => GroupLibraryPage, "agents" => AgentsPage, "providers" => ProvidersPage, "tasks" => TasksPage, "settings" => SettingsPage, "logs" => LogsPage, _ => HomePage };
        if (CurrentPage == AgentsPage) AgentsPage.OpenLast(SelectedMember?.Agent is { Seat: null } selected ? selected : Agents.FirstOrDefault());
        if (CurrentPage == ProvidersPage) ProvidersPage.Load(Providers.FirstOrDefault());
        if (CurrentPage == SettingsPage) SettingsPage.Load();
    }
    [RelayCommand] private void OpenGroup(ChatGroup? group)
    {
        if (group is null || Groups.FirstOrDefault(g => g.Id == group.Id) is not { } current) return;
        SelectedGroup = current;
        CurrentPage = ChatPage;
    }
    [RelayCommand] private async Task EditMemberAsync() { if (SelectedGroup?.DialogueWorkflow == true) { await EditGroupCoreAsync(SelectedGroup); return; } CurrentPage = AgentsPage; AgentsPage.Load(SelectedMember?.Agent); }
    [RelayCommand] private void NewGroup()
    {
        if (CurrentPage == CreationPage) return;
        _beforeCreation = CurrentPage;
        Notice = "";
        CurrentPage = CreationPage;
    }

    internal int SuggestedAvatar => Enumerable.Range(0, ChatGroup.AvatarCount)
        .MinBy(index => Groups.Count(g => g.AvatarPixels is null && g.AvatarIndex == index));

    internal void LeaveCreation()
    {
        if (CurrentPage != CreationPage) return;
        CurrentPage = _beforeCreation == ChatPage && SelectedGroup is null ? HomePage : _beforeCreation ?? HomePage;
        if (CurrentPage == SettingsPage) SettingsPage.Load();
    }

    internal async Task<bool> CreateGroupAsync(GroupRequest request)
    {
        if (CurrentPage != CreationPage || request.Id is not null) return false;
        var existing = State.Groups.Select(g => g.Id).ToHashSet();
        if (!await ActAsync(async () => await _client.SendAsync<bool>("groups.save", request), "群组已保存。"))
            return false;
        if (CurrentPage == CreationPage)
        {
            var created = Groups.FirstOrDefault(g => !existing.Contains(g.Id) && g.Name == request.Name);
            if (created is not null) OpenGroup(created);
            else LeaveCreation();
        }
        return true;
    }

    [RelayCommand] private async Task EditGroupAsync()
    {
        if (SelectedGroup is { } group) await EditGroupCoreAsync(group);
    }
    [RelayCommand] private async Task ConfigureCoordinatorAsync()
    {
        if (SelectedGroup is { } group) await EditGroupCoreAsync(group, focusCoordinator: true);
    }
    [RelayCommand] private async Task ChangeGroupAvatarAsync()
    {
        if (SelectedGroup is not { } group) return;
        var result = await NativeDialogs.EditGroupAsync([], group, group.AvatarIndex, [], avatarOnly: true);
        if (result?.AvatarIndex is int index && (index != group.AvatarIndex || result.AvatarPixels != group.AvatarPixels))
            await ActAsync(async () => await _client.SendAsync<bool>("groups.avatar", new GroupAvatarRequest(group.Id, index, result.AvatarPixels)), "群头像已保存。");
    }
    private async Task EditGroupCoreAsync(ChatGroup group, bool focusCoordinator = false)
    {
        var result = await NativeDialogs.EditGroupAsync(State.Agents, group, group.AvatarIndex, State.Providers,
            externalAgents: ExternalAgents, focusCoordinator: focusCoordinator);
        if (result is not null && !Groups.Any(g => g.Id == group.Id))
        {
            Notice = "该群组已移出群聊列表，编辑未保存。";
            return;
        }
        if (result is null) return;
        await ActAsync(async () => await _client.SendAsync<bool>("groups.save", result), "群组已保存。");
    }
    public void Dispose() { _disposed = true; SaveDrafts(); ExternalAgents.Dispose(); _client.EventReceived -= OnEngineEvent; _refreshTimer.Stop(); _monitorTimer.Stop(); _streamTimer.Stop(); _noticeTimer.Stop(); }
    public static string UserError(Exception ex) => ex is DomainException ? ex.Message : ex is OperationCanceledException ? "操作超时或已取消，请检查后台与网络。" : "操作未完成，请检查配置与本机日志。";
}
