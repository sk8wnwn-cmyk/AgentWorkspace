using static AgentWorkspace.Desktop.Tests.WpfTestHost;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.Controls;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Desktop.Views;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.Input;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed partial class DesktopApprovalBarTests
{
    [Fact]
    public void TaskDeliveryPanel_LoadsHistoricalDetailAndIgnoresLateResponseAfterSwitchOrClose()
    {
        RunOnWpfSta(_ =>
        {
            var groupA = new ChatGroup { Id = "hist-a", Name = "历史群 A" };
            var groupB = new ChatGroup { Id = "hist-b", Name = "历史群 B" };
            var agent = new AgentDefinition { Id = "exec-hist", Name = "执行助手", Role = "执行" };
            var client = new ApprovalClient(new(new() { Groups = [groupA, groupB], Agents = [agent] }, [], [], false));
            var tempRoot = Path.Combine(Path.GetTempPath(), "AgentWorkspace-tests", Guid.NewGuid().ToString("N"));
            using var shell = new ShellViewModel(client, tempRoot);
            shell.InitializeAsync().GetAwaiter().GetResult();
            TestHistoricalDeliveryDrawer(client, shell);
        });
    }

    [Fact]
    public void WorkspaceLightTracksExecutionWithReducedMotionAndNoStaleGroupTint()
    {
        RunOnWpfSta(app =>
        {
            Services.ThemeService.Apply("Light", animate: false, reduceMotion: true);
            var group = new ChatGroup();
            var quiet = new ChatGroup();
            var run = new CollaborationRun { GroupId = group.Id, Status = RunStatus.Running };
            group.ActiveRunId = run.Id;
            var state = new WorkspaceState { Groups = [group, quiet], Runs = [run] };
            state.Settings.ReduceMotion = true;
            var client = new ApprovalClient(new(state, [], [], false));
            using var shell = new ShellViewModel(client, Path.Combine(Path.GetTempPath(), "AgentWorkspace-tests", Guid.NewGuid().ToString("N")));
            shell.InitializeAsync().GetAwaiter().GetResult();
            var backdrop = new WorkspaceBackdrop { DataContext = shell };
            var window = new Window { Content = backdrop, Width = 220, Height = 160, ShowInTaskbar = false };
            window.Show();
            try
            {
                Layout(backdrop);
                var aura = Assert.IsType<Effects.HomeAuroraEffect>(backdrop.FindName("Aura"));
                Assert.Equal(1d, aura.Heat);
                shell.SelectedGroup = quiet;
                Assert.Equal(0d, aura.Heat);
                shell.SelectedGroup = group;
                Assert.Equal(1d, aura.Heat);
                run.DesktopApprovalSinceUtc = DateTimeOffset.UtcNow;
                shell.RefreshAsync().GetAwaiter().GetResult();
                Assert.Equal(0d, aura.Heat);
                run.DesktopApprovalSinceUtc = null;
                foreach (var status in Enum.GetValues<RunStatus>())
                {
                    run.Status = status;
                    shell.RefreshAsync().GetAwaiter().GetResult();
                    Assert.Equal(status == RunStatus.Running ? 1d : 0d, aura.Heat);
                }
                run.Status = RunStatus.Running;
                shell.CurrentPage = shell.HomePage;
                Assert.Equal(1d, aura.Heat);
                shell.IsConnected = false;
                Assert.Equal(0d, aura.Heat);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void ApprovalExpandsBetweenErrorAndComposerAndSubmitsDisplayedRequest()
    {
        RunOnWpfSta(TestBar);
    }

    [Fact]
    public void FlatPlansKeepOriginalIdsAndFeedbackAlignment()
    {
        RunOnWpfSta(_ =>
        {
            var review = new WorkflowReview("run", "task", 1, true, true, true, []);
            review.AddOptions("new", ["第一种方案"]);
            var panel = new WorkflowDecisionPanel(review, (_, _, _) => Task.CompletedTask);
            Assert.Equal(Visibility.Collapsed, ((ComboBox)panel.FindName("Options")).Visibility);
            review.AddOptions("old", ["第一种方案", "备选方案"]);
            panel = new WorkflowDecisionPanel(review, (_, _, _) => Task.CompletedTask);
            var options = (ComboBox)panel.FindName("Options");
            Assert.Equal(2, options.Items.Count);
            options.SelectedIndex = 1;
            Assert.Equal("old", review.SelectedVersionId);
            Assert.Equal(1, review.SelectedOption);
            var feedback = (TextBox)panel.FindName("Feedback");
            Assert.Equal(VerticalAlignment.Top, feedback.VerticalContentAlignment);
            feedback.Text = "调整交付";
            Assert.False(((Button)panel.FindName("Confirm")).IsEnabled);
            Assert.Equal("更新方案", ((Button)panel.FindName("Revise")).Content);
        });
    }

    private static void TestBar(System.Windows.Application app)
    {
        var task = new WorkTask { Stage = DialogueStage.Execute, Status = WorkStatus.Running, ExecutionId = "turn" };
        var group = new ChatGroup { Name = "英语网页协作组" };
        var run = new CollaborationRun { GroupId = group.Id, Tasks = [task], Status = RunStatus.Pausing, StatusReason = "正在暂停" };
        group.ActiveRunId = run.Id;
        var prompt = new DesktopApprovalPrompt("turn", "执行席", new("request", "DSH 工具", "", """
            {"command":"python verify.py","justification":"在后台浏览器中验收本地网页，并记录截图。","sandbox_permissions":"danger-full-access"}
            """, true));
        var client = new ApprovalClient(new(new() { Groups = [group], Runs = [run] }, [], [], false, 1, prompt));
        using var shell = new ShellViewModel(client, Path.Combine(Path.GetTempPath(), "AgentWorkspace-tests", Guid.NewGuid().ToString("N")));
        shell.InitializeAsync().GetAwaiter().GetResult();
        shell.OpenGroupCommand.Execute(group);
        shell.RefreshAsync().GetAwaiter().GetResult();
        var view = new ChatView { DataContext = shell.ChatPage, Background = (Brush)app.FindResource("Surface") };
        var window = new Window { Content = view, Width = 760, Height = 570, ShowInTaskbar = false };
        window.Show();
        try
        {
            Layout(view);
            var bar = Assert.Single(Visuals<DesktopApprovalBar>(view));
            var expander = Visuals<Expander>(bar).First();
            var composer = (FrameworkElement)view.FindName("Composer");
            var error = (FrameworkElement)view.FindName("ReasonContainer");
            Assert.True(error.IsVisible);
            Assert.Equal("正在暂停", shell.RunReason);
            Assert.False(expander.IsExpanded);
            for (int i = 1; i <= 8; i++)
            {
                var point = new ActivityPoint(new RunLogEntry { Category = i % 2 == 0 ? "工具" : "派发" }, i);
                shell.Activity.Points.Add(point);
                shell.Activity.RecentPoints.Add(point);
            }
            Layout(view);
            var operations = (ActivityRail)view.FindName("Operations");
            var all = (Button)operations.FindName("AllOperations");
            Assert.True(all.IsVisible);
            var railTop = Top(all, view);
            var composerTop = Top(composer, view);
            SaveEvidence(view, "AW_RAIL_CLOSED");
            var collapsedHeight = bar.ActualHeight;
            expander.IsExpanded = true;
            Layout(view);
            SaveEvidence(view, "AW_RAIL_OPEN");
            Assert.InRange(Math.Abs(Top(all, view) - railTop), 0, 1);
            Assert.InRange(Math.Abs(Top(composer, view) - composerTop), 0, 1);
            Assert.True(bar.TranslatePoint(new Point(bar.ActualWidth, 0), view).X <= operations.TranslatePoint(new Point(), view).X);
            Assert.True(bar.ActualHeight > collapsedHeight);
            Assert.True(Bottom(error, view) <= Top(bar, view));
            Assert.True(Bottom(bar, view) <= Top(composer, view));
            Assert.False(shell.HasDecision);
            var allow = Visuals<Button>(bar).Single(b => Equals(b.Content, "允许一次"));
            var reject = Visuals<Button>(bar).Single(b => Equals(b.Content, "拒绝"));
            Assert.True(allow.IsEnabled);
            Assert.True(reject.IsEnabled);
            SaveEvidence(view);
            Assert.False(allow.Command.CanExecute(prompt with { ExecutionId = "stale-turn" }));
            var incomplete = prompt with { Approval = prompt.Approval with { Id = "another-request", CanApprove = false } };
            client.Snapshot = client.Snapshot with { DesktopApproval = incomplete };
            shell.RefreshAsync().GetAwaiter().GetResult();
            Layout(view);
            Assert.False(expander.IsExpanded);
            Assert.False(shell.ApproveToolCommand.CanExecute(prompt));
            Assert.False(shell.ApproveToolCommand.CanExecute(incomplete));
            Assert.True(shell.RejectToolCommand.CanExecute(incomplete));
            Execute(shell.RejectToolCommand, incomplete);
            Assert.Equal(new DesktopApprovalDecision("turn", "another-request", false), client.Submitted);
            client.Snapshot = client.Snapshot with { DesktopApproval = prompt };
            shell.RefreshAsync().GetAwaiter().GetResult();
            Execute(shell.ApproveToolCommand, prompt);
            Assert.Equal(new DesktopApprovalDecision("turn", "request", true), client.Submitted);
            Assert.Null(shell.ToolApproval);
            var write = new DesktopApprovalPrompt("turn", "CCHaha", new("workspace:example", "write", "用以下内容替换现有文件。", """
                {"path":"D:/Example/index.html","sandbox_permissions":"workspace-write","content":"<h1>离线练习</h1>"}
                """, true));
            client.Snapshot = client.Snapshot with { DesktopApproval = write };
            shell.RefreshAsync().GetAwaiter().GetResult();
            Layout(view);
            Assert.True(expander.IsExpanded);
            Assert.Contains("CCHaha", shell.ToolApproval!.Summary);
            Assert.Contains(Visuals<TextBox>(bar), box => box.IsVisible && box.Text == "<h1>离线练习</h1>");
            SaveEvidence(view, "AW_REVIEW_SCREENSHOT");
            window.Width = 1080;
            window.Height = 780;
            shell.Draft = "验收时保留这条草稿";
            Layout(view);
            var inputRail = (FrameworkElement)view.FindName("InputRail");
            Assert.False(inputRail.IsVisible);
            Assert.True(all.IsVisible);
            var rightTop = Top(all, view);
            var dockTop = Top(composer, view);
            SaveEvidence(view, "AW_RAIL_WIDE");
            expander.IsExpanded = false;
            Layout(view);
            Assert.False(inputRail.IsVisible);
            Assert.InRange(Math.Abs(Top(all, view) - rightTop), 0, 1);
            Assert.InRange(Math.Abs(Top(composer, view) - dockTop), 0, 1);
            SaveEvidence(view, "AW_RAIL_WIDE_CLOSED");
            Execute(shell.ApproveToolCommand, write);
            Layout(view);
            Assert.InRange(Math.Abs(Top(all, view) - rightTop), 0, 1);
            shell.Draft = "";
            window.Width = 760;
            window.Height = 570;
            Layout(view);
            Assert.Equal(new DesktopApprovalDecision("turn", "workspace:example", true), client.Submitted);
            client.Snapshot = client.Snapshot with { DesktopApproval = null };
            TestGroupProgress(client, shell, view, task, group, run);
            TestRunningLamp(shell, view, run);
            task.Status = WorkStatus.Interrupted;
            task.Dispatch = new(ExternalDispatchState.PossiblySent, run.Generation);
            task.ToolArtifactIds = ["art-compact"];
            run.Status = RunStatus.Interrupted;
            client.Snapshot = client.Snapshot with { State = client.Snapshot.State with { Artifacts = [new ArtifactRecord { Id = "art-compact", RunId = run.Id, TaskId = task.Id, Name = "index.html" }] } };
            shell.RefreshAsync().GetAwaiter().GetResult();
            Layout(view);
            Assert.True(shell.CanRetryInterrupted);
            Assert.Equal("交付 1", shell.DeliveryCompactLabel);
            Assert.Equal(Visibility.Visible, ((Button)view.FindName("DeliveryDetailsButton")).Visibility);
            Assert.Equal(Visibility.Visible, ((Button)view.FindName("RetryInterruptedButton")).Visibility);
            run.Status = RunStatus.Completed;
            shell.RefreshAsync().GetAwaiter().GetResult();
            TestModeSlider(shell, view);
            TestChatSearch(client, shell, view, group);
            TestExternalAgentDiscovery(window);
            TestCustomAvatar(window);
            TestGroupLibrary(client, shell, window);
            TestHistoricalDeliveryDrawer(client, shell);
        }
        finally { window.Close(); }
    }

    private static void TestRunningLamp(ShellViewModel shell, ChatView view, CollaborationRun run)
    {
        run.Status = RunStatus.Running;
        run.StatusReason = "";
        shell.RefreshAsync().GetAwaiter().GetResult();
        var signal = Assert.Single(Visuals<TrafficSignal>(view));
        Layout(view);
        Assert.Equal(WorkflowSignal.Running, signal.Signal);
        var lights = Visuals<System.Windows.Shapes.Ellipse>(signal).ToArray();
        var halo = lights[2];
        var lamp = lights[3];
        Assert.Equal(1, lamp.Opacity);
        SaveEvidence(view, "AGENTWORKSPACE_LAMP_LOW");
        if (SystemParameters.ClientAreaAnimation)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (halo.Opacity < 0.75 && watch.ElapsedMilliseconds < 1400)
            {
                Thread.Sleep(20);
                Layout(view);
            }
            Assert.InRange(halo.Opacity, 0.75, 0.91);
            SaveEvidence(view, "AGENTWORKSPACE_LAMP_HIGH");
        }
        signal.SetCurrentValue(TrafficSignal.ReduceMotionProperty, true);
        Assert.False(halo.HasAnimatedProperties);
        Assert.Equal(1, lamp.Opacity);
        signal.SetCurrentValue(TrafficSignal.ReduceMotionProperty, false);
    }

    private static void TestChatSearch(ApprovalClient client, ShellViewModel shell, ChatView view, ChatGroup group)
    {
        var older = new ChatMessage { Id = "history-hit", GroupId = group.Id, Content = "上周的验收记录", Kind = MessageKind.User };
        client.History = [older];
        shell.Draft = "这条草稿还可以继续编辑";
        shell.SearchCommand.Execute(null);
        Layout(view);
        var panel = Assert.Single(Visuals<GroupSearchPanel>(view));
        Assert.True(((TextBox)view.FindName("Composer")).IsEnabled);
        var input = (TextBox)panel.FindName("Query");
        view.Dispatcher.Invoke(() =>
        {
            input.Text = "未匹配的关键词";
            input.Text = "验收记录";
        }, DispatcherPriority.Input);
        var results = (ListBox)panel.FindName("Results");
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (results.Items.Count == 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
            Layout(view);
        }
        Assert.Single(results.Items.Cast<object>());
        var hit = Assert.Single(Visuals<Button>(results), b => Equals(b.ToolTip, "在群聊中定位这条消息"));
        hit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout(view);
        Assert.True(shell.Messages.Single(row => row.Id == older.Id).IsAnchorSelected);
        Assert.Equal("这条草稿还可以继续编辑", ((TextBox)view.FindName("Composer")).Text);
        SaveEvidence(view, "AGENTWORKSPACE_SEARCH_SCREENSHOT");
        shell.Inspection = null;
        Layout(view);
        Assert.Empty(Visuals<GroupSearchPanel>(view));
    }

    private static void HostPanel(WorkspacePanel panel, Window owner)
    {
        var original = owner.Content;
        owner.Content = panel;
        panel.Closed += (_, _) => owner.Content = original;
    }

    [Fact]
    public void LocalAgentArtworkKeepsOneLayerAndCentersAtBothSizes()
    {
        RunOnWpfSta(_ =>
        {
            var grid = new StackPanel { Background = Brushes.White, Orientation = Orientation.Vertical };
            foreach (var color in new[] { Brushes.White, Brushes.Black })
            {
                var row = new StackPanel { Background = color, Orientation = Orientation.Horizontal };
                grid.Children.Add(row);
                foreach (var id in new[] { "codex", "dsh", "claude-haha", "workbuddy", "workbuddy-ai", "deveco", "antigravity", "qoder-cn", "zcode", "doubao" })
                {
                    var brand = AgentIdentity.BrandFor(id);
                    Assert.NotEqual(AgentBrand.Initial, brand);
                    row.Children.Add(new AgentAvatar { Identity = new(brand, "?", "#FFFFFF", ""), Width = color == Brushes.White ? 48 : 32, Height = color == Brushes.White ? 48 : 32, Margin = new Thickness(color == Brushes.White ? 9 : 17) });
                }
            }
            grid.Measure(new Size(660, 132));
            grid.Arrange(new Rect(0, 0, 660, 132));
            Layout(grid);
            foreach (var avatar in Visuals<AgentAvatar>(grid))
                if (avatar.Identity?.Brand != AgentBrand.Codex && ((Image)avatar.FindName("BrandImage")).Source is not null)
                    Assert.Null(((Border)avatar.FindName("Tile")).Background);
            SaveEvidence(grid, "AW_BRANDS");
        });
    }

    private static void TestExternalAgentDiscovery(Window owner)
    {
        var client = new ApprovalClient(new(new(), [], [], false))
        {
            AgentCatalog = new(new(DateTimeOffset.UtcNow, [new("codex", ExternalAgentAvailability.NeedsLogin), new("dsh", ExternalAgentAvailability.Missing)]))
        };
        using var catalog = new ExternalAgentCatalogViewModel(client);
        catalog.InitializeAsync().GetAwaiter().GetResult();
        var editor = new GroupEditorPanel([], null, 1, externalAgents: catalog, existingGroupNames: ["新的群聊", "新的群聊-01", "新的群聊-02"]);
        HostPanel(editor, owner);
        try
        {
            Layout(editor);
            Assert.Equal("新的群聊-03", ((TextBox)editor.FindName("NameField")).Text);
            Assert.Null(editor.FindName("ModeClassic"));
            Assert.Null(editor.FindName("EngineDiscovery"));
            Assert.True(((RadioButton)editor.FindName("ModeApplication")).IsChecked);

            var refreshBtn = (Button)editor.FindName("RefreshAgentsButton");
            Assert.Same(catalog.RefreshCommand, refreshBtn.Command);
            Assert.Equal(new[] { "engines.initialize" }, client.CatalogRequests);

            ((RadioButton)editor.FindName("ModeExternal")).IsChecked = true;
            Layout(editor);

            foreach (var key in new[] { "CoordinatorConnection", "Engine" })
            {
                var disabled = ((ComboBox)editor.FindName(key)).Items.OfType<ComboBoxItem>().Single(i => Equals("codex", i.Tag));
                Assert.False(disabled.IsEnabled);
                Assert.True(ToolTipService.GetShowOnDisabled(disabled));
                Assert.Contains("登录", Assert.IsType<string>(disabled.ToolTip));
            }
            var dshEfforts = new AgentReasoningOption[] { new("off", "关闭 (off)"), new("low", "低 (low)"), new("high", "高 (high)"), new("max", "最高 (max)") };
            client.AgentCatalog = new(new(DateTimeOffset.UtcNow,
            [
                new("claude-haha", ExternalAgentAvailability.CliDetected, PermissionModes: ["plan", "acceptEdits", "default"]),
                new("workbuddy", ExternalAgentAvailability.CliDetected, ["auto", "glm-5.1"],
                    [new("workbuddy", "客户端清单", false, "auto", "auto"), new("workbuddy", "客户端清单", false, "glm-5.1", "glm-5.1")]),
                new("workbuddy-ai", ExternalAgentAvailability.CliDetected, ["fast-model"],
                    [new("workbuddy-ai", "客户端档位", false, "fast-model", "fast-model")], ["default", "plan", "auto"]),
                new("codex", ExternalAgentAvailability.Available, ["gpt-6.2-sol"],
                    [new("openai", "官方账号登录", true, "gpt-6.2-sol", "GPT-6.2-Sol", [new("low", "低 (low)"), new("high", "高 (high)")], "high", 272000, true)]),
                new("dsh", ExternalAgentAvailability.Available, ["deepseek-flash", "deepseek-v4-pro"],
                    [new("deepseek-account", "官方账号登录", true, "deepseek-flash", "DeepSeek-V4.1-Flash", dshEfforts, "high", null, false),
                     new("deepseek-account", "官方账号登录", true, "deepseek-v4-pro", "DeepSeek-V4-Pro", dshEfforts, "high", null, false)])
            ]));
            catalog.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Layout(editor);
            SaveEvidence(editor, "AGENTWORKSPACE_GROUP_AGENT_COPY_SCREENSHOT");

            var engines = (ComboBox)editor.FindName("Engine");
            var coordinator = (ComboBox)editor.FindName("CoordinatorConnection");
            Assert.Equal(engines.Items.OfType<ComboBoxItem>().Where(i => i.IsEnabled).Select(i => i.Tag),
                coordinator.Items.OfType<ComboBoxItem>().Where(i => i.IsEnabled && i.Tag is string { Length: > 0 }).Select(i => i.Tag));
            Assert.Contains(coordinator.Items.OfType<ComboBoxItem>(), i => Equals(i.Tag, "codex") && i.IsEnabled);
            var seats = (ListBox)editor.FindName("SeatList");
            seats.SelectedIndex = 1;
            Layout(editor);
            Assert.Equal("dsh", ((ComboBoxItem)engines.SelectedItem).Tag);
            Assert.Equal("DeepSeek Harness", ((ComboBoxItem)engines.SelectedItem).Content);
            Assert.Equal("deepseek-account", ((ParameterOption)((ComboBox)editor.FindName("ModelSourceCombo")).SelectedItem).Value);
            Assert.Equal("deepseek-flash", ((ComboBox)editor.FindName("ModelCombo")).Text);
            Assert.Equal(Visibility.Collapsed, ((StackPanel)editor.FindName("ContextWindowPanel")).Visibility);
            Assert.Equal("workspace-write", ((ComboBoxItem)((ComboBox)editor.FindName("Permission")).SelectedItem).Tag);

            // Switch to Codex -> 4th column (ContextWindowPanel) becomes visible!
            engines.SelectedItem = engines.Items.OfType<ComboBoxItem>().Single(i => Equals(i.Tag, "codex"));
            Layout(editor);
            Assert.Equal("openai", ((ParameterOption)((ComboBox)editor.FindName("ModelSourceCombo")).SelectedItem).Value);
            Assert.Equal("gpt-6.2-sol", ((ComboBox)editor.FindName("ModelCombo")).Text);
            Assert.Equal(Visibility.Visible, ((StackPanel)editor.FindName("ContextWindowPanel")).Visibility);
            Assert.Equal("创建群聊", ((Button)editor.FindName("SaveGroup")).Content);
            Assert.False(((Button)editor.FindName("SaveGroup")).IsDefault);
            Assert.Equal("WorkBuddy", engines.Items.OfType<ComboBoxItem>().Single(i => Equals("workbuddy", i.Tag)).Content);
            seats.SelectedIndex = 1;
            foreach (var (id, model) in new[] { ("workbuddy", "glm-5.1"), ("workbuddy-ai", "fast-model") })
            {
                coordinator.SelectedItem = coordinator.Items.OfType<ComboBoxItem>().Single(i => Equals(id, i.Tag));
                engines.SelectedItem = engines.Items.OfType<ComboBoxItem>().Single(i => Equals(id, i.Tag));
                Layout(editor);
                foreach (var combo in new[] { "CoordinatorModel", "ModelCombo" })
                    Assert.Contains(((ComboBox)editor.FindName(combo)).Items.OfType<ParameterOption>(), item => item.Value == model);
            }
            engines.SelectedItem = engines.Items.OfType<ComboBoxItem>().Single(i => Equals("claude-haha", i.Tag));
            Layout(editor);
            var permissions = (ComboBox)editor.FindName("Permission");
            Assert.True(permissions.IsEnabled);
            Assert.Contains(permissions.Items.OfType<ComboBoxItem>(), i => Equals(SeatEngines.ReviewedTools, i.Tag));
            ((ComboBox)editor.FindName("Stage")).SelectedIndex = 2;
            Assert.True(permissions.IsEnabled);
            foreach (var choices in new[] { permissions, (ComboBox)editor.FindName("CoordinatorPermission") })
            {
                Assert.True(choices.IsEnabled);
                Assert.Contains(choices.Items.OfType<ComboBoxItem>(), i => Equals(i.Tag, SeatEngines.ReviewedTools));
                Assert.Contains(choices.Items.OfType<ComboBoxItem>(), i => Equals(i.Tag, "read-only"));
                choices.SelectedItem = choices.Items.OfType<ComboBoxItem>().Single(i => Equals(i.Tag, SeatEngines.NativeTools));
                Assert.Contains("客户端", choices.ToolTip?.ToString());
            }
            foreach (var key in new[] { "NativeMode", "CoordinatorNativeMode" })
            {
                var mode = (ComboBox)editor.FindName(key);
                Assert.True(mode.IsVisible);
                mode.SelectedItem = mode.Items.OfType<ComboBoxItem>().Single(i => Equals("plan", i.Tag));
                Assert.Equal("计划模式", ((ComboBoxItem)mode.SelectedItem).Content);
                Assert.Contains("规划", mode.ToolTip?.ToString());
            }
            catalog.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Layout(editor);
            foreach (var key in new[] { "NativeMode", "CoordinatorNativeMode" })
                Assert.Equal("plan", ((ComboBoxItem)((ComboBox)editor.FindName(key)).SelectedItem).Tag);
        }
        finally { editor.Close(); }
        var reopened = new GroupEditorPanel([], null, 2, externalAgents: catalog);
        HostPanel(reopened, owner);
        try
        {
            Layout(reopened);
            Assert.Equal("新的群聊", ((TextBox)reopened.FindName("NameField")).Text);
            Assert.Equal(new[] { "engines.initialize", "engines.refresh", "engines.quota", "engines.refresh", "engines.quota" }, client.CatalogRequests);
            Assert.Contains("5 小时已用 20% · 剩余 80%", catalog.CodexLimit);
            Assert.Contains("周已用 100% · 剩余 0%", catalog.CodexLimit);
            Assert.Contains("余额 0 credits", catalog.CodexLimit);
            Assert.Equal("", ExternalAgentCatalogViewModel.FormatQuota(new([])));
            Assert.Contains("余额 8 credits", MessageModel.Receipt(new(null, null, 10, [], new(8, "credits"))));
        }
        finally { reopened.Close(); }
    }

    private static void TestGroupLibrary(ApprovalClient client, ShellViewModel shell, Window owner)
    {
        var archived = new ChatGroup { Name = "资料整理", Archived = true };
        var trashed = new ChatGroup { Name = "旧版排版试验", Archived = true, TrashedUtc = DateTimeOffset.Now };
        var project = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "AgentWorkspace.DrawerTests", Guid.NewGuid().ToString("N"))).FullName;
        var projectFile = Path.Combine(project, "result.txt");
        File.WriteAllText(projectFile, "group file drawer fixture");
        client.GroupLocations = [new("项目工作目录", project, CanDelete: true), new("项目交付文件", projectFile, true, true)];
        client.Snapshot.State.Groups.AddRange([archived, trashed]);
        shell.Notice = "";
        shell.RefreshAsync().GetAwaiter().GetResult();
        Assert.Equal([trashed.Id, archived.Id], shell.HiddenGroups.Select(g => g.Id));
        Assert.DoesNotContain(shell.Groups, g => g.Archived);
        var previous = owner.Content;
        var previousPage = shell.CurrentPage;
        shell.NavigateCommand.Execute("library");
        Assert.Same(shell.GroupLibraryPage, shell.CurrentPage);
        Assert.Equal("library", shell.CurrentNavigation);
        var library = new GroupLibraryView { DataContext = shell.CurrentPage };
        owner.Content = library;
        try
        {
            Layout(library);
            var visibleButtons = Visuals<Button>(library).Where(b => b.IsVisible).ToList();
            Assert.Equal(2, visibleButtons.Count(b => Equals(b.Content, "恢复")));
            Assert.Equal(archived.Id, Assert.IsType<ChatGroup>(Assert.Single(visibleButtons, b => Equals(b.Content, "移入回收站")).CommandParameter).Id);
            var purge = Assert.Single(visibleButtons.OfType<GroupDeleteButton>());
            Assert.Equal(trashed.Id, Assert.IsType<ChatGroup>(purge.CommandParameter).Id);
            purge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(library);
            Assert.True(purge.IsArmed);
            Assert.Equal("确定删除", AutomationProperties.GetName(purge));
            Assert.Null(client.GroupPurged);
            Assert.Single(Visuals<Button>(library), b => b.IsVisible && Equals(b.Content, "取消"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(purge.IsArmed);
            Assert.Null(client.GroupPurged);
            Assert.DoesNotContain(visibleButtons, b => Equals(b.Content, "关闭"));
            var content = (FrameworkElement)library.Content;
            SaveEvidence(library, "AGENTWORKSPACE_GROUP_TRASH_SCREENSHOT",
                new Size(content.ActualWidth + content.Margin.Left + content.Margin.Right,
                    content.ActualHeight + content.Margin.Top + content.Margin.Bottom));

            var toggle = Visuals<ToggleButton>(library).First(b => b.IsVisible && b.Name == "FilesToggle");
            toggle.IsChecked = true;
            Layout(library);
            var drawer = Assert.Single(Visuals<GroupFilesDrawer>(library), d => d.IsVisible);
            var delete = Visuals<Button>(drawer).First(b => AutomationProperties.GetName(b) == "删除此文件或目录" && b.IsVisible);
            delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(library);
            var confirm = Assert.Single(Visuals<Button>(drawer), b => b.IsVisible && Equals(b.Content, "确认删除"));
            SaveEvidence(library, "AGENTWORKSPACE_GROUP_FILE_DRAWER_SCREENSHOT",
                new Size(content.ActualWidth + content.Margin.Left + content.Margin.Right,
                    content.ActualHeight + content.Margin.Top + content.Margin.Bottom));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(library);
            Assert.Equal(new GroupFileDeleteRequest(trashed.Id, project), client.GroupFileDeleted);
            Assert.DoesNotContain(owner.OwnedWindows.OfType<Window>(), w => w.Title.StartsWith("群文件位置", StringComparison.Ordinal));

            client.Snapshot = client.Snapshot with { PendingGroupFileCleanup = 1 };
            shell.RefreshAsync().GetAwaiter().GetResult();
            Layout(library);
            Assert.Contains(Visuals<Button>(library), b => b.IsVisible && Equals(b.Content, "重试清理"));
            purge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            purge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new GroupPurgeRequest(trashed.Id, trashed.Name), client.GroupPurged);
        }
        finally
        {
            owner.Content = previous;
            shell.CurrentPage = previousPage;
            File.Delete(projectFile);
            Directory.Delete(project);
        }
    }

    private static void TestCustomAvatar(Window owner)
    {
        var source = Path.Combine(Path.GetTempPath(), $"agent-workspace-avatar-{Guid.NewGuid():N}.png");
        var moved = source + ".renamed";
        try
        {
            var bytes = new byte[80 * 40 * 4];
            for (int y = 0; y < 40; y++)
            for (int x = 0; x < 80; x++)
            {
                int index = (y * 80 + x) * 4;
                bytes[index] = (byte)(x < 20 || x >= 60 ? 220 : 80);
                bytes[index + 1] = (byte)(x >= 20 && x < 60 ? 151 : 74);
                bytes[index + 2] = (byte)(x >= 20 && x < 60 ? 18 : 120);
            }
            var bitmap = BitmapSource.Create(80, 40, 96, 96, PixelFormats.Bgr32, null, bytes, 80 * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(source)) encoder.Save(file);
            var group = new ChatGroup { Name = "头像验收群", AvatarIndex = 1 };
            var editor = new GroupEditorPanel([], group, 1, avatarOnly: true);
            var import = typeof(GroupEditorPanel).GetMethod("ImportCustomAvatar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            import.Invoke(editor, [source]);
            var preview = (AgentWorkspace.Desktop.Controls.GroupAvatar)editor.FindName("CustomAvatarPreview");
            Assert.Equal(ChatGroup.AvatarImageEncodedLength, preview.Pixels?.Length);
            var encoded = preview.Pixels!;
            import.Invoke(editor, [moved]);
            Assert.NotEmpty(((TextBlock)editor.FindName("ErrorText")).Text);
            Assert.Equal(encoded, preview.Pixels);
            import.Invoke(editor, [source]);
            AcceptAvatar(owner, editor, "AGENTWORKSPACE_AVATAR_SCREENSHOT");
            Assert.Equal(encoded, editor.Result!.AvatarPixels);

            File.Move(source, moved);
            group.AvatarPixels = editor.Result.AvatarPixels;
            var reopened = new GroupEditorPanel([], group, group.AvatarIndex, avatarOnly: true);
            Assert.Equal(encoded, ((AgentWorkspace.Desktop.Controls.GroupAvatar)reopened.FindName("CustomAvatarPreview")).Pixels);
            ((Panel)reopened.FindName("Avatars")).Children.OfType<RadioButton>().First().IsChecked = true;
            AcceptAvatar(owner, reopened);
            Assert.Null(reopened.Result!.AvatarPixels);
            Assert.Equal(0, reopened.Result.AvatarIndex);
        }
        finally
        {
            File.Delete(source);
            File.Delete(moved);
        }
    }

    private static void AcceptAvatar(Window owner, GroupEditorPanel editor, string? screenshot = null)
    {
        HostPanel(editor, owner);
        Layout(editor);
        if (screenshot is not null) SaveEvidence(editor, screenshot);
        ((Button)editor.FindName("SaveGroup")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.NotNull(editor.Result);
    }

    private static void TestModeSlider(ShellViewModel shell, ChatView view)
    {
        var task = (RadioButton)view.FindName("TaskInputMode");
        var discussion = (RadioButton)view.FindName("DiscussionInputMode");
        var indicator = (Border)view.FindName("ModeIndicator");
        var offset = (TranslateTransform)indicator.RenderTransform;
        var composer = (TextBox)view.FindName("Composer");
        shell.SendMode = InputMode.NewTask;
        shell.Draft = "切换模式时保留这段草稿";
        Layout(view);
        Assert.Equal(0, offset.X);
        Assert.Equal(task.ActualWidth, discussion.ActualWidth, 1);
        SaveEvidence(view, "AGENTWORKSPACE_MODE_BEFORE");

        // Simulate the pointer intent without using global Windows input on a locked desktop.
        var pointer = typeof(ChatView).GetField("_pointerModeChoice", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        pointer.SetValue(view, discussion);
        shell.IsDiscussion = true;
        var samples = new List<double>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            Layout(view);
            samples.Add(offset.X);
            Thread.Sleep(7);
        }
        while (watch.ElapsedMilliseconds < 750 && Math.Abs(task.ActualWidth - offset.X) >= 0.01);
        Assert.Equal(task.ActualWidth, offset.X, 1);
        if (SystemParameters.ClientAreaAnimation)
            Assert.Contains(samples, x => x > 1 && x < task.ActualWidth - 1);
        Assert.Equal("切换模式时保留这段草稿", composer.Text);
        Assert.Equal("发送消息", shell.SendLabel);
        discussion.Focus();
        Layout(view);
        foreach (var option in new[] { task, discussion })
        {
            var face = Assert.IsType<Border>(VisualTreeHelper.GetChild(option, 0));
            Assert.Equal(new Thickness(0), face.BorderThickness);
            Assert.NotNull(option.FocusVisualStyle);
        }
        SaveEvidence(view, "AGENTWORKSPACE_MODE_AFTER");
        if (Environment.GetEnvironmentVariable("AGENTWORKSPACE_MODE_SAMPLES") is { } path)
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { target = task.ActualWidth, samples, windowsMotion = SystemParameters.ClientAreaAnimation }));

        shell.State.Settings.ReduceMotion = true;
        pointer.SetValue(view, task);
        shell.IsTaskMode = true;
        Layout(view);
        Assert.Equal(0, offset.X);
        Assert.False(offset.HasAnimatedProperties);
    }

    private static void TestGroupProgress(ApprovalClient client, ShellViewModel shell, ChatView view, WorkTask task, ChatGroup group, CollaborationRun run)
    {
        run.Status = RunStatus.Running;
        run.StatusReason = "";
        var executor = new AgentDefinition { Name = "执行席", Role = "执行", Seat = new() { Engine = "dsh", Stage = DialogueStage.Execute } };
        var reviewer = new AgentDefinition { Name = "审查席", Role = "审查", Seat = new() { Engine = "codex", Stage = DialogueStage.Review } };
        group.MemberIds = [executor.Id, reviewer.Id];
        client.Snapshot = client.Snapshot with { State = client.Snapshot.State with { Agents = [executor, reviewer] } };
        var card = new ChatMessage
        {
            Id = "turn", GroupId = group.Id, RunId = run.Id, TaskId = task.Id, SenderId = executor.Id, SenderName = "执行席", Initial = "执",
            Kind = MessageKind.Execution, Content = "执行与交付", ModelId = "gpt-5.4",
            Activity = new(DialogueStage.Execute, "输出中", true, [new("write", "写入文件", "已完成", "work.txt")])
        };
        client.Preview = [new("turn", "已生成工作文件，正在检查。")];
        client.Snapshot = client.Snapshot with { Messages = [card] };
        shell.RefreshAsync().GetAwaiter().GetResult();
        Layout(view);
        var row = Assert.Single(shell.Messages);
        bool HasRenderedPreview() => Visuals<AgentWorkspace.Desktop.Controls.MessageText>(view).Any(t =>
            t.IsVisible && new System.Windows.Documents.TextRange(t.Document.ContentStart, t.Document.ContentEnd).Text.Contains(client.Preview[0].Text));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!HasRenderedPreview() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(15);
            Layout(view);
        }
        Assert.Equal(client.Preview[0].Text, row.LiveOutput);
        Assert.True(HasRenderedPreview());
        var expander = Assert.Single(Visuals<Expander>(view), e => e.IsVisible);
        Assert.False(expander.IsExpanded);
        expander.IsExpanded = true;
        Layout(view);
        Assert.Contains(Visuals<TextBox>(expander), t => t.IsVisible && t.Text == "work.txt");
        SaveEvidence(view, "AGENTWORKSPACE_PROGRESS_SCREENSHOT");

        var stopped = card with { Activity = card.Activity! with { Status = "执行失败", Active = false, Error = "验收失败，找不到交付文件。" } };
        run.Status = RunStatus.Interrupted;
        run.StatusReason = stopped.Activity!.Error;
        client.Snapshot = client.Snapshot with { Messages = [stopped] };
        shell.RefreshAsync().GetAwaiter().GetResult();
        Layout(view);
        Assert.Same(row, Assert.Single(shell.Messages));
        Assert.True(expander.IsExpanded);
        Assert.Empty(row.LiveOutput);
        Assert.Contains(Visuals<TextBox>(expander), t => t.IsVisible && t.Text == "验收失败，找不到交付文件。");
        SaveEvidence(view, "AGENTWORKSPACE_PROGRESS_ERROR_SCREENSHOT");

        run.Status = RunStatus.Completed;
        run.StatusReason = "";
        var complete = card with { Activity = card.Activity! with { Status = "已交付", Active = false } };
        var reply = card with { Id = "final", Kind = MessageKind.Agent, Content = "已完成页面调整，**键盘操作**和窄屏布局已核对。", Activity = null, ArtifactId = "file",
            ModelId = "deepseek-flash", Usage = new(6962, 73, 7035, [new(0.012m, "USD")]) };
        client.Snapshot = client.Snapshot with { Messages = [complete, reply] };
        shell.RefreshAsync().GetAwaiter().GetResult();
        shell.RefreshAsync().GetAwaiter().GetResult();
        Layout(view);
        Assert.Same(row, Assert.Single(shell.Messages));
        Assert.True(row.ContainsId(reply.Id));
        Assert.True(row.ContainsId(card.Id));
        Assert.Equal(reply.Content, row.MarkdownBody);
        Assert.Equal(reply.ArtifactId, row.ArtifactId);
        Assert.True(expander.IsExpanded);
        Assert.False(row.Streaming);
        Assert.Equal("flash", row.Model?.Label);
        Assert.NotNull(row.Model?.Glyph);
        Assert.Contains("0.012 USD", row.Receipt);
        Assert.Contains(Visuals<TextBlock>(view), t => t.IsVisible && t.Text == row.Receipt);
        expander.IsExpanded = false;
        Layout(view);
        SaveEvidence(view, "AW_CHAT_POLISH");
        var members = (Button)view.FindName("MembersButton");
        var feed = (TranslateTransform)view.FindName("FeedShift");
        var lane = (ColumnDefinition)view.FindName("DrawerLane");
        var previousMotion = shell.State.Settings.ReduceMotion;
        shell.State.Settings.ReduceMotion = false;
        void ToggleMembers() => members.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ToggleMembers();
        Assert.True(lane.Width.Value > 0);
        if (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast) Assert.True(feed.HasAnimatedProperties);
        ToggleMembers();
        Assert.Equal(0, lane.Width.Value);
        shell.State.Settings.ReduceMotion = true;
        ToggleMembers();
        Layout(view);
        Assert.False(feed.HasAnimatedProperties);
        Assert.Equal(0, feed.X);
        Assert.Equal(2, shell.Members.Count);
        Assert.All(shell.Members, member => Assert.Equal("#4DBA87", member.StatusDot));
        SaveEvidence(view, "AW_CHAT_MEMBERS");
        ToggleMembers();
        Assert.Equal(0, lane.Width.Value);
        shell.State.Settings.ReduceMotion = previousMotion;
        shell.QuoteCommand.Execute(row);
        Assert.Equal(reply.Id, shell.QuotedMessage?.Id);
        shell.ClearQuoteCommand.Execute(null);
        var handoff = new ChatMessage { Id = "handoff", GroupId = group.Id, RunId = run.Id, Kind = MessageKind.System, Content = "执行席 → 审查席 · 审核实际交付" };
        var review = reply with { Id = "review", TaskId = null, SenderId = reviewer.Id, SenderName = reviewer.Name, Content = "已核对交付。", ModelId = "gpt-5.4",
            ArtifactId = null, Usage = new(125, 35, 160, []) };
        client.Snapshot = client.Snapshot with { Messages = [complete, reply, handoff, review] };
        shell.RefreshAsync().GetAwaiter().GetResult();
        Layout(view);
        Assert.True(shell.Messages.Last().ShowAccountQuota);
        Assert.Contains(Visuals<TextBlock>(view), b => b.IsVisible && b.Text.Contains("账号 · 5 小时已用 20%"));
        SaveEvidence(view, "AW_CHAT_QUOTA");
    }

    private static void TestHistoricalDeliveryDrawer(ApprovalClient client, ShellViewModel shell)
    {
        var groupA = new ChatGroup { Id = "hist-a", Name = "历史群 A" };
        var groupB = new ChatGroup { Id = "hist-b", Name = "历史群 B" };
        var agent = new AgentDefinition { Id = "exec-hist", Name = "执行助手", Role = "执行" };
        client.Snapshot = new(new() { Groups = [groupA, groupB], Agents = [agent] }, [], [], false);
        shell.RefreshAsync().GetAwaiter().GetResult();
        shell.OpenGroupCommand.Execute(groupA);
        shell.RefreshAsync().GetAwaiter().GetResult();

        var host = new Window { Width = 420, Height = 500, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        try
        {
            // 1. Late response arriving after switching groups is ignored.
            var staleTcs = new TaskCompletionSource<RunDetailView?>();
            client.RunDetailHandler = _ => staleTcs.Task;
            var req1 = new ChatInspection(groupA, RunId: "stale-run");
            shell.Inspection = req1;
            var panel1 = new TaskDeliveryPanel(shell, req1, _ => { });
            host.Content = panel1;
            host.Show();
            Layout(panel1);

            shell.OpenGroupCommand.Execute(groupB);
            shell.RefreshAsync().GetAwaiter().GetResult();
            staleTcs.SetResult(new RunDetailView(
                new CollaborationRun { Id = "stale-run", GroupId = groupA.Id, Goal = "切群后的迟到结果", Status = RunStatus.Completed }, []));
            Layout(panel1);
            Assert.NotEqual("切群后的迟到结果", ((TextBlock)panel1.FindName("Goal")!).Text);

            // 2. Valid response for earliest run outside snapshot renders goal, task, and overflow artifact.
            shell.OpenGroupCommand.Execute(groupA);
            shell.RefreshAsync().GetAwaiter().GetResult();
            var validDetail = new RunDetailView(
                new CollaborationRun
                {
                    Id = "earliest-run-21",
                    GroupId = groupA.Id,
                    Goal = "第 1 轮历史交付目标",
                    Status = RunStatus.Completed,
                    Tasks = [new WorkTask { Id = "task-21", Title = "执行与交付", AgentId = agent.Id, Status = WorkStatus.Succeeded, ToolArtifactIds = ["art-101"] }]
                },
                [new ArtifactRecord { Id = "art-101", RunId = "earliest-run-21", TaskId = "task-21", Name = "earliest-result.txt" }]);
            client.RunDetailHandler = q =>
            {
                Assert.Equal(groupA.Id, q.GroupId);
                Assert.Equal("earliest-run-21", q.RunId);
                return Task.FromResult<RunDetailView?>(validDetail);
            };
            var req2 = new ChatInspection(groupA, RunId: "earliest-run-21", TaskId: "task-21");
            shell.Inspection = req2;
            var panel2 = new TaskDeliveryPanel(shell, req2, _ => { });
            host.Content = panel2;
            Layout(panel2);

            Assert.Equal("第 1 轮历史交付目标", ((TextBlock)panel2.FindName("Goal")!).Text);
            Assert.Contains("交付文件 1", ((TextBlock)panel2.FindName("Summary")!).Text);
            Assert.Single(((ItemsControl)panel2.FindName("Tasks")!).Items.Cast<object>());
        }
        finally
        {
            client.RunDetailHandler = null;
            host.Close();
        }
    }

    [Fact]
    public void NoticesRetainNewMessagesWhenPreviousFadeCompletes()
    {
        RunOnWpfSta(_ =>
        {
            var bubble = new FloatingNotice { Child = new TextBlock { Text = "提示" } };
            var window = new Window { Width = 200, Height = 100, Content = bubble, ShowInTaskbar = false, ShowActivated = false };
            window.Show();
            try
            {
                void Pump()
                {
                    var until = DateTime.UtcNow.AddMilliseconds(340);
                    while (DateTime.UtcNow < until) { Thread.Sleep(12); Layout(window); }
                }
                bubble.Message = "第一条";
                Pump();
                Assert.Equal(Visibility.Visible, bubble.Visibility);
                bubble.Message = "";
                Assert.False(bubble.IsHitTestVisible);
                bubble.Message = "第二条";
                Pump();
                Assert.Equal("第二条", bubble.DisplayText);
                Assert.True(bubble.IsVisible);
                bubble.Message = "";
                Pump();
                Assert.Equal(Visibility.Collapsed, bubble.Visibility);
                Assert.Empty(bubble.DisplayText);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void GlassPreviewUpdatesMaterialAndPreservesText()
    {
        RunOnWpfSta(app =>
        {
            if (SystemParameters.HighContrast) return;
            Services.ThemeService.Apply("WarmDark", transparency: AppSettings.DefaultGlassTransparency);
            var rail = Assert.IsType<LinearGradientBrush>(app.Resources["GlassRail"]);
            var text = Assert.IsType<SolidColorBrush>(app.Resources["Text"]).Color;
            var alpha = rail.GradientStops[0].Color.A;
            try
            {
                Services.ThemeService.PreviewGlass(100);
                Assert.Equal(0, rail.GradientStops[0].Color.A);
                Assert.Equal(text, ((SolidColorBrush)app.Resources["Text"]).Color);
                Assert.True(((LinearGradientBrush)app.Resources["GlassPopup"]).GradientStops[0].Color.A > 200);
                Services.ThemeService.PreviewGlass(0);
                Assert.Equal(255, rail.GradientStops[0].Color.A);
            }
            finally { Services.ThemeService.PreviewGlass(AppSettings.DefaultGlassTransparency); }
            Assert.Equal(alpha, rail.GradientStops[0].Color.A);
        });
    }

    [Fact]
    public void PrismPalettesAccentsAndBudgetVial_UpdateResourcesAndTelemetryCleanly()
    {
        RunOnWpfSta(app =>
        {
            foreach (var theme in new[] { "Light", "Alabaster", "Dark", "WarmDark" })
            {
                foreach (var accent in new[] { "Cobalt", "Iris", "Emerald", "Amber", "Graphite" })
                {
                    Services.ThemeService.Apply(theme, animate: false, reduceMotion: true, accentTone: accent);
                    Assert.IsType<SolidColorBrush>(app.Resources["Surface"]);
                    Assert.IsType<SolidColorBrush>(app.Resources["Chrome"]);
                    Assert.IsType<SolidColorBrush>(app.Resources["AccentFill"]);
                    Assert.IsType<LinearGradientBrush>(app.Resources["FacetBorder"]);
                    Assert.InRange(Assert.IsType<double>(app.Resources["GlassRimStrength"]), 0.25, 0.9);
                    var face = Assert.IsType<SolidColorBrush>(app.Resources["GlassFace"]);
                    Assert.InRange((int)face.Color.A, 1, 52);
                    if (!SystemParameters.HighContrast)
                    {
                        var logo = Assert.IsAssignableFrom<BitmapSource>(app.Resources["HomeLogoImage"]);
                        var pixel = new byte[4];
                        logo.CopyPixels(new Int32Rect(logo.PixelWidth / 2, logo.PixelHeight / 8, 1, 1), pixel, 4, 0);
                        Assert.Equal(face.Color.A, pixel[3]);
                        var rail = Assert.IsType<LinearGradientBrush>(app.Resources["GlassRail"]);
                        Assert.All(rail.GradientStops, stop => Assert.InRange((int)stop.Color.A, 1, 180));
                    }
                    foreach (string key in new[] { "GlassPanel", "GlassComposer", "GlassSelected", "GlassRail", "GlassEdge", "GlassCaption", "GlassStroke", "GlassPrimary", "GlassFocus", "GlassField", "GlassPopup", "GlassPress" })
                        Assert.IsAssignableFrom<Brush>(app.Resources[key]);
                    if (!SystemParameters.HighContrast)
                    {
                        var nav = Assert.IsType<LinearGradientBrush>(app.Resources["GlassNav"]);
                        Assert.All(nav.GradientStops, stop => Assert.InRange((int)stop.Color.A, 1, 140));
                    }
                    var rose = Assert.IsType<Color>(app.Resources["HomeAuroraRose"]);
                    Assert.True(rose.R > rose.G && rose.R > rose.B);
                }
            }

            Services.ThemeService.Apply("Alabaster", animate: false, reduceMotion: true, accentTone: "Iris");
            Assert.Equal(Color.FromRgb(0xEF, 0xEC, 0xE5), ((SolidColorBrush)app.Resources["Chrome"]).Color);
            Assert.Equal(Color.FromRgb(0x63, 0x4C, 0xE2), ((SolidColorBrush)app.Resources["AccentFill"]).Color);

            Services.ThemeService.Apply("Dark", animate: false, reduceMotion: true, accentTone: "Cobalt");
            Assert.Equal(Color.FromRgb(0x11, 0x13, 0x18), ((SolidColorBrush)app.Resources["Chrome"]).Color);

            // Reset back to default Light + Cobalt for subsequent tests
            Services.ThemeService.Apply("Light", animate: false, reduceMotion: true, accentTone: "Cobalt");

            var group = new ChatGroup { Id = "g-budget", Name = "配额测试组", ActiveRunId = "run-b" };
            var run = new CollaborationRun
            {
                Id = "run-b",
                GroupId = group.Id,
                Goal = "验证配额胶囊",
                Status = RunStatus.Running,
                ModelRequestCount = 32,
                ExecutionCount = 4,
                ToolCallCount = 6,
                StartedUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
                Limits = new RunLimits { MaxModelRequests = 40, MaxExecutions = 12, MaxToolCalls = 24, MaxMinutes = 15 }
            };
            var state = new WorkspaceState { Groups = [group], Runs = [run] };
            var client = new ApprovalClient(new WorkspaceSnapshot(state, [], [], false, CurrentGroupRound: 1));
            var tempRoot = Path.Combine(Path.GetTempPath(), "aw-prism-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                using var shell = new ShellViewModel(client, tempRoot);
                shell.InitializeAsync().GetAwaiter().GetResult();
                shell.OpenGroupCommand.Execute(shell.Groups.Single());
                shell.RefreshAsync().GetAwaiter().GetResult();

                Assert.Equal(0.8, shell.BudgetRatio, 2);
                Assert.True(shell.IsBudgetTight);
                Assert.Equal("请求 32/40", shell.BudgetPillText);
                Assert.Equal("32 / 40", shell.BudgetRequestsText);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
            }
        });
    }

    [Fact]
    public void SettingsSections_PreserveEditsAndReflowOnResize()
    {
        RunOnWpfSta(_ =>
        {
            var client = new ApprovalClient(new(new(), [], [], false));
            using var shell = new ShellViewModel(client, Path.Combine(Path.GetTempPath(), "AgentWorkspace-tests", Guid.NewGuid().ToString("N")));
            shell.SettingsPage.Load();
            var view = new SettingsView { DataContext = shell.SettingsPage };
            var fields = (UniformGrid)view.FindName("AppearanceFields");
            void Arrange(double width)
            {
                view.Measure(new Size(width, 680));
                view.Arrange(new Rect(0, 0, width, 680));
                Layout(view);
            }

            Arrange(970);
            Assert.Equal(2, fields.Columns);
            var pickers = Visuals<ComboBox>(fields).ToArray();
            Assert.Equal(4, pickers.Length);
            Assert.Equal(Top(pickers[0], fields), Top(pickers[1], fields));
            Assert.Equal(Top(pickers[2], fields), Top(pickers[3], fields));
            Arrange(420);
            Assert.Equal(1, fields.Columns);
            shell.SettingsPage.MaxRequests = "37";
            foreach (var section in new[] { "Execution", "Storage", "Appearance" })
            {
                ((RadioButton)view.FindName(section + "Choice")).IsChecked = true;
                Layout(view);
                foreach (var key in new[] { "Appearance", "Execution", "Storage" })
                    Assert.Equal(key == section ? Visibility.Visible : Visibility.Collapsed,
                        ((ScrollViewer)view.FindName(key + "Section")).Visibility);
            }
            Assert.Equal("37", shell.SettingsPage.MaxRequests);
            Arrange(970);
            Assert.Equal(2, fields.Columns);
        });
    }

    private static void Execute(IAsyncRelayCommand command, DesktopApprovalPrompt prompt) =>
        command.ExecuteAsync(prompt).GetAwaiter().GetResult();

    private static void Layout(FrameworkElement view)
    {
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        view.UpdateLayout();
    }

    private static double Top(FrameworkElement child, Visual parent) =>
        child.TransformToAncestor(parent).Transform(new Point()).Y;

    private static double Bottom(FrameworkElement child, Visual parent) => Top(child, parent) + child.ActualHeight;

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static void SaveEvidence(FrameworkElement view, string variable = "AGENTWORKSPACE_APPROVAL_SCREENSHOT", Size? bounds = null)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { } path) return;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds?.Width ?? view.ActualWidth),
            (int)Math.Ceiling(bounds?.Height ?? view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var image = new PngBitmapEncoder();
        image.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        image.Save(file);
    }

    private sealed class ApprovalClient(WorkspaceSnapshot snapshot) : IWorkspaceClient
    {
        public WorkspaceSnapshot Snapshot { get; set; } = snapshot;
        public Func<SendMessageRequest, Task<bool>>? SendHandler { get; set; }
        public DesktopApprovalDecision? Submitted { get; private set; }
        public ExecutionPreview[] Preview { get; set; } = [];
        public List<ChatMessage> History { get; set; } = [];
        public ExternalAgentCatalogStatus AgentCatalog { get; set; } = new(null);
        public List<string> CatalogRequests { get; } = [];
        public StorageLocation[] GroupLocations { get; set; } = [];
        public Func<RunDetailRequest, Task<RunDetailView?>>? RunDetailHandler { get; set; }
        public GroupFileDeleteRequest? GroupFileDeleted { get; private set; }
        public GroupPurgeRequest? GroupPurged { get; private set; }
        public event Action<EngineEvent>? EventReceived { add { } remove { } }
        public async Task<T> SendAsync<T>(string method, object? payload = null, CancellationToken ct = default)
        {
            if (method.StartsWith("engines.", StringComparison.Ordinal))
            {
                CatalogRequests.Add(method);
                if (method == "engines.quota")
                    return (T)(object)new AccountQuota([new(300, 20, null), new(10080, 100, null)], 0, "credits");
                return (T)(object)AgentCatalog;
            }
            if (method == "messages.send" && SendHandler is not null)
                return (T)(object)await SendHandler((SendMessageRequest)payload!);
            if (method == "runs.detail")
            {
                var detail = RunDetailHandler is not null ? await RunDetailHandler((RunDetailRequest)payload!) : null;
                return (T)(object)detail!;
            }
            object result = method switch
            {
                "workspace.snapshot" => Snapshot,
                "execution.preview" => Preview,
                "messages.list" when payload is QueryRequest { Search: { } term } => History.Where(m => m.Content.Contains(term)).ToList(),
                "messages.list" when payload is QueryRequest { BeforeMessageId: "turn" } => History,
                "runs.activity" => new List<RunLogEntry>(),
                "groups.locations" => GroupLocations,
                "groups.deleteFile" => (GroupFileDeleted = (GroupFileDeleteRequest)payload!) is not null,
                "groups.purge" => (GroupPurged = (GroupPurgeRequest)payload!) is not null,
                "dsh.approval" => Submit((DesktopApprovalDecision)payload!),
                _ => throw new InvalidOperationException(method)
            };
            return (T)result;
        }

        private bool Submit(DesktopApprovalDecision decision)
        {
            Submitted = decision;
            Snapshot = Snapshot with { DesktopApproval = null };
            return true;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
