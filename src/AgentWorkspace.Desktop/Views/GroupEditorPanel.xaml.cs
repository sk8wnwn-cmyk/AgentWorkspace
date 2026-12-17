using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.Controls;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class GroupEditorPanel : WorkspacePanel
{
    private readonly IReadOnlyList<AgentDefinition> _agents;
    private readonly IReadOnlyList<ProviderConnection> _providers;
    private readonly ChatGroup? _group;
    private readonly bool _avatarOnly;
    private int _avatar;
    private string? _avatarPixels;
    private DialogueSource _activeSource = DialogueSource.Application;
    private DialogueSeat? _editingSeat;
    private bool _loadingSeat;
    private bool _loadingCoordinator;
    private bool _initializing = true;
    private CoordinatorConfig? _previousCoordinator;
    public GroupRequest? Result { get; private set; }

    public GroupEditorPanel(IReadOnlyList<AgentDefinition> agents, ChatGroup? group, int suggestedAvatar,
        IReadOnlyList<ProviderConnection>? providers = null, bool avatarOnly = false,
        ExternalAgentCatalogViewModel? externalAgents = null, IEnumerable<string>? existingGroupNames = null)
    {
        _agents = agents;
        _providers = providers ?? [];
        _group = group;
        _avatarOnly = avatarOnly;
        _externalAgents = externalAgents;
        InitializeComponent();
        NameField.TextChanged += (_, _) => ErrorText.Text = "";
        Folder.TextChanged += (_, _) => WorkspaceError.Text = "";
        CoordinatorLimit.TextChanged += (_, _) => CoordinatorError.Text = "";
        CoordinatorConnection.SelectionChanged += (_, _) => CoordinatorError.Text = "";
        SeatName.TextChanged += (_, _) => SeatError.Text = "";
        Engine.SelectionChanged += (_, _) => SeatError.Text = "";

        if (group is null && !avatarOnly)
        {
            MaxWidth = double.PositiveInfinity;
            Margin = new Thickness(0, 12, 0, 0);
            EditorFrame.Background = null;
            EditorFrame.BorderThickness = new Thickness(0);
            CloseButton.Visibility = Visibility.Collapsed;
            TitleLabel.ClearValue(FontSizeProperty);
            TitleLabel.SetResourceReference(StyleProperty, "PageTitle");
            SaveGroup.Content = "创建群聊";
        }
        TitleLabel.Text = avatarOnly ? "更换群头像" : group is null ? "创建群聊" : "群聊设置";
        AutomationProperties.SetName(this, TitleLabel.Text);
        NameField.Text = group?.Name ?? ChatGroup.NextDefaultName(existingGroupNames ?? []);
        Automatic.IsChecked = group?.AutoCollaborate ?? true;
        _avatar = group?.AvatarIndex ?? suggestedAvatar;
        _avatarPixels = group?.AvatarPixels;
        for (int i = 0; i < ChatGroup.AvatarCount; i++)
        {
            var index = i;
            var choice = new RadioButton
            {
                Content = new GroupAvatar { Index = index },
                ToolTip = GroupAvatar.NameOf(index),
                IsChecked = index == _avatar && _avatarPixels is null
            };
            AutomationProperties.SetName(choice, GroupAvatar.NameOf(index));
            choice.Checked += (_, _) =>
            {
                _avatar = index;
                _avatarPixels = null;
                ErrorText.Text = "";
                RefreshAvatarPreview();
            };
            Avatars.Children.Insert(index, choice);
        }
        RefreshAvatarPreview();

        if (avatarOnly)
        {
            NameField.IsReadOnly = true;
            ModeSwitcher.Visibility = WorkspaceSection.Visibility = CoordinatorPanel.Visibility =
                SeatPicker.Visibility = DialoguePanel.Visibility = StartOptions.Visibility = Visibility.Collapsed;
            MaxWidth = 650;
            MaxHeight = 252;
            _initializing = false;
            return;
        }

        ContextWindowCombo.ItemsSource = SeatParameterCatalog.ContextPresets;

        SetupCoordinator();
        SetupDiscovery();

        if (group?.DialogueWorkflow == true)
        {
            ModeSwitcher.Visibility = Visibility.Collapsed;
            SourcePill.Visibility = Visibility.Visible;
            var existingSource = group.Source ?? DialogueSource.Application;
            SourcePillText.Text = existingSource == DialogueSource.External ? "外部 Agent" : "应用内 Agent";
            ApplyMode(existingSource);
        }
        else if (group is not null)
        {
            // Legacy non-dialogue group opened for editing: allow upgrading or editing in Application/External mode
            ModeApplication.IsChecked = true;
            ApplyMode(DialogueSource.Application);
        }
        else
        {
            ModeApplication.IsChecked = true;
            ApplyMode(DialogueSource.Application);
        }

        _initializing = false;
        UpdateReadiness();
    }

    private void ChooseCustomAvatar_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择群头像",
            Filter = "头像图片 (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif",
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true) ImportCustomAvatar(picker.FileName);
    }

    private void ImportCustomAvatar(string path)
    {
        try
        {
            _avatarPixels = Services.GroupAvatarImage.Load(path);
            foreach (var choice in Avatars.Children.OfType<RadioButton>()) choice.IsChecked = false;
            ErrorText.Text = "";
            RefreshAvatarPreview();
        }
        catch (FormatException ex)
        {
            ErrorText.Text = ex is System.IO.FileFormatException ? "图片无法读取，请选择其他文件。" : ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            ErrorText.Text = "图片无法读取，请选择其他文件。";
        }
    }

    private void RefreshAvatarPreview()
    {
        bool selected = _avatarPixels is not null;
        CustomAvatarPreview.Pixels = _avatarPixels;
        CustomAvatarPreview.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        CustomAvatarPlus.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        CustomAvatarButton.SetResourceReference(BorderBrushProperty, selected ? "Accent" : "Divider");
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var next = ModeExternal.IsChecked == true ? DialogueSource.External : DialogueSource.Application;
        ClearErrors();
        ApplyMode(next);
        MoveSourceIndicator(animate: IsLoaded && ButtonPressFeedback.AllowsMotion);
    }

    private void SourceTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        // A scrollbar can appear during a switch. Preserve motion in that case,
        // but follow ordinary window resizes immediately.
        var destination = (double)SourceOffset.GetAnimationBaseValue(TranslateTransform.XProperty);
        bool sliding = Math.Abs(SourceOffset.X - destination) > 0.5;
        MoveSourceIndicator(sliding && ButtonPressFeedback.AllowsMotion);
    }

    private void MoveSourceIndicator(bool animate)
    {
        // Keep one glass surface behind both choices. Retarget from the current
        // rendered position if the user reverses the selection mid-slide.
        double target = ModeExternal.IsChecked == true ? SourceTrack.ColumnDefinitions[0].ActualWidth : 0;
        double from = SourceOffset.X;
        SourceOffset.X = target;
        DoubleAnimationUsingKeyFrames? slide = null;
        if (animate && Math.Abs(target - from) > 0.5)
        {
            var duration = TimeSpan.FromMilliseconds(250);
            slide = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
            slide.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            slide.KeyFrames.Add(new SplineDoubleKeyFrame(target, KeyTime.FromTimeSpan(duration), new KeySpline(.77, 0, .175, 1)));
        }
        SourceOffset.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void ApplyMode(DialogueSource source)
    {
        _activeSource = source;
        RebuildCoordinatorConnections();
        var prior = _previousCoordinator;
        PopulateCoordinatorParameters(prior?.ModelSource, prior?.Model, prior?.ReasoningEffort);
        PopulateDialogueEditor(source);
        UpdateReadiness();
    }

    private void PopulateDialogueEditor(DialogueSource source)
    {
        _editingSeat = null;
        SeatList.Items.Clear();
        FillEngines(Engine, source, "");
        if (string.IsNullOrEmpty(Folder.Text))
            Folder.Text = _group?.Workspace ?? "";

        if (_group?.DialogueWorkflow == true && (_group.Source ?? DialogueSource.Application) == source)
        {
            foreach (var id in _group.MemberIds)
                if (id != _group.CoordinatorId && _agents.FirstOrDefault(a => a.Id == id)?.Seat is { } seat) AddSeat(seat with { });
        }
        else if (source == DialogueSource.Application)
        {
            var enabled = _providers.Where(p => p.Enabled).ToList();
            var preferred = enabled.FirstOrDefault(p => p.Kind != ProviderKind.Demo)?.Id ?? (enabled.FirstOrDefault()?.Id ?? "demo");
            var templates = (_group is not null && !_group.DialogueWorkflow
                    ? _group.MemberIds.Where(id => id != _group.CoordinatorId).Select(id => _agents.FirstOrDefault(a => a.Id == id && a.Enabled)).OfType<AgentDefinition>()
                    : _agents.Where(a => a.Enabled && a.Seat is null && a.IsApplicationAgent))
                .Take(ChatGroup.MaxMembers).ToList();
            foreach (var a in templates)
            {
                var engine = enabled.Any(p => p.Id == a.ProviderId && p.Kind != ProviderKind.Demo) ? a.ProviderId : preferred;
                var stage = a.Role.Contains("规划") || a.Role.Contains("计划") ? DialogueStage.Plan :
                    a.Role.Contains("审") ? DialogueStage.Review : DialogueStage.Execute;
                AddSeat(new()
                {
                    Name = a.Name,
                    Engine = engine,
                    ModelSource = engine,
                    Model = engine == a.ProviderId && engine != "demo" ? a.ModelId : "",
                    ReasoningEffort = a.ReasoningEffort,
                    ContextWindow = a.ContextWindow,
                    Stage = stage,
                    Instructions = a.SystemPrompt
                });
            }
            if (SeatList.Items.Count == 0)
            {
                foreach (var stage in Enum.GetValues<DialogueStage>())
                    AddSeat(new() { Name = NextSeatName(), Engine = preferred, ModelSource = preferred, Stage = stage });
            }
        }
        else
        {
            var engine = PreferredExternalEngine();
            var entries = SeatParameterCatalog.ResolveEntries(engine, _providers, _externalAgents);
            var defaultEntry = entries.FirstOrDefault();
            foreach (var stage in Enum.GetValues<DialogueStage>())
            {
                AddSeat(new()
                {
                    Name = NextSeatName(),
                    Engine = engine,
                    ModelSource = defaultEntry?.SourceId ?? "",
                    Model = defaultEntry?.ModelId ?? "",
                    Stage = stage,
                    Permission = stage != DialogueStage.Execute ? "read-only" :
                        SeatEngines.IsTextCli(engine) ? SeatEngines.ReviewedTools : "workspace-write"
                });
            }
        }

        if (SeatList.Items.Count > 0) SeatList.SelectedIndex = 0;
    }

    private static ComboBoxItem Item(string name, string key) => new() { Content = name, Tag = key };
    private static string Value(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private static void Choose(ComboBox combo, string key) => combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, key));

    private string NextSeatName()
    {
        var names = SeatList.Items.Cast<ListBoxItem>().Select(i => ((DialogueSeat)i.Tag).Name).ToHashSet(StringComparer.Ordinal);
        return Enumerable.Range(1, ChatGroup.MaxMembers).Select(n => $"对话 {n}").First(name => !names.Contains(name));
    }

    private void AddSeat(DialogueSeat seat)
    {
        var row = new ListBoxItem { Tag = seat, ContentTemplate = (DataTemplate)SeatList.FindResource("SeatRowTemplate") };
        SeatList.Items.Add(row);
    }

    private DialogueStage SelectedStage => (DialogueStage)Math.Clamp(Stage.SelectedIndex, 0, 2);

    private void SeatFieldsChanged(object sender, RoutedEventArgs e)
    {
        if (sender == Permission || sender == NativeMode)
            UpdatePermissionHint(Permission, NativeMode, ModePanel);
        if (!_loadingSeat) UpdateReadiness();
    }

    private string ReadEditableCombo(ComboBox combo) =>
        (combo.SelectedItem as ParameterOption)?.Value ?? combo.Text?.Trim() ?? "";

    private void FlushSeat()
    {
        if (_editingSeat is null) return;
        _editingSeat.Name = SeatName.Text.Trim();
        _editingSeat.Engine = Value(Engine);
        if (_editingSeat.Engine != "dsh-desktop")
        {
            _editingSeat.DesktopSessionId = "";
            _editingSeat.DesktopSessionManaged = false;
            _editingSeat.DesktopModelProvider = "";
        }
        _editingSeat.ModelSource = (ModelSourceCombo.SelectedItem as ParameterOption)?.Value ?? "";
        _editingSeat.Model = ModelCombo.IsEnabled ? ReadEditableCombo(ModelCombo) : "";
        _editingSeat.ReasoningEffort = ReasoningCombo.IsEnabled ? ReadEditableCombo(ReasoningCombo) : "";
        _editingSeat.ContextWindow = ContextWindowPanel.Visibility == Visibility.Visible
            ? SeatParameterCatalog.ParseContextWindow(ReadEditableCombo(ContextWindowCombo))
            : null;
        _editingSeat.Stage = SelectedStage;
        _editingSeat.Permission = Value(Permission);
        _editingSeat.NativeMode = Value(Permission) == SeatEngines.NativeTools ? Value(NativeMode) : "";
        _editingSeat.Instructions = Instructions.Text.Trim();
    }

    private void SelectSeat(object sender, SelectionChangedEventArgs e)
    {
        FlushSeat();
        LoadSelectedSeat();
        UpdateReadiness();
    }

    private void LoadSelectedSeat()
    {
        _editingSeat = (SeatList.SelectedItem as ListBoxItem)?.Tag as DialogueSeat;
        if (_editingSeat is null) return;
        _loadingSeat = true;
        SeatName.Text = _editingSeat.Name;
        Choose(Engine, _editingSeat.Engine);
        Stage.SelectedIndex = (int)_editingSeat.Stage;
        Instructions.Text = _editingSeat.Instructions;
        ConfigureEngine(
            preferredSource: _editingSeat.ModelSource.Length > 0 ? _editingSeat.ModelSource : _editingSeat.DesktopModelProvider,
            preferredModel: _editingSeat.Model,
            preferredEffort: _editingSeat.ReasoningEffort,
            preferredContext: _editingSeat.ContextWindow);
        Choose(Permission, _editingSeat.Permission);
        if (Permission.SelectedIndex < 0 && Permission.Items.Count > 0) Permission.SelectedIndex = 0;
        _loadingSeat = false;
        UpdateModelWarning();
    }

    private void ChangeEngine(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSeat || Permission is null) return;
        var permission = Value(Permission);
        var nextEngine = Value(Engine);
        if (_editingSeat is not null && _editingSeat.Engine != nextEngine)
        {
            _editingSeat.Engine = nextEngine;
            _editingSeat.NativeMode = "";
            _editingSeat.ModelSource = "";
            _editingSeat.Model = "";
            _editingSeat.ReasoningEffort = "";
            _editingSeat.ContextWindow = null;
            _editingSeat.DesktopModelProvider = "";
            _editingSeat.DesktopSessionId = "";
            _editingSeat.DesktopSessionManaged = false;
        }
        _loadingSeat = true;
        ConfigureEngine(null, null, null, null);
        if (Permission.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, permission))) Choose(Permission, permission);
        _loadingSeat = false;
        UpdateModelWarning();
        UpdateReadiness();
    }

    private void ModelSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSeat) return;
        var engine = Value(Engine);
        var entries = SeatParameterCatalog.ResolveEntries(engine, _providers, _externalAgents);
        var sourceId = (ModelSourceCombo.SelectedItem as ParameterOption)?.Value ?? "";
        _loadingSeat = true;
        PopulateModelAndEffort(engine, entries, sourceId, preferredModel: null, preferredEffort: null, preferredContext: null);
        _loadingSeat = false;
        UpdateModelWarning();
        UpdateReadiness();
    }

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSeat) return;
        var engine = Value(Engine);
        var entries = SeatParameterCatalog.ResolveEntries(engine, _providers, _externalAgents);
        var sourceId = (ModelSourceCombo.SelectedItem as ParameterOption)?.Value ?? "";
        var modelId = (ModelCombo.SelectedItem as ParameterOption)?.Value ?? ModelCombo.Text?.Trim() ?? "";
        var currentEffort = (ReasoningCombo.SelectedItem as ParameterOption)?.Value ?? "";
        _loadingSeat = true;
        PopulateEffortAndContext(engine, entries, sourceId, modelId, currentEffort, SeatParameterCatalog.ParseContextWindow(ReadEditableCombo(ContextWindowCombo)));
        _loadingSeat = false;
        UpdateModelWarning();
        UpdateReadiness();
    }

    private static void UpdatePermissionHint(ComboBox permission, ComboBox mode, FrameworkElement panel)
    {
        if (permission is null || mode is null || panel is null) return;
        panel.Visibility = Value(permission) == SeatEngines.NativeTools && mode.Items.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        Explain(permission, (permission.SelectedItem as ComboBoxItem)?.ToolTip as string);
        Explain(mode, (mode.SelectedItem as ComboBoxItem)?.ToolTip as string ?? SeatParameterCatalog.ModeHint);
    }

    private void CoordinatorPermissionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdatePermissionHint(CoordinatorPermission, CoordinatorNativeMode, CoordinatorModePanel);

    private void ConfigurePermissions(string kind, ComboBox permission, ComboBox mode, FrameworkElement panel,
        string? preferredPermission, string? preferredMode)
    {
        static void Fill(ComboBox combo, IEnumerable<ParameterOption> options, string? selected)
        {
            combo.Items.Clear();
            foreach (var option in options)
            {
                var item = Item(option.Label, option.Value);
                Explain(item, option.Hint);
                combo.Items.Add(item);
            }
            if (selected is not null) Choose(combo, selected);
            if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
            combo.IsEnabled = combo.Items.Count > 1;
            ToolTipService.SetShowOnDisabled(combo, true);
        }
        Fill(permission, SeatParameterCatalog.Permissions(kind, SeatEngines.IsExternal(kind)), preferredPermission);
        Fill(mode, SeatParameterCatalog.NativeModes(kind, _externalAgents), preferredMode);
        UpdatePermissionHint(permission, mode, panel);
    }

    private void ConfigureEngine(string? preferredSource, string? preferredModel, string? preferredEffort, int? preferredContext)
    {
        var kind = Value(Engine);
        ConfigurePermissions(kind, Permission, NativeMode, ModePanel,
            _editingSeat?.Permission, _editingSeat?.Permission == SeatEngines.NativeTools ? _editingSeat.NativeMode : null);

        bool hasEngine = kind.Length > 0 && kind != "unavailable";
        var entries = SeatParameterCatalog.ResolveEntries(kind, _providers, _externalAgents);

        // If preferredModel has "provider/model" format and preferredSource is empty, split it
        if (string.IsNullOrWhiteSpace(preferredSource) && !string.IsNullOrWhiteSpace(preferredModel) && kind is "dsh" or "dsh-desktop")
        {
            int slash = preferredModel.IndexOf('/');
            if (slash > 0)
            {
                preferredSource = preferredModel[..slash];
                preferredModel = preferredModel[(slash + 1)..];
            }
        }

        var sources = SeatParameterCatalog.ResolveSources(entries, preferredSource, _externalAgents?.Find(kind)?.ActiveSourceId);
        ModelSourceCombo.ItemsSource = sources;
        bool isDemo = !_activeSource.Equals(DialogueSource.External) &&
                      _providers.FirstOrDefault(p => p.Id == kind)?.Kind == ProviderKind.Demo;
        EnableParameter(ModelSourceCombo, hasEngine && !isDemo && sources.Length > 0, hasEngine, isDemo, "该引擎未提供可选模型来源。");
        var chosenSource = sources.FirstOrDefault(s => string.Equals(s.Value, preferredSource, StringComparison.OrdinalIgnoreCase))
                           ?? sources.FirstOrDefault();
        ModelSourceCombo.SelectedItem = chosenSource;

        PopulateModelAndEffort(kind, entries, chosenSource?.Value ?? "", preferredModel, preferredEffort, preferredContext);
    }

    private void PopulateModelAndEffort(string kind, AgentModelEntry[] entries, string sourceId,
        string? preferredModel, string? preferredEffort, int? preferredContext)
    {
        bool hasEngine = kind.Length > 0 && kind != "unavailable";
        bool isDemo = !_activeSource.Equals(DialogueSource.External) &&
                      _providers.FirstOrDefault(p => p.Id == kind)?.Kind == ProviderKind.Demo;
        var models = SeatParameterCatalog.ResolveModels(entries, sourceId, preferredModel);
        ModelCombo.ItemsSource = models;
        EnableParameter(ModelCombo, hasEngine && !isDemo, hasEngine, isDemo, "该引擎使用固定模型。");

        var chosenModel = !string.IsNullOrWhiteSpace(preferredModel)
            ? models.FirstOrDefault(m => string.Equals(m.Value, preferredModel, StringComparison.OrdinalIgnoreCase))
            : models.FirstOrDefault();

        if (chosenModel is not null)
        {
            ModelCombo.SelectedItem = chosenModel;
            ModelCombo.Text = chosenModel.Value;
        }
        else
        {
            ModelCombo.SelectedItem = null;
            ModelCombo.Text = preferredModel ?? "";
        }

        PopulateEffortAndContext(kind, entries, sourceId, chosenModel?.Value ?? preferredModel ?? "", preferredEffort, preferredContext);
    }

    private void PopulateEffortAndContext(string kind, AgentModelEntry[] entries, string sourceId, string modelId,
        string? preferredEffort, int? preferredContext)
    {
        bool hasEngine = kind.Length > 0 && kind != "unavailable";
        bool isDemo = !_activeSource.Equals(DialogueSource.External) &&
                      _providers.FirstOrDefault(p => p.Id == kind)?.Kind == ProviderKind.Demo;

        var efforts = SeatParameterCatalog.ResolveEfforts(entries, sourceId, modelId, preferredEffort);
        ReasoningCombo.ItemsSource = efforts;
        ReasoningCombo.IsEditable = kind is "deveco" or "opencode";
        EnableParameter(ReasoningCombo, hasEngine && !isDemo && (efforts.Length > 1 || ReasoningCombo.IsEditable), hasEngine, isDemo, "当前模型没有可调的思考强度，将使用客户端默认值。");
        ReasoningCombo.SelectedItem = efforts.FirstOrDefault(x => string.Equals(x.Value, preferredEffort ?? "", StringComparison.OrdinalIgnoreCase))
                                      ?? efforts.FirstOrDefault();

        bool showContext = hasEngine && SeatParameterCatalog.SupportsCustomContext(kind, entries, sourceId, modelId, _providers);
        ContextWindowPanel.Visibility = showContext ? Visibility.Visible : Visibility.Collapsed;
        ReasoningPanel.Margin = showContext ? new Thickness(0, 0, 8, 0) : new Thickness(0);
        ModelColumnsGrid.Columns = showContext ? 4 : 3;

        if (showContext)
        {
            var text = preferredContext?.ToString() ?? "";
            var preset = SeatParameterCatalog.ContextPresets.FirstOrDefault(p => p.Value == text);
            ContextWindowCombo.SelectedItem = preset;
            ContextWindowCombo.Text = preset?.Label ?? text;
        }
        else
        {
            ContextWindowCombo.SelectedIndex = 0;
            ContextWindowCombo.Text = "";
        }
    }

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        var chosen = Services.NativeDialogs.SelectFolder(Folder.Text);
        if (!string.IsNullOrWhiteSpace(chosen)) Folder.Text = chosen;
    }

    private void AddSeat_Click(object sender, RoutedEventArgs e)
    {
        if (SeatList.Items.Count >= ChatGroup.MaxMembers) { ShowFieldError(SeatError, "每个群聊最多 16 个对话席位。", SeatList); return; }
        FlushSeat();
        var fallback = _activeSource == DialogueSource.External
            ? ExternalEngineAvailable(_editingSeat?.Engine) ? _editingSeat!.Engine : PreferredExternalEngine()
            : _providers.FirstOrDefault(p => p.Enabled && p.Kind != ProviderKind.Demo)?.Id ?? "demo";
        if (fallback.Length == 0) { ShowFieldError(SeatError, "未找到可用引擎，请刷新本机 Agent。", SeatList); return; }
        var entries = SeatParameterCatalog.ResolveEntries(fallback, _providers, _externalAgents);
        var defaultEntry = entries.FirstOrDefault();
        var seat = new DialogueSeat
        {
            Name = NextSeatName(),
            Engine = fallback,
            ModelSource = defaultEntry?.SourceId ?? "",
            Model = defaultEntry?.ModelId ?? "",
            Permission = SeatEngines.IsTextCli(fallback) ? SeatEngines.ReviewedTools : _activeSource == DialogueSource.External ? "workspace-write" : "official"
        };
        AddSeat(seat);
        SeatList.SelectedIndex = SeatList.Items.Count - 1;
        SeatError.Text = "";
    }

    private void RemoveSeat_Click(object sender, RoutedEventArgs e)
    {
        if (SeatList.Items.Count <= 1 || SeatList.SelectedIndex < 0) return;
        int idx = SeatList.SelectedIndex;
        SeatList.Items.RemoveAt(idx);
        _editingSeat = null;
        SeatList.SelectedIndex = Math.Min(idx, SeatList.Items.Count - 1);
        UpdateReadiness();
    }

    private void CloseEditor(object sender, RoutedEventArgs e) => Close();

    private void ClearErrors() =>
        ErrorText.Text = WorkspaceError.Text = CoordinatorError.Text = SeatError.Text = "";

    private void ShowFieldError(TextBlock hint, string message, FrameworkElement field)
    {
        hint.Text = message;
        field.Focus();
        // The hint was collapsed. Scroll after layout has measured its text.
        Dispatcher.InvokeAsync(() => hint.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEnabled || !IsVisible || sender != SaveGroup) return;
        ClearErrors();
        if (string.IsNullOrWhiteSpace(NameField.Text)) { ShowFieldError(ErrorText, "请填写群聊名称。", NameField); return; }
        if (_avatarOnly)
        {
            Result = new(NameField.Text.Trim(), [], _group?.Id, Automatic.IsChecked == true, _avatar, AvatarPixels: _avatarPixels);
            Close();
            return;
        }
        if (!ReadCoordinator(out var coordinator)) return;

        FlushSeat();
        var seats = SeatList.Items.Cast<ListBoxItem>().Select(i => (DialogueSeat)i.Tag).ToList();
        int unnamed = seats.FindIndex(s => string.IsNullOrWhiteSpace(s.Name));
        if (unnamed >= 0)
        {
            SeatList.SelectedIndex = unnamed;
            ShowFieldError(SeatError, "请填写席位名称。", SeatName);
            return;
        }
        if (_activeSource == DialogueSource.External && seats.Any(s => !ExternalEngineAvailable(s.Engine) &&
            !_agents.Any(a => a.SeatGroupId == _group?.Id && a.Id == s.Id && a.Seat?.Engine == s.Engine)))
        { ShowFieldError(SeatError, "外部 Agent 尚未就绪，请刷新或切换引擎。", SeatList); return; }
        var boundDesktop = seats.Where(s => s.Engine == "dsh-desktop" && s.DesktopSessionId.Length > 0).ToList();
        if (boundDesktop.Select(s => s.DesktopSessionId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != boundDesktop.Count)
        { ShowFieldError(SeatError, "同一段 DSH 会话只能绑定一个席位。", SeatList); return; }
        if (seats.Any(s => !SeatParameterCatalog.IsActiveSource(_externalAgents, s.Engine, s.ModelSource)) ||
            coordinator is not null && !SeatParameterCatalog.IsActiveSource(_externalAgents, coordinator.Connection, coordinator.ModelSource))
        {
            ShowFieldError(SeatError, "请先在原客户端激活所选来源并刷新，或选择当前生效的来源。", SeatList);
            return;
        }
        var folder = Folder.Text.Trim();
        bool needsFolder = _activeSource == DialogueSource.External || SeatEngines.IsExternal(coordinator?.Connection ?? _previousCoordinator?.Connection)
            || seats.Any(SeatEngines.UsesReviewedTools) || (coordinator ?? _previousCoordinator)?.Permission == SeatEngines.ReviewedTools;
        if ((needsFolder && folder.Length == 0) || (folder.Length > 0 && !Directory.Exists(folder)))
        {
            ShowFieldError(WorkspaceError, folder.Length == 0 ? "缺少共享工作目录。" : "工作目录不存在。", Folder);
            return;
        }
        bool realWorkflow = _activeSource == DialogueSource.External || seats.Any(s => s.Engine != "demo");
        if (realWorkflow && _group?.CoordinatorId is null && coordinator is null)
        {
            ShowFieldError(CoordinatorError, "请选择主控引擎。", CoordinatorConnection);
            return;
        }
        Result = new(NameField.Text.Trim(), [], _group?.Id, Automatic.IsChecked == true, _avatar, seats, folder, _activeSource, _avatarPixels, coordinator);
        if (DataContext is GroupCreationPageViewModel page)
        {
            IsEnabled = false;
            try
            {
                if (!await page.Shell.CreateGroupAsync(Result)) return;
            }
            finally { IsEnabled = true; }
        }
        Close();
    }

    internal void FocusCoordinator()
    {
        Dispatcher.BeginInvoke(() =>
        {
            CoordinatorPanel.BringIntoView();
            CoordinatorConnection.Focus();
        });
    }

    internal void SelectExternalForCapture(string engine, string workspace)
    {
        ModeExternal.IsChecked = true;
        Folder.Text = workspace;
        Choose(CoordinatorConnection, engine);
        if (SeatList.Items.Count > 1) SeatList.SelectedIndex = 1;
        Choose(Engine, engine);
    }

    private void SetupCoordinator()
    {
        var previous = _agents.FirstOrDefault(a => a.Id == _group?.CoordinatorId);
        if (previous is not null)
        {
            var seat = previous.Seat;
            _previousCoordinator = new(
                seat?.Engine ?? previous.ProviderId, seat?.Model ?? previous.ModelId,
                _group!.CoordinatorRequestLimit, seat?.ModelSource ?? previous.ProviderId,
                seat?.ReasoningEffort ?? previous.ReasoningEffort, seat?.Permission ?? "official", seat?.NativeMode ?? "");
        }
        CoordinatorLimit.Text = (_previousCoordinator?.RequestLimit ?? 6).ToString();

        CoordinatorConnection.SelectionChanged += (_, _) =>
        {
            if (_loadingCoordinator) return;
            PopulateCoordinatorParameters(null, null, null);
        };
        CoordinatorSource.SelectionChanged += (_, _) =>
        {
            if (_loadingCoordinator) return;
            var sourceId = (CoordinatorSource.SelectedItem as ParameterOption)?.Value ?? "";
            PopulateCoordinatorModelAndEffort(Value(CoordinatorConnection), sourceId, null, null);
        };
        CoordinatorModel.SelectionChanged += (_, _) =>
        {
            if (_loadingCoordinator) return;
            var conn = Value(CoordinatorConnection);
            var sourceId = (CoordinatorSource.SelectedItem as ParameterOption)?.Value ?? "";
            var modelId = (CoordinatorModel.SelectedItem as ParameterOption)?.Value ?? CoordinatorModel.Text?.Trim() ?? "";
            var entries = SeatParameterCatalog.ResolveEntries(conn, _providers, _externalAgents);
            var efforts = SeatParameterCatalog.ResolveEfforts(entries, sourceId, modelId, null);
            _loadingCoordinator = true;
            CoordinatorEffort.ItemsSource = efforts;
            CoordinatorEffort.SelectedIndex = 0;
            EnableParameter(CoordinatorEffort, CoordinatorModel.IsEnabled && (efforts.Length > 1 || CoordinatorEffort.IsEditable),
                conn.Length > 0, conn.Length > 0 && !CoordinatorModel.IsEnabled, "当前模型没有可调的思考强度，将使用客户端默认值。");
            _loadingCoordinator = false;
        };
    }

    private void RebuildCoordinatorConnections()
    {
        _loadingCoordinator = true;
        try
        {
            var selected = Value(CoordinatorConnection);
            FillEngines(CoordinatorConnection, _activeSource, selected.Length > 0 ? selected : _previousCoordinator?.Connection ?? "");
        }
        finally { _loadingCoordinator = false; }
    }

    private static void Explain(Control control, string? hint)
    {
        control.ToolTip = hint;
        System.Windows.Automation.AutomationProperties.SetHelpText(control, hint ?? "");
        ToolTipService.SetShowOnDisabled(control, true);
        ToolTipService.SetInitialShowDelay(control, 530);
        ToolTipService.SetBetweenShowDelay(control, 0);
        ToolTipService.SetShowDuration(control, 12000);
    }

    private static void EnableParameter(ComboBox field, bool enabled, bool hasEngine, bool demo, string reason)
    {
        field.IsEnabled = enabled;
        Explain(field, enabled ? null : !hasEngine ? "请先选择可用的引擎。" :
            demo ? "离线演示使用固定模型，不支持修改此参数。" : reason);
    }

    private void FillEngines(ComboBox combo, DialogueSource source, string selected)
    {
        bool external = source == DialogueSource.External;
        bool coordinator = combo == CoordinatorConnection;
        combo.Items.Clear();
        if (coordinator) combo.Items.Add(Item("无", ""));
        foreach (var option in SeatParameterCatalog.Engines(external, _providers, _externalAgents))
        {
            var item = Item(option.Label, option.Value);
            if (external)
            {
                item.IsEnabled = option.Enabled;
                Explain(item, option.Hint);
            }
            combo.Items.Add(item);
        }

        // Keep old assignments visible on a different machine without routing them to a new engine.
        IEnumerable<string> existing = coordinator ? [selected] :
            _agents.Where(a => _group is not null && a.SeatGroupId == _group.Id && a.Id != _group.CoordinatorId && a.Enabled)
                .Select(a => a.Seat?.Engine ?? a.ProviderId);
        foreach (var id in existing.Where(id => id.Length > 0).Distinct())
        {
            if (combo.Items.OfType<ComboBoxItem>().Any(i => Equals(i.Tag, id))) continue;
            if (_group is null || (!coordinator && external != SeatEngines.IsExternal(id))) continue;
            bool available = SeatEngines.IsExternal(id) ? ExternalEngineAvailable(id) : _providers.Any(p => p.Enabled && p.Id == id);
            string name = _providers.FirstOrDefault(p => p.Id == id)?.Name ?? SeatEngines.DisplayName(id);
            var prior = Item(name, id);
            prior.IsEnabled = available;
            Explain(prior, SeatEngines.IsExternal(id) ? SeatParameterCatalog.EngineHint(id, EngineStatus(id))
                : available ? null : "原模型连接已停用或已移除。请先在模型连接中启用，或改选其他连接。");
            combo.Items.Add(prior);
        }
        Choose(combo, selected);
        if (coordinator && combo.SelectedIndex < 0) combo.SelectedIndex = 0;
        if (external && !combo.Items.OfType<ComboBoxItem>().Any(i => i.Tag is string { Length: > 0 }))
            Explain(combo, _externalAgents?.IsRefreshing == true ? "正在检测本机 Agent，请稍候。" : "未检测到本机 Agent。安装客户端后点击刷新。");
        else Explain(combo, null);
    }

    private void PopulateCoordinatorParameters(string? preferredSource, string? preferredModel, string? preferredEffort)
    {
        _loadingCoordinator = true;
        var conn = Value(CoordinatorConnection);
        bool active = conn.Length > 0;
        CoordinatorPermissionRow.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        var prior = _previousCoordinator?.Connection == conn ? _previousCoordinator : null;
        ConfigurePermissions(conn, CoordinatorPermission, CoordinatorNativeMode, CoordinatorModePanel,
            prior?.Permission, prior?.NativeMode);
        bool isDemo = !SeatParameterCatalog.IsExternalEngine(conn) &&
                      _providers.FirstOrDefault(p => p.Id == conn)?.Kind == ProviderKind.Demo;
        var entries = SeatParameterCatalog.ResolveEntries(conn, _providers, _externalAgents);
        var sources = SeatParameterCatalog.ResolveSources(entries, preferredSource, _externalAgents?.Find(conn)?.ActiveSourceId);
        CoordinatorSource.ItemsSource = sources;
        EnableParameter(CoordinatorSource, active && !isDemo && sources.Length > 0, active, isDemo, "该引擎未提供可选模型来源。");
        var chosenSource = sources.FirstOrDefault(s => string.Equals(s.Value, preferredSource, StringComparison.OrdinalIgnoreCase))
                           ?? sources.FirstOrDefault();
        CoordinatorSource.SelectedItem = chosenSource;
        PopulateCoordinatorModelAndEffort(conn, chosenSource?.Value ?? "", preferredModel, preferredEffort);
        _loadingCoordinator = false;
    }

    private void PopulateCoordinatorModelAndEffort(string conn, string sourceId, string? preferredModel, string? preferredEffort)
    {
        bool active = conn.Length > 0;
        bool isDemo = !SeatParameterCatalog.IsExternalEngine(conn) &&
                      _providers.FirstOrDefault(p => p.Id == conn)?.Kind == ProviderKind.Demo;
        var entries = SeatParameterCatalog.ResolveEntries(conn, _providers, _externalAgents);
        var models = SeatParameterCatalog.ResolveModels(entries, sourceId, preferredModel);
        CoordinatorModel.ItemsSource = models;
        EnableParameter(CoordinatorModel, active && !isDemo, active, isDemo, "该引擎使用固定模型。");
        var chosenModel = !string.IsNullOrWhiteSpace(preferredModel)
            ? models.FirstOrDefault(m => string.Equals(m.Value, preferredModel, StringComparison.OrdinalIgnoreCase))
            : models.FirstOrDefault();
        if (chosenModel is not null)
        {
            CoordinatorModel.SelectedItem = chosenModel;
            CoordinatorModel.Text = chosenModel.Value;
        }
        else
        {
            CoordinatorModel.SelectedItem = null;
            CoordinatorModel.Text = preferredModel ?? "";
        }

        var efforts = SeatParameterCatalog.ResolveEfforts(entries, sourceId, chosenModel?.Value ?? preferredModel ?? "", preferredEffort);
        CoordinatorEffort.ItemsSource = efforts;
        CoordinatorEffort.IsEditable = conn is "deveco" or "opencode";
        EnableParameter(CoordinatorEffort, active && !isDemo && (efforts.Length > 1 || CoordinatorEffort.IsEditable), active, isDemo, "当前模型没有可调的思考强度，将使用客户端默认值。");
        CoordinatorEffort.SelectedItem = efforts.FirstOrDefault(e => string.Equals(e.Value, preferredEffort ?? "", StringComparison.OrdinalIgnoreCase))
                                         ?? efforts.FirstOrDefault();
    }

    private bool ReadCoordinator(out CoordinatorConfig? result)
    {
        result = null;
        if (_avatarOnly) return true;
        var engine = Value(CoordinatorConnection);
        if (engine.Length == 0)
        {
            if (_previousCoordinator is null) return true;
            ShowFieldError(CoordinatorError, "群聊需要保留主控席，请选择主控引擎。", CoordinatorConnection);
            return false;
        }
        if (SeatEngines.IsExternal(engine) && !ExternalEngineAvailable(engine) && engine != _previousCoordinator?.Connection)
        {
            ShowFieldError(CoordinatorError, "请重新选择本机可用的主控引擎。", CoordinatorConnection);
            return false;
        }
        if (!int.TryParse(CoordinatorLimit.Text, out var limit) || limit is < 3 or > 24)
        {
            ShowFieldError(CoordinatorError, "主控请求上限需为 3–24 次。", CoordinatorLimit);
            return false;
        }
        var modelSource = (CoordinatorSource.SelectedItem as ParameterOption)?.Value ?? "";
        var model = CoordinatorModel.IsEnabled ? ReadEditableCombo(CoordinatorModel) : "";
        var effort = CoordinatorEffort.IsEnabled ? ReadEditableCombo(CoordinatorEffort) : "";
        var current = new CoordinatorConfig(engine, model, limit, modelSource, effort, Value(CoordinatorPermission),
            Value(CoordinatorPermission) == SeatEngines.NativeTools ? Value(CoordinatorNativeMode) : "");
        if (current != _previousCoordinator || _group?.Workspace != Folder.Text.Trim()) result = current;
        return true;
    }
}
