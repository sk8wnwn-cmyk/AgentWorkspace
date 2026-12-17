using System.Collections.ObjectModel;
using System.ComponentModel;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ShellViewModel
{
    private bool _syncingMemberEditor;

    public ObservableCollection<ParameterOption> MemberEngineOptions { get; } = [];
    public ObservableCollection<ParameterOption> MemberSourceOptions { get; } = [];
    public ObservableCollection<ParameterOption> MemberModelOptions { get; } = [];
    public ObservableCollection<ParameterOption> MemberEffortOptions { get; } = [];
    public IReadOnlyList<ParameterOption> MemberContextPresets => SeatParameterCatalog.ContextPresets;
    public ObservableCollection<ParameterOption> MemberNativeModes { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NativeModeHint))] private ParameterOption? _memberNativeMode;
    public string NativeModeHint => MemberNativeMode?.Hint ?? SeatParameterCatalog.ModeHint;
    public bool ShowNativeMode => MemberSelectedPermission?.Value == SeatEngines.NativeTools && MemberNativeModes.Count > 0;
    public ObservableCollection<ParameterOption> MemberPermissionOptions { get; } = [];

    [ObservableProperty] private ParameterOption? _memberSelectedEngine;
    [ObservableProperty] private ParameterOption? _memberSelectedSource;
    [ObservableProperty] private string _memberModelText = "";
    [ObservableProperty] private ParameterOption? _memberSelectedEffort;
    [ObservableProperty] private string _memberContextText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowNativeMode)), NotifyPropertyChangedFor(nameof(MemberPermissionHint))]
    private ParameterOption? _memberSelectedPermission;
    [ObservableProperty] private string _memberCoordinatorLimitText = "6";
    [ObservableProperty] private bool _memberSupportsCustomContext;
    [ObservableProperty] private bool _memberIsDemoEngine;

    public bool HasSelectedMember => SelectedMember is not null;
    public string? MemberPermissionHint => MemberSelectedPermission?.Hint;
    public bool MemberCanSelectPermission => SelectedMember is { CanEditParameters: true } && MemberPermissionOptions.Count > 1;
    public bool CanSaveMemberParameters => !IsBusy && IsConnected && SelectedGroup is not null &&
        SelectedMember is { CanEditParameters: true } && MemberSelectedEngine is { Value.Length: > 0, Enabled: true };

    partial void OnSelectedMemberChanged(AgentMemberViewModel? value)
    {
        LoadMemberEditor(value);
        OnPropertyChanged(nameof(HasSelectedMember));
        OnPropertyChanged(nameof(MemberCanSelectPermission));
        OnPropertyChanged(nameof(MemberPermissionHint));
        SaveMemberParametersCommand.NotifyCanExecuteChanged();
    }

    partial void OnMemberSelectedEngineChanged(ParameterOption? value)
    {
        if (_syncingMemberEditor || value is null) return;
        _syncingMemberEditor = true;
        try
        {
            PopulateMemberCatalogForEngine(value.Value, null, null, null, null, null);
        }
        finally { _syncingMemberEditor = false; }
        OnPropertyChanged(nameof(MemberCanSelectPermission));
        OnPropertyChanged(nameof(MemberPermissionHint));
        SaveMemberParametersCommand.NotifyCanExecuteChanged();
    }

    partial void OnMemberSelectedSourceChanged(ParameterOption? value)
    {
        if (_syncingMemberEditor || MemberSelectedEngine is not { } eng) return;
        _syncingMemberEditor = true;
        try
        {
            var entries = SeatParameterCatalog.ResolveEntries(eng.Value, State.Providers, ExternalAgents);
            PopulateMemberModelsAndEfforts(eng.Value, entries, value?.Value ?? "", null, null, null);
        }
        finally { _syncingMemberEditor = false; }
    }

    partial void OnMemberModelTextChanged(string value)
    {
        if (_syncingMemberEditor || MemberSelectedEngine is not { } eng) return;
        _syncingMemberEditor = true;
        try
        {
            var entries = SeatParameterCatalog.ResolveEntries(eng.Value, State.Providers, ExternalAgents);
            var sourceId = MemberSelectedSource?.Value ?? "";
            var currentEffort = MemberSelectedEffort?.Value ?? "";
            var currentCtx = SeatParameterCatalog.ParseContextWindow(MemberContextText);
            PopulateMemberEffortsAndContext(eng.Value, entries, sourceId, value.Trim(), currentEffort, currentCtx);
        }
        finally { _syncingMemberEditor = false; }
    }

    internal void SubscribeMemberCatalogUpdates()
    {
        ExternalAgents.PropertyChanged += OnExternalCatalogPropertyChanged;
    }

    private void OnExternalCatalogPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExternalAgentCatalogViewModel.Status) && SelectedMember is not null)
            LoadMemberEditor(SelectedMember);
    }

    private void LoadMemberEditor(AgentMemberViewModel? member)
    {
        _syncingMemberEditor = true;
        try
        {
            MemberEngineOptions.Clear();
            MemberSourceOptions.Clear();
            MemberModelOptions.Clear();
            MemberEffortOptions.Clear();
            MemberPermissionOptions.Clear();

            if (member is null || SelectedGroup is not { } group)
            {
                MemberSelectedEngine = null;
                MemberModelText = "";
                MemberContextText = "";
                MemberSupportsCustomContext = false;
                return;
            }

            var agent = member.Agent;
            bool externalGroup = group.Source == DialogueSource.External || group.Source is null && agent.Seat?.IsExternal == true;
            string currentEngine = agent.Seat?.Engine is { Length: > 0 } se ? se : agent.ProviderId;
            foreach (var option in SeatParameterCatalog.Engines(externalGroup, State.Providers, ExternalAgents))
            {
                MemberEngineOptions.Add(option);
            }
            if (!MemberEngineOptions.Any(o => o.Value == currentEngine))
            {
                var name = State.Providers.FirstOrDefault(p => p.Id == currentEngine)?.Name ?? SeatEngines.Name(currentEngine);
                bool external = SeatEngines.IsExternal(currentEngine);
                var status = ExternalAgents.Find(currentEngine)?.Status;
                bool available = external ? SeatParameterCatalog.IsSelectable(status) : State.Providers.Any(p => p.Enabled && p.Id == currentEngine);
                MemberEngineOptions.Add(new(currentEngine, name, external ? SeatParameterCatalog.EngineHint(currentEngine, status)
                    : available ? null : "原模型连接已停用或已移除，请在模型连接中重新启用。", available));
            }

            string currentSource = agent.Seat?.ModelSource is { Length: > 0 } ms
                ? ms
                : agent.Seat?.DesktopModelProvider is { Length: > 0 } dp ? dp : "";
            string currentModel = agent.Seat?.IsExternal == true ? agent.Seat.Model : agent.ModelId;
            if (string.IsNullOrWhiteSpace(currentSource) && currentEngine is "dsh" or "dsh-desktop" && currentModel.Contains('/'))
            {
                int slash = currentModel.IndexOf('/');
                currentSource = currentModel[..slash];
                currentModel = currentModel[(slash + 1)..];
            }
            string currentEffort = agent.Seat?.ReasoningEffort is { Length: > 0 } re ? re : agent.ReasoningEffort;
            int? currentCtx = agent.Seat?.ContextWindow ?? agent.ContextWindow;
            string currentPerm = agent.Seat?.Permission ?? "official";

            MemberCoordinatorLimitText = group.CoordinatorRequestLimit.ToString();
            MemberSelectedEngine = MemberEngineOptions.FirstOrDefault(o => string.Equals(o.Value, currentEngine, StringComparison.OrdinalIgnoreCase))
                                   ?? MemberEngineOptions.FirstOrDefault();

            PopulateMemberCatalogForEngine(MemberSelectedEngine?.Value ?? "", currentSource, currentModel, currentEffort, currentCtx, currentPerm);
        }
        finally
        {
            _syncingMemberEditor = false;
        }
        OnPropertyChanged(nameof(MemberCanSelectPermission));
        OnPropertyChanged(nameof(MemberPermissionHint));
    }

    private void PopulateMemberCatalogForEngine(string engine, string? preferredSource, string? preferredModel,
        string? preferredEffort, int? preferredContext, string? preferredPermission)
    {
        bool external = SeatParameterCatalog.IsExternalEngine(engine);
        MemberIsDemoEngine = !external && State.Providers.FirstOrDefault(p => p.Id == engine)?.Kind == ProviderKind.Demo;

        MemberPermissionOptions.Clear();
        foreach (var option in SeatParameterCatalog.Permissions(engine, external))
            MemberPermissionOptions.Add(option);
        MemberNativeModes.Clear();
        foreach (var mode in SeatParameterCatalog.NativeModes(engine, ExternalAgents)) MemberNativeModes.Add(mode);
        MemberNativeMode = MemberNativeModes.FirstOrDefault(m => SelectedMember?.Agent.Seat is { } s && s.Engine == engine && s.Permission == SeatEngines.NativeTools && s.NativeMode == m.Value)
            ?? MemberNativeModes.FirstOrDefault();
        OnPropertyChanged(nameof(ShowNativeMode));
        MemberSelectedPermission = MemberPermissionOptions.FirstOrDefault(p => p.Value == preferredPermission)
                                   ?? MemberPermissionOptions.FirstOrDefault();

        var entries = SeatParameterCatalog.ResolveEntries(engine, State.Providers, ExternalAgents);
        MemberSourceOptions.Clear();
        foreach (var src in SeatParameterCatalog.ResolveSources(entries, preferredSource, ExternalAgents.Find(engine)?.ActiveSourceId))
            MemberSourceOptions.Add(src);
        MemberSelectedSource = MemberSourceOptions.FirstOrDefault(s => string.Equals(s.Value, preferredSource, StringComparison.OrdinalIgnoreCase))
                               ?? MemberSourceOptions.FirstOrDefault();

        PopulateMemberModelsAndEfforts(engine, entries, MemberSelectedSource?.Value ?? "", preferredModel, preferredEffort, preferredContext);
    }

    private void PopulateMemberModelsAndEfforts(string engine, AgentModelEntry[] entries, string sourceId,
        string? preferredModel, string? preferredEffort, int? preferredContext)
    {
        MemberModelOptions.Clear();
        foreach (var m in SeatParameterCatalog.ResolveModels(entries, sourceId, preferredModel))
            MemberModelOptions.Add(m);

        var chosenModel = !string.IsNullOrWhiteSpace(preferredModel)
            ? MemberModelOptions.FirstOrDefault(m => string.Equals(m.Value, preferredModel, StringComparison.OrdinalIgnoreCase))?.Value ?? preferredModel!
            : MemberModelOptions.FirstOrDefault()?.Value ?? "";
        MemberModelText = chosenModel;

        PopulateMemberEffortsAndContext(engine, entries, sourceId, chosenModel, preferredEffort, preferredContext);
    }

    private void PopulateMemberEffortsAndContext(string engine, AgentModelEntry[] entries, string sourceId,
        string modelId, string? preferredEffort, int? preferredContext)
    {
        MemberEffortOptions.Clear();
        foreach (var eff in SeatParameterCatalog.ResolveEfforts(entries, sourceId, modelId, preferredEffort))
            MemberEffortOptions.Add(eff);
        MemberSelectedEffort = MemberEffortOptions.FirstOrDefault(e => string.Equals(e.Value, preferredEffort ?? "", StringComparison.OrdinalIgnoreCase))
                               ?? MemberEffortOptions.FirstOrDefault();

        MemberSupportsCustomContext = SeatParameterCatalog.SupportsCustomContext(engine, entries, sourceId, modelId, State.Providers);
        MemberContextText = MemberSupportsCustomContext && preferredContext is > 0 ? preferredContext.Value.ToString() : "";
    }

    [RelayCommand(CanExecute = nameof(CanSaveMemberParameters))]
    private async Task SaveMemberParametersAsync()
    {
        if (SelectedGroup is not { } group || SelectedMember is not { } member || MemberSelectedEngine is not { } eng) return;
        int? coordLimit = null;
        if (member.IsCoordinator)
        {
            if (!int.TryParse(MemberCoordinatorLimitText.Trim(), out int parsedLimit) || parsedLimit is < 3 or > 24)
            {
                Notice = "主控请求上限需为 3–24 次。";
                return;
            }
            coordLimit = parsedLimit;
        }
        if (!SeatParameterCatalog.IsActiveSource(ExternalAgents, eng.Value, MemberSelectedSource?.Value ?? ""))
        {
            Notice = "请先在原客户端激活所选来源并刷新。";
            return;
        }
        var request = new MemberSeatUpdateRequest(
            group.Id,
            member.Id,
            eng.Value,
            MemberSelectedSource?.Value ?? "",
            MemberIsDemoEngine ? "demo" : MemberModelText.Trim(),
            MemberIsDemoEngine ? "" : (MemberSelectedEffort?.Value ?? ""),
            MemberSupportsCustomContext ? SeatParameterCatalog.ParseContextWindow(MemberContextText) : null,
            MemberSelectedPermission?.Value ?? "",
            coordLimit, ShowNativeMode ? MemberNativeMode?.Value ?? "" : "");

        await ActAsync(() => _client.SendAsync<bool>("groups.updateMember", request), $"已保存「{member.Name}」的参数设置。");
    }
}
