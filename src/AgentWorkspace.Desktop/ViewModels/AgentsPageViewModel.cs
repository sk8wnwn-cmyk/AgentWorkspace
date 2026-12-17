using System.Globalization;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class AgentsPageViewModel(ShellViewModel shell) : PageViewModel(shell)
{
    private bool _loading;
    private const string NewDraft = "(new)";
    private readonly Dictionary<string, Fields> _drafts = [];
    private Fields? _baseline;
    private string _draftKey = NewDraft;
    public bool IsDirty => _baseline is not null && Capture() != _baseline;
    public bool HasDrafts => IsDirty || _drafts.Keys.Any(k => k != _draftKey);
    public string AvatarColor => _original.Color;

    private AgentDefinition _original = new();
    public IReadOnlyList<Choice<RuntimeKind>> RuntimeOptions { get; } = [new(RuntimeKind.BuiltIn, "内置 Agent"), new(RuntimeKind.LocalProcess, "本地 Agent"), new(RuntimeKind.Remote, "远程 Agent")];
    [ObservableProperty] private AgentDefinition? _selectedAgent;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _role = "执行";
    [ObservableProperty] private RuntimeKind _runtime;
    [ObservableProperty] private string _providerId = "demo";
    [ObservableProperty] private string _modelId = "demo";
    [ObservableProperty] private string _systemPrompt = "";
    [ObservableProperty] private string _workspacePath = "";
    [ObservableProperty] private bool _allowRead;
    [ObservableProperty] private string _externalCommand = "";
    [ObservableProperty] private string _argumentsText = "[]";
    [ObservableProperty] private string _remoteEndpoint = "";
    [ObservableProperty] private bool _externalCanSelectModel;
    [ObservableProperty] private string _editorNotice = "选择一位成员，或新建 Agent。";
    public bool IsBuiltin => Runtime == RuntimeKind.BuiltIn;
    public bool IsLocal => Runtime == RuntimeKind.LocalProcess;
    public bool IsRemote => Runtime == RuntimeKind.Remote;
    public bool IsExternal => !IsBuiltin;
    public bool CanChooseModel => IsBuiltin || ExternalCanSelectModel;
    public string RuntimeDescription => Runtime switch { RuntimeKind.LocalProcess => "通过可编程进程协议连接。普通交互终端不能直接当作此协议使用。", RuntimeKind.Remote => "连接遵循本项目任务协议的HTTP/NDJSON服务；不代表任意远程Agent兼容。", _ => "由本软件管理角色、上下文和工具，模型配置在下次执行时生效。" };
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "助" : StringInfo.GetNextTextElement(Name.Trim());

    partial void OnSelectedAgentChanged(AgentDefinition? value) { if (!_loading && !Shell.IsRefreshing && value is not null) Load(value); }
    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(Initial));
    partial void OnRuntimeChanged(RuntimeKind value)
    { foreach (var p in new[] { nameof(IsBuiltin), nameof(IsLocal), nameof(IsRemote), nameof(IsExternal), nameof(CanChooseModel), nameof(RuntimeDescription) }) OnPropertyChanged(p); }
    partial void OnExternalCanSelectModelChanged(bool value) => OnPropertyChanged(nameof(CanChooseModel));
    partial void OnProviderIdChanged(string value)
    { if (!_loading && !Shell.IsRefreshing && Shell.Providers.FirstOrDefault(p => p.Id == value) is { } provider) ModelId = provider.DefaultModel; }

    private sealed record Fields(string Name, string Role, RuntimeKind Runtime, string ProviderId, string ModelId, string SystemPrompt, string WorkspacePath, bool AllowRead, string ExternalCommand, string ArgumentsText, string RemoteEndpoint, bool ExternalCanSelectModel);
    private Fields Capture() => new(Name, Role, Runtime, ProviderId, ModelId, SystemPrompt, WorkspacePath, AllowRead, ExternalCommand, ArgumentsText, RemoteEndpoint, ExternalCanSelectModel);

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_loading && e.PropertyName is nameof(Name) or nameof(Role) or nameof(Runtime) or nameof(ProviderId) or nameof(ModelId) or nameof(SystemPrompt) or nameof(WorkspacePath) or nameof(AllowRead) or nameof(ExternalCommand) or nameof(ArgumentsText) or nameof(RemoteEndpoint) or nameof(ExternalCanSelectModel))
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsDirty)));
    }
    public void OpenLast(AgentDefinition? fallback)
    {
        if (_baseline is null) Load(fallback);
        else Load(_draftKey == NewDraft ? null : Shell.Agents.FirstOrDefault(a => a.Id == _draftKey) ?? fallback);
    }
    public void Load(AgentDefinition? agent) => LoadEditor(agent, true);
    private void LoadEditor(AgentDefinition? agent, bool stash)
    {
        _loading = true;
        if (stash && IsDirty) _drafts[_draftKey] = Capture();
        else _drafts.Remove(_draftKey);
        _draftKey = agent?.Id ?? NewDraft;
        _original = WireJson.Clone(agent ?? new AgentDefinition());
        SelectedAgent = agent;
        Name = _original.Name; Role = _original.Role; Runtime = _original.Runtime;
        ProviderId = _original.ProviderId; ModelId = _original.ModelId; SystemPrompt = _original.SystemPrompt;
        WorkspacePath = _original.WorkspacePath; AllowRead = _original.AllowRead;
        ExternalCommand = _original.ExternalCommand; ArgumentsText = JsonSerializer.Serialize(_original.ExternalArguments);
        RemoteEndpoint = _original.RemoteEndpoint; ExternalCanSelectModel = _original.ExternalCanSelectModel;
        EditorNotice = agent is null ? "新建 Agent，保存后可添加到群组。" : $"配置版本 {_original.ConfigVersion} · 各成员上下文独立";
        _baseline = Capture();
        if (_drafts.TryGetValue(_draftKey, out var draft))
        {
            Name = draft.Name;
            Role = draft.Role;
            Runtime = draft.Runtime;
            ProviderId = draft.ProviderId;
            ModelId = draft.ModelId;
            SystemPrompt = draft.SystemPrompt;
            WorkspacePath = draft.WorkspacePath;
            AllowRead = draft.AllowRead;
            ExternalCommand = draft.ExternalCommand;
            ArgumentsText = draft.ArgumentsText;
            RemoteEndpoint = draft.RemoteEndpoint;
            ExternalCanSelectModel = draft.ExternalCanSelectModel;
        }
        _loading = false;
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(AvatarColor));
    }
    public void SyncListSelection()
    {
        _loading = true;
        SelectedAgent = Shell.Agents.FirstOrDefault(a => a.Id == _original.Id);
        _loading = false;
    }
    [RelayCommand] private void NewAgent() => Load(null);
    [RelayCommand] private void Cancel() => LoadEditor(Shell.Agents.FirstOrDefault(a => a.Id == _original.Id), false);
    [RelayCommand] private void BrowseWorkspace() { var selected = NativeDialogs.SelectFolder(WorkspacePath); if (selected is not null) WorkspacePath = selected; }
    [RelayCommand] private void BrowseExecutable()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "可执行程序|*.exe|所有文件|*.*", Title = "选择提供程序协议的Agent" };
        if (dialog.ShowDialog() == true) ExternalCommand = dialog.FileName;
    }
    [RelayCommand] private async Task SaveAsync()
    {
        try
        {
            var args = JsonSerializer.Deserialize<List<string>>(ArgumentsText) ?? [];
            var agent = _original with { Name = Name.Trim(), Role = Role.Trim(), Runtime = Runtime, ProviderId = ProviderId ?? "demo",
                ModelId = ModelId.Trim(), SystemPrompt = SystemPrompt, WorkspacePath = WorkspacePath.Trim(), AllowRead = AllowRead,
                AllowWrite = false, AllowCommands = false, ExternalCommand = ExternalCommand.Trim(), ExternalArguments = args,
                RemoteEndpoint = RemoteEndpoint.Trim(), ExternalCanSelectModel = ExternalCanSelectModel, Initial = Initial };
            if (await Shell.ActAsync(async () => await Shell.CallAsync<bool>("agents.save", agent), "Agent 已保存，新配置用于后续执行。"))
                LoadEditor(Shell.Agents.FirstOrDefault(a => a.Id == agent.Id), false);
        }
        catch (JsonException) { Shell.Notice = "命令参数必须是JSON字符串数组，例如：[\"--agent\",\"worker\"]。"; }
    }
    [RelayCommand] private async Task DisableAsync()
    {
        if (SelectedAgent is null) return;
        if (await Shell.ActAsync(async () => await Shell.CallAsync<bool>("agents.disable", new PathRequest(SelectedAgent.Id)), "Agent已停用，历史消息保留。")) Load(Shell.Agents.FirstOrDefault());
    }
}
