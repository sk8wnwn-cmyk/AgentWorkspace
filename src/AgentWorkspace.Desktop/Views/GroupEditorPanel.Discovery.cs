using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class GroupEditorPanel
{
    private readonly ExternalAgentCatalogViewModel? _externalAgents;

    private bool CanDiscover => _externalAgents is not null && !_avatarOnly;

    private void SetupDiscovery()
    {
        if (!CanDiscover || _externalAgents is null)
        {
            RefreshAgentsButton.Visibility = Visibility.Collapsed;
            return;
        }
        RefreshAgentsButton.Command = _externalAgents.RefreshCommand;
        ModelCombo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler((_, _) => { if (!_loadingSeat) UpdateModelWarning(); }));
        _externalAgents.PropertyChanged += CatalogChanged;
        Closed += (_, _) =>
        {
            _externalAgents.PropertyChanged -= CatalogChanged;
            RefreshIconSpin.BeginAnimation(RotateTransform.AngleProperty, null);
        };
        UpdateDiscoveryFeedback();
    }

    private ExternalAgentAvailability? EngineStatus(string? engine) =>
        _externalAgents?.Find(engine == "dsh-desktop" ? "dsh" : engine)?.Status;

    private bool ExternalEngineAvailable(string? engine) => SeatParameterCatalog.IsSelectable(EngineStatus(engine));

    private string PreferredExternalEngine() =>
        ExternalEngineAvailable("dsh") ? "dsh" : ExternalEngineAvailable("codex") ? "codex" :
        _externalAgents?.Status.Catalog?.Engines.FirstOrDefault(e => SeatParameterCatalog.IsSelectable(e.Status))?.Engine ?? "";

    private string? DetectionLabel(string engine) => EngineStatus(engine) switch
    {
        ExternalAgentAvailability.Available or ExternalAgentAvailability.CliDetected => null,
        ExternalAgentAvailability.Missing => "未安装",
        ExternalAgentAvailability.NeedsLogin => "需登录",
        ExternalAgentAvailability.DesktopOnly => "仅桌面端",
        ExternalAgentAvailability.Unavailable => "检测失败",
        _ => _externalAgents is { IsRefreshing: true } ? "正在检测…" : "尚未检测"
    };

    private void UpdateDiscoveryFeedback()
    {
        if (_externalAgents is null) return;
        bool reduceMotion = (Window.GetWindow(this)?.DataContext as ShellViewModel)?.State.Settings.ReduceMotion == true || !SystemParameters.ClientAreaAnimation;
        if (_externalAgents.IsRefreshing)
        {
            DiscoveryStatusHint.Text = "正在刷新…";
            DiscoveryStatusHint.Visibility = Visibility.Visible;
            if (!reduceMotion)
            {
                RefreshIconSpin.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
            }
        }
        else
        {
            RefreshIconSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            DiscoveryStatusHint.Text = _externalAgents.Status.RefreshFailed ? "刷新失败" : "";
            DiscoveryStatusHint.Visibility = _externalAgents.Status.RefreshFailed ? Visibility.Visible : Visibility.Collapsed;
            RefreshAgentsButton.ToolTip = $"刷新本机 Agent 与模型清单（{_externalAgents.Summary}）";
        }
    }

    private void CatalogChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ExternalAgentCatalogViewModel.Status) or nameof(ExternalAgentCatalogViewModel.IsRefreshing))) return;
        UpdateDiscoveryFeedback();
        if (e.PropertyName != nameof(ExternalAgentCatalogViewModel.Status) || _externalAgents?.Status.IsRefreshing == true) return;
        var previousEngine = Value(CoordinatorConnection);
        var permission = Value(CoordinatorPermission);
        var mode = Value(CoordinatorNativeMode);
        RebuildCoordinatorConnections();
        PopulateCoordinatorParameters(
            (CoordinatorSource.SelectedItem as ParameterOption)?.Value,
            ReadEditableCombo(CoordinatorModel),
            (CoordinatorEffort.SelectedItem as ParameterOption)?.Value);

        if (previousEngine.Length > 0 && previousEngine == Value(CoordinatorConnection))
            ConfigurePermissions(previousEngine, CoordinatorPermission, CoordinatorNativeMode, CoordinatorModePanel, permission, mode);

        if (_activeSource != DialogueSource.External)
        {
            UpdateReadiness();
            return;
        }

        FlushSeat();
        _loadingSeat = true;
        try { FillEngines(Engine, _activeSource, _editingSeat?.Engine ?? ""); }
        finally { _loadingSeat = false; }
        var preferred = PreferredExternalEngine();
        var defEntry = SeatParameterCatalog.ResolveEntries(preferred, _providers, _externalAgents).FirstOrDefault();
        foreach (var seat in SeatList.Items.Cast<ListBoxItem>().Select(i => (DialogueSeat)i.Tag))
        {
            if (seat.Engine.Length != 0 || preferred.Length == 0) continue;
            seat.Engine = preferred;
            seat.ModelSource = defEntry?.SourceId ?? "";
            seat.Model = defEntry?.ModelId ?? "";
        }
        LoadSelectedSeat();
        UpdateModelWarning();
        UpdateReadiness();
    }

    private string[] CachedModels(string engine) =>
        SeatParameterCatalog.ResolveEntries(engine, _providers, _externalAgents)
            .Select(e => e.ModelId)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private void UpdateModelWarning()
    {
        if (_activeSource != DialogueSource.External || _externalAgents is null || ModelCatalogWarning is null)
        {
            if (ModelCatalogWarning is not null) ModelCatalogWarning.Visibility = Visibility.Collapsed;
            return;
        }
        var engine = Value(Engine);
        string selected = ReadEditableCombo(ModelCombo);
        var models = CachedModels(engine);
        var reason = engine.Length == 0 ? null : DetectionLabel(engine);
        if (_externalAgents.Find(engine)?.ActiveSourceId is { Length: > 0 } active &&
            ModelSourceCombo.SelectedItem is ParameterOption source && source.Value != active)
            reason = "请在客户端激活所选来源后刷新，避免用错账号。";
        if (reason is null && selected.Length > 0 && models.Length > 0 && !models.Contains(selected, StringComparer.OrdinalIgnoreCase))
            reason = $"「{selected}」不在最近检测的本机模型清单中；可保留手动输入或从下拉列表重选。";
        ModelCatalogWarning.Text = reason ?? "";
        ModelCatalogWarning.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
