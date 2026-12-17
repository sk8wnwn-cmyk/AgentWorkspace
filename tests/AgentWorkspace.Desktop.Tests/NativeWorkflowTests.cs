using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed class DesktopFactAttribute : FactAttribute
{
    public DesktopFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AGENTWORKSPACE_RUN_UI_TESTS") != "1")
            Skip = "需要交互Windows桌面；设置AGENTWORKSPACE_RUN_UI_TESTS=1显式运行。";
    }
}

public sealed class NativeWorkflowTests
{
    [DesktopFact]
    public void NativeControls_CanSendCollaborateEditAgentAndSaveProvider()
    {
        var root = FindRoot();
        Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/chat-panels-0233"));
        var testRoot = Path.GetFullPath(Path.Combine(root, "artifacts/validation/ui-automation", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(testRoot);
        var start = DesktopLaunch.Create(root);
        start.ArgumentList.Add("--data"); start.ArgumentList.Add(testRoot);
        foreach (var arg in new[] { "--demo-workspace", "--page", "chat" }) start.ArgumentList.Add(arg);
        start.Environment["DOTNET_ROOT"] = Path.Combine(root, ".tools/dotnet");
        using var process = Process.Start(start)!;
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            using var app = FlaUI.Core.Application.Attach(process.Id);
            using var automation = new UIA3Automation();
            Window? window = null;
            Wait(() => { window = app.GetMainWindow(automation); return window?.FindFirstDescendant(c => c.ByName("消息输入框")) is not null; }, 20);
            var main = TestWindow.BringAboveOverlays(window!);
            AssertNoInternalRecordText(main);
            var composer = Find(main, "消息输入框").AsTextBox();
            var empty = composer.BoundingRectangle;
            Find(main, "切换侧栏").AsButton().Invoke();
            Wait(() => composer.BoundingRectangle.Width > empty.Width + 80, 5);
            composer.Patterns.Value.Pattern.SetValue("第一行\n第二行\n第三行\n第四行");
            Wait(() => composer.BoundingRectangle.Height > empty.Height + 20, 5);
            Assert.Null(main.FindFirstDescendant(c => c.ByName("正在输入，返回草稿")));
            composer.Patterns.Value.Pattern.SetValue("");
            Wait(() => composer.BoundingRectangle.Height == empty.Height, 5);
            Find(main, "切换侧栏").AsButton().Invoke();
            composer.Patterns.Value.Pattern.SetValue("整理一份协作清单");
            Wait(() => Find(main, "消息输入框").AsTextBox().Text.Contains("协作清单"), 5);
            var wide = composer.BoundingRectangle.Width;
            Find(main, "查看群成员").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("群成员列表")) is not null, 5);
            Wait(() => composer.BoundingRectangle.Width < wide - 230, 5);
            Assert.True(composer.BoundingRectangle.Right <= Find(main, "群成员列表").BoundingRectangle.Left);
            main.CaptureWindow(Path.Combine(root, "artifacts/validation/ui-032/evidence/native-members-v13.png"));
            Find(main, "关闭面板").AsButton().Invoke();
            Wait(() => Math.Abs(composer.BoundingRectangle.Width - wide) < 2, 5);

            Find(main, "自由讨论").AsRadioButton().IsChecked = true;
            Find(main, "消息输入框").AsTextBox().Text = "大家明天有空吗？";
            Find(main, "发送消息").AsButton().Invoke();
            Wait(() => Find(main, "消息输入框").AsTextBox().Text == "", 5);
            Find(main, "任务与产物导航").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("还没有协作任务")) is not null, 5);
            Find(main, "前往群聊").AsButton().Invoke();
            Find(main, "派发任务").AsRadioButton().IsChecked = true;
            int round = 0;
            foreach (var goal in new[] { "大家明天有空吗？", "把讨论整理成一份待办清单" })
            {
                Find(main, "消息输入框").AsTextBox().Text = goal;
                Wait(() => Find(main, "发起任务").IsEnabled, 5);
                Find(main, "发起任务").AsButton().Invoke();
                Wait(() => Find(main, "消息输入框").AsTextBox().Text == "" &&
                    main.FindFirstDescendant(c => c.ByName("已完成")) is not null, 20);
                var roundBadge = main.FindFirstDescendant(c => c.ByAutomationId("RoundBadge"))!;
                Assert.Equal($"第 {++round} 轮", roundBadge.Name);
                var signalBounds = Find(main, "任务状态灯").BoundingRectangle;
                var badgeBounds = roundBadge.BoundingRectangle;
                Assert.InRange(Math.Abs(signalBounds.Top + signalBounds.Height / 2.0 - badgeBounds.Top - badgeBounds.Height / 2.0), 0, 2);
                if (round == 1)
                {
                    var proof = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/switch-round-0247"));
                    main.CaptureWindow(Path.Combine(proof.FullName, "chat-round.png"));
                    var list = Find(main, "群消息列表");
                    var scroll = list.Patterns.Scroll.Pattern;
                    Wait(() => scroll.VerticallyScrollable.Value, 5);
                    scroll.SetScrollPercent(-1, 45);
                    Wait(() => scroll.VerticalScrollPercent.Value is > 15 and < 80, 5);
                    var position = scroll.VerticalScrollPercent.Value;
                    FlaUI.Core.Input.Mouse.MoveTo(TestWindow.VisiblePoint(automation, list, process.Id));
                    FlaUI.Core.Input.Mouse.Scroll(2);
                    Wait(() => Math.Abs(scroll.VerticalScrollPercent.Value - position) > 0.1, 5);
                    var anchors = Find(main, "输入导航");
                    var anchor = anchors.FindFirstDescendant(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.Button))!.AsButton();
                    var before = anchor.BoundingRectangle.Height;
                    FlaUI.Core.Input.Mouse.MoveTo(anchor.GetClickablePoint());
                    Assert.Equal(before, anchor.BoundingRectangle.Height);
                    anchor.Invoke();
                }
                var header = Find(main, "查看本轮任务");
                var headerBounds = header.BoundingRectangle;
                var feed = Find(main, "群消息列表");
                var beforeDrawer = feed.BoundingRectangle.Width;
                if (round == 1)
                {
                    main.CaptureWindow(Path.Combine(root, "artifacts/validation/ui-032/evidence/native-result-v13.png"));
                    Find(main, "查看本轮全部交付文件").AsButton().Invoke();
                    Wait(() => main.FindFirstDescendant(c => c.ByName("任务详情与交付")) is not null, 5);
                    var taskFiles = Find(main, "按工作项查看交付");
                    var locate = taskFiles.FindAllDescendants(c =>
                        c.ByControlType(FlaUI.Core.Definitions.ControlType.Button).And(c.ByName("定位执行记录")));
                    Assert.NotEmpty(locate);
                    main.CaptureWindow(Path.Combine(root, "artifacts/validation/ui-032/evidence/chat-panels-0233/task-delivery.png"));
                    locate.Last().AsButton().Invoke();
                    Wait(() => main.FindFirstDescendant(c => c.ByName("执行时间线")) is not null, 5);
                    main.CaptureWindow(Path.Combine(root, "artifacts/validation/ui-032/evidence/chat-panels-0233/timeline.png"));
                    Find(main, "关闭详情面板").AsButton().Invoke();
                    Wait(() => Math.Abs(feed.BoundingRectangle.Width - beforeDrawer) < 2, 5);
                }
                var recent = Find(main, "最近操作");
                var markers = recent.FindAllDescendants(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.Button));
                Assert.Equal(8, markers.Length);
                Assert.DoesNotContain(markers, marker => marker.Name == "1 · 任务");
                markers.Last().AsButton().Invoke();
                var details = Find(main, "协作操作详情");
                Wait(() => feed.BoundingRectangle.Width < beforeDrawer - 230, 5);
                Assert.Equal(headerBounds, header.BoundingRectangle);
                Assert.True(Find(main, "本轮协作记录").BoundingRectangle.Top >= headerBounds.Bottom);
                Assert.True(feed.BoundingRectangle.Right <= details.BoundingRectangle.Left);
                Assert.True(Math.Abs(details.BoundingRectangle.Bottom - Find(main, "消息输入框").BoundingRectangle.Bottom) < 140, $"记录底边 {details.BoundingRectangle.Bottom}，窗口底边 {main.BoundingRectangle.Bottom}");
                Assert.NotNull(Find(main, "操作图例"));
                if (round == 1)
                {
                    var scroll = details.Patterns.Scroll.Pattern;
                    Wait(() => scroll.VerticallyScrollable.Value, 5);
                    scroll.SetScrollPercent(-1, 35);
                    Wait(() => scroll.VerticalScrollPercent.Value is > 20 and < 50, 5);
                    FlaUI.Core.Input.Mouse.MoveTo(TestWindow.VisiblePoint(automation, details, process.Id));
                    var startOffset = scroll.VerticalScrollPercent.Value;
                    FlaUI.Core.Input.Mouse.Scroll(-2);
                    Wait(() => scroll.VerticalScrollPercent.Value > startOffset + .1, 5);
                    scroll.SetScrollPercent(-1, 0);
                    main.CaptureWindow(Path.Combine(root, "artifacts/validation/ui-032/evidence/native-activity-v13.png"));
                }
                FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
                FlaUI.Core.Input.Keyboard.Release(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
                Wait(() => Math.Abs(feed.BoundingRectangle.Width - beforeDrawer) < 2, 5);
                if (round == 1)
                {
                    Find(main, "查看本轮全部操作").AsButton().Invoke();
                    details = Find(main, "协作操作详情");
                    details.Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
                    Wait(() => details.FindFirstDescendant(c => c.ByName("1 · 任务")) is not null, 5);
                    Find(main, "关闭协作记录").AsButton().Invoke();
                    Wait(() => Math.Abs(feed.BoundingRectangle.Width - beforeDrawer) < 2, 5);
                }
                Find(main, "查看本轮任务").AsButton().Invoke();
                Wait(() => main.FindFirstDescendant(c => c.ByName("协作任务列表")) is not null, 5);
                var selected = Find(main, "协作任务列表").AsListBox().SelectedItem;
                Assert.NotNull(selected);
                Assert.NotNull(selected.FindFirstDescendant(c => c.ByName(goal)));
                Find(main, "群组列表").AsListBox().SelectedItem!.Click();
                Wait(() => main.FindFirstDescendant(c => c.ByName("消息输入框")) is not null, 5);
            }
            Find(main, "Agent导航").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("Agent名称")) is not null, 5);
            AssertNoInternalRecordText(main);
            var originalPrompt = Find(main, "Agent角色提示词").AsTextBox().Text;
            Find(main, "Agent角色提示词").AsTextBox().Text = "只在此工作区测试草稿";
            var agents = Find(main, "Agent配置列表").AsListBox();
            agents.Items[1].Select();
            Wait(() => Find(main, "Agent名称").AsTextBox().Text == "执行助手", 5);
            agents.Items[0].Select();
            Wait(() => Find(main, "Agent角色提示词").AsTextBox().Text == "只在此工作区测试草稿", 5);
            Find(main, "放弃修改").AsButton().Invoke();
            Wait(() => Find(main, "Agent角色提示词").AsTextBox().Text == originalPrompt, 5);
            Find(main, "Agent名称").AsTextBox().Text = "UI验证规划助手";
            Find(main, "Agent模型ID").AsTextBox().Text = "demo-ui-model";
            Find(main, "保存Agent").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("Agent 已保存，新配置用于后续执行。")) is not null, 5);
            Assert.Equal("demo-ui-model", Find(main, "Agent模型ID").AsTextBox().Text);
            Find(main, "模型连接导航").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("＋ 新建模型连接")) is not null, 5);
            Find(main, "＋ 新建模型连接").AsButton().Invoke();
            Find(main, "模型连接名称").AsTextBox().Text = "UI测试连接";
            Find(main, "模型服务地址").AsTextBox().Text = "http://127.0.0.1:1/v1";
            Find(main, "默认模型ID").AsTextBox().Text = "configured-model";
            Find(main, "保存连接").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("模型连接已保存；能力仍需实际验证。")) is not null, 5);
            Find(main, "任务与产物导航").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("执行顺序与交付")) is not null, 5);
            Find(main, "设置导航").AsButton().Invoke();
            var settings = Find(main, "设置内容");
            var settingsScroll = settings.Patterns.Scroll.Pattern;
            Wait(() => settingsScroll.VerticallyScrollable.Value, 5);
            FlaUI.Core.Input.Mouse.MoveTo(TestWindow.VisiblePoint(automation, settings, process.Id));
            var samples = new HashSet<double> { settingsScroll.VerticalScrollPercent.Value };
            FlaUI.Core.Input.Mouse.Scroll(-2);
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 300)
            {
                samples.Add(settingsScroll.VerticalScrollPercent.Value);
                Thread.Sleep(8);
            }
            Assert.True(samples.Count >= 3, "设置页一次滚轮输入应经过多个不同位置");
            File.WriteAllText(Path.Combine(root, "artifacts/validation/ui-032/evidence/settings-scroll-0210.json"),
                System.Text.Json.JsonSerializer.Serialize(new { percent = samples.Order().ToArray(), measuredAt = DateTimeOffset.Now }));
            main.Close();
            Assert.True(process.WaitForExit(15000), "原生窗口正常关闭后进程未退出。");
            Assert.Equal(0, process.ExitCode);
            Assert.True(File.Exists(Path.Combine(testRoot, "data/workspace.db")));

        }
        finally { if (!process.HasExited) process.Kill(true); SetThreadDpiAwarenessContext(dpi); }
    }
    [DesktopFact]
    public void NativeIconPacks_PreviewNavigationAndPersistAcrossRestart()
    {
        var root = FindRoot();
        var testRoot = Path.Combine(root, "artifacts/validation/icon-packs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);
        var start = DesktopLaunch.Create(root);
        start.ArgumentList.Add("--data"); start.ArgumentList.Add(testRoot);
        start.ArgumentList.Add("--page"); start.ArgumentList.Add("settings");
        start.Environment["DOTNET_ROOT"] = Path.Combine(root, ".tools/dotnet");
        using var process = Process.Start(start)!;
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            using var app = FlaUI.Core.Application.Attach(process.Id);
            using var automation = new UIA3Automation();
            Window? window = null;
            Wait(() => (window = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByAutomationId("IconPackPicker")) is not null, 20);
            var main = TestWindow.BringAboveOverlays(window!);
            var picker = FindIconPicker(main);
            Assert.Equal("Lucide · 简约线条", ReadSelected(picker));
            var images = new HashSet<string>();
            foreach (var label in new[] { "Lucide · 简约线条", "Fluent · 柔和轮廓", "Tabler · 几何线框", "Heroicons · 实心" })
            {
                picker.Expand();
                picker.Select(label);
                picker.Collapse();
                Assert.Equal(label, ReadSelected(picker));
                var crop = Path.Combine(testRoot, label.Split(' ')[0] + ".png");
                var region = Find(main, "Agent导航").BoundingRectangle;
                Wait(() =>
                {
                    TestWindow.CaptureVisibleRegion(region, crop);
                    return images.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(crop))));
                }, 5);
            }
            Find(main, "保存设置").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("设置已保存；执行限额对新任务生效。")) is not null, 5);
            picker.Expand();
            picker.Select("Tabler · 几何线框");
            picker.Collapse();
            Find(main, "Agent导航").AsButton().Invoke();
            Find(main, "设置导航").AsButton().Invoke();
            Assert.Equal("Heroicons · 实心", ReadSelected(FindIconPicker(main)));
            main.Close();
            Assert.True(process.WaitForExit(15000));
            using var restarted = Process.Start(start)!;
            try
            {
                using var instance = FlaUI.Core.Application.Attach(restarted.Id);
                Window? reopened = null;
                Wait(() => { reopened = instance.GetMainWindow(automation); return reopened?.FindFirstDescendant(c => c.ByAutomationId("IconPackPicker")) is not null; }, 20);
                Assert.Equal("Heroicons · 实心", ReadSelected(FindIconPicker(reopened!)));
                reopened!.Close();
                Assert.True(restarted.WaitForExit(15000));
            }
            finally { if (!restarted.HasExited) restarted.Kill(true); }
        }
        finally { if (!process.HasExited) process.Kill(true); SetThreadDpiAwarenessContext(dpi); }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DesktopFact]
    public void DialogueSeats_CanRepeatEngineAndDecideInGroupChat()
    {
        var root = FindRoot();
        var data = Path.Combine(root, "artifacts/validation/dialogues", Guid.NewGuid().ToString("N"));
        var start = DesktopLaunch.Create(root);
        start.ArgumentList.Add("--data"); start.ArgumentList.Add(data);
        foreach (var arg in new[] { "--demo-workspace", "--page", "chat" }) start.ArgumentList.Add(arg);
        start.Environment["DOTNET_ROOT"] = Path.Combine(root, ".tools/dotnet");
        using var process = Process.Start(start)!;
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            using var app = FlaUI.Core.Application.Attach(process.Id);
            using var automation = new UIA3Automation();
            Window? window = null;
            Wait(() => (window = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByName("创建群组")) is not null, 20);
            var main = TestWindow.BringAboveOverlays(window!);
            AutomationElement GroupEditor()
            {
                AutomationElement? found = null;
                Wait(() => (found = TestWindow.FindGroupEditor(main)) is not null, 8);
                return found!;
            }
            Find(main, "创建群组").AsButton().Invoke();
            var editor = GroupEditor();
            Find(editor, "外部 Agent").AsRadioButton().IsChecked = true;
            var externalSeats = Find(editor, "对话席位列表").AsListBox();
            Assert.Equal(new[] { "计划 · 对话 1", "执行 · 对话 2", "审查 · 对话 3" }, externalSeats.Items.Select(i => i.Name));
            var sidebarEvidence = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/group-editor-0245"));
            var scroll = Find(editor, "群组设置内容");
            var save = editor.FindFirstDescendant(c => c.ByAutomationId("SaveGroup"))!;
            void AssertRolesVisible()
            {
                var roles = externalSeats.Items;
                var viewport = scroll.BoundingRectangle;
                Assert.All(roles, role =>
                {
                    Assert.False(role.IsOffscreen);
                    Assert.InRange(role.BoundingRectangle.Height, 44, 100);
                    Assert.True(viewport.Contains(role.BoundingRectangle));
                });
                Assert.All(roles, role => Assert.Equal(roles[0].BoundingRectangle.Top, role.BoundingRectangle.Top));

            }
            AssertRolesVisible();
            Assert.Null(editor.FindFirstDescendant(c => c.ByAutomationId("WorkflowReadiness")));
            Assert.Null(editor.FindFirstDescendant(c => c.ByAutomationId("ResolveWorkflowReadiness")));
            Assert.Single(editor.FindAllDescendants(c => c.ByName("选择目录…").And(c.ByControlType(FlaUI.Core.Definitions.ControlType.Button))));
            Assert.NotNull(scroll.FindFirstDescendant(c => c.ByName("提交新任务后自动运行")));
            Assert.NotNull(scroll.FindFirstDescendant(c => c.ByAutomationId("SaveGroup")));
            Assert.NotNull(scroll.FindFirstDescendant(c => c.ByAutomationId("CancelGroup")));
            Assert.NotNull(scroll.FindFirstDescendant(c => c.ByAutomationId("RequestLimitHelp")));
            main.CaptureWindow(Path.Combine(sidebarEvidence.FullName, "group-roles.png"));
            var original = main.BoundingRectangle;
            var panelWidth = editor.BoundingRectangle.Width;
            main.Patterns.Transform.Pattern.Resize(870, 750);
            Wait(() => editor.BoundingRectangle.Width < panelWidth, 5);
            Assert.False(Find(editor, "主控模型连接").IsOffscreen);
            var formScroll = scroll.Patterns.Scroll.Pattern;
            Assert.True(formScroll.VerticallyScrollable.Value);
            formScroll.SetScrollPercent(-1, 45);
            Wait(() => externalSeats.Items.All(r => !r.IsOffscreen), 5);
            AssertRolesVisible();
            main.CaptureWindow(Path.Combine(sidebarEvidence.FullName, "group-roles-compact.png"));
            formScroll.SetScrollPercent(-1, 100);
            Wait(() => formScroll.VerticalScrollPercent.Value > 95, 5);
            Wait(() => !save.IsOffscreen, 5);
            Assert.True(scroll.BoundingRectangle.Contains(save.BoundingRectangle));
            formScroll.SetScrollPercent(-1, 0);
            Wait(() => formScroll.VerticalScrollPercent.Value < 5, 5);
            Assert.False(Find(editor, "主控模型连接").IsOffscreen);
            main.Patterns.Transform.Pattern.Resize(original.Width, original.Height);
            Wait(() => editor.BoundingRectangle.Width == panelWidth, 5);
            var localEngine = Find(editor, "对话引擎").AsComboBox();
            localEngine.Expand();
            Assert.False(localEngine.Items.Single(i => i.Text.Contains("Antigravity")).IsEnabled);
            Assert.DoesNotContain(localEngine.Items, i => i.Text.Contains("离线演示"));
            if (localEngine.Items.Single(i => i.Text == "DeepSeek Harness").IsEnabled)
                localEngine.Select("DeepSeek Harness");
            localEngine.Collapse();
            Assert.Null(editor.FindFirstDescendant(c => c.ByName("选择 DSH 会话")));
            Find(editor, "应用内 Agent").AsRadioButton().IsChecked = true;
            editor.FindFirstDescendant(c => c.ByAutomationId("NameField"))!.Patterns.Value.Pattern.SetValue("英语学习网页");
            var seats = Find(editor, "对话席位列表").AsListBox();
            Assert.Equal(3, seats.Items.Length);
            seats.Items[1].Select();
            Find(editor, "添加对话").AsButton().Invoke();
            Assert.Equal(4, seats.Items.Length);
            Find(editor, "移除").AsButton().Invoke();
            main.CaptureWindow(Path.Combine(root, "artifacts/validation/ui-032/evidence/native-dialogue-seats.png"));
            for (int i = 0; i < 3; i++)
            {
                seats.Items[i].Select();
                var engine = Find(editor, "对话引擎").AsComboBox();
                engine.Expand();
                Assert.DoesNotContain(engine.Items, x => x.Text.Contains("Codex") || x.Text.Contains("Antigravity"));
                engine.Select("离线演示"); engine.Collapse();
            }
            var coordinator = Find(editor, "主控模型连接").AsComboBox();
            coordinator.Expand();
            coordinator.Select("离线演示");
            coordinator.Collapse();
            save.AsButton().Invoke();
            Wait(() => main.ModalWindows.Length == 0 && main.FindFirstDescendant(c => c.ByName("英语学习网页")) is not null, 8);
            void ExpectStatus(string label) => Wait(() =>
                main.FindFirstDescendant(c => c.ByAutomationId("WorkflowStatus"))?.Name == label, 10);
            ExpectStatus("空闲");
            void SendDemoTask(string title)
            {
                Find(main, "消息输入框").AsTextBox().Text = title + "\n" + string.Concat(Enumerable.Repeat("离线演示验收说明。", 70));
                Find(main, "发起任务").AsButton().Invoke();
            }
            SendDemoTask("制作一个辅助英语学习计划的 HTML 网页");
            Window Panel(string title)
            {
                Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("DetailTitle"))?.Name == title, 8);
                Assert.Empty(main.ModalWindows);
                Assert.True(Find(main, "消息输入框").IsEnabled);
                return main;
            }
            void OpenDecision()
            {
                Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("WorkflowDecision"))?.IsOffscreen == false, 15);
                main.FindFirstDescendant(c => c.ByAutomationId("WorkflowDecision"))!.AsButton().Invoke();
            }
            ExpectStatus("等待确认计划");
            Find(main, "查看群成员").AsButton().Invoke();
            Assert.NotNull(Find(main, "主控席"));
            Find(main, "关闭面板").AsButton().Invoke();
            OpenDecision();
            var plan = Panel("选择方案");
            Find(plan, "更新方案").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("FeedbackError"))?.IsOffscreen == false, 4);
            Assert.Empty(main.ModalWindows);
            var options = Find(plan, "候选计划").AsComboBox();
            options.Expand(); options.Select(1); options.Collapse();
            var evidence = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/chat-panels-0233")).FullName;
            void WriteFeedback(Window dialog, string text) =>
                dialog.FindFirstDescendant(c => c.ByAutomationId("Feedback"))!.Patterns.Value.Pattern.SetValue(text);
            WriteFeedback(plan, "请先修改计划，把词汇卡片移到第一阶段。");
            Assert.False(Find(plan, "提交方案").IsEnabled);
            plan.CaptureWindow(Path.Combine(evidence, "feedback-disables-approval.png"));
            Find(plan, "更新方案").AsButton().Invoke();
            ExpectStatus("计划中");
            ExpectStatus("等待确认计划");
            OpenDecision();
            plan = Panel("选择方案");
            Assert.True(Find(plan, "提交方案").IsEnabled);
            var versions = plan.FindFirstDescendant(c => c.ByName("候选计划")
                .And(c.ByControlType(FlaUI.Core.Definitions.ControlType.ComboBox)))!.AsComboBox();
            var revisionProof = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/plan-versions-0253"));
            plan.CaptureWindow(Path.Combine(revisionProof.FullName, "current-version.png"));
            versions.Expand();
            Assert.DoesNotContain("第 2 版", versions.SelectedItem?.Text ?? "");
            Assert.True(versions.Items.Length >= 2);
            versions.Select(versions.Items.First(item => item.Text.Contains("先交付最小版本")).Text);
            versions.Collapse();
            Wait(() => Find(plan, "提交方案").IsEnabled &&
                Find(plan, "候选计划").AsComboBox().SelectedItem?.Text.Contains("先交付最小版本") == true, 8);
            plan.CaptureWindow(Path.Combine(revisionProof.FullName, "select-version-one.png"));
            plan.CaptureWindow(Path.Combine(evidence, "plan.png"));
            Find(plan, "提交方案").AsButton().Invoke();
            ExpectStatus("执行中");
            var monitorEvidence = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/status-0220"));
            main.CaptureWindow(Path.Combine(monitorEvidence.FullName, "execution-in-progress.png"));
            ExpectStatus("已完成");
            main.CaptureWindow(Path.Combine(revisionProof.FullName, "approved-version-completed.png"));

            SendDemoTask("从审查意见退回计划助手，再批准新版。");
            ExpectStatus("等待确认计划");
            OpenDecision();
            Find(Panel("选择方案"), "提交方案").AsButton().Invoke();
            ExpectStatus("等待处理审查");
            OpenDecision();
            var review = Panel("处理审查意见");
            WriteFeedback(review, "补上审核要求的验收步骤，重新整理计划。");
            Assert.Null(review.FindFirstDescendant(c => c.ByName("小修直达执行")));
            review.CaptureWindow(Path.Combine(evidence, "review-returns-to-plan.png"));
            Find(review, "重新规划").AsButton().Invoke();
            ExpectStatus("计划中");
            ExpectStatus("等待确认计划");
            OpenDecision();
            plan = Panel("选择方案");
            plan.CaptureWindow(Path.Combine(evidence, "reapprove-revised-plan.png"));
            Find(plan, "提交方案").AsButton().Invoke();
            ExpectStatus("已完成");
            main.CaptureWindow(Path.Combine(evidence, "workflow-completed.png"));

            SendDemoTask("验证保留审查成果后结束任务。");
            ExpectStatus("等待确认计划");
            OpenDecision();
            Find(Panel("选择方案"), "提交方案").AsButton().Invoke();
            ExpectStatus("等待处理审查");
            OpenDecision();
            review = Panel("处理审查意见");
            Find(review, "保留并结束").AsButton().Invoke();
            Wait(() => main.ModalWindows.Length == 0, 8);
            ExpectStatus("已停止");
            Find(main, "子对话").AsButton().Invoke();
            var child = Panel("成员子对话");
            Wait(() => Find(child, "子对话记录").AsListBox().Items.Length >= 2, 8);
            child.CaptureWindow(Path.Combine(evidence, "member.png")); Find(child, "关闭详情面板").AsButton().Invoke();

            Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("WorkflowDecision"))?.IsOffscreen != false, 8);
            Find(main, "关闭窗口").AsButton().Invoke();
            if (!process.WaitForExit(20000))
            {
                var remaining = app.GetAllTopLevelWindows(automation).Select(w => w.Title);
                Assert.Fail("关闭后仍存在窗口：" + string.Join("、", remaining));
            }
            Assert.Equal(0, process.ExitCode);
        }
        finally { if (!process.HasExited) process.Kill(true); SetThreadDpiAwarenessContext(dpi); }
    }

    [DesktopFact]
    public void StorageControls_InspectDeletedGroupAndClearLocalData()
    {
        var root = FindRoot();
        var data = Path.Combine(root, "artifacts/validation/storage-ui", Guid.NewGuid().ToString("N"));
        var logs = Directory.CreateDirectory(Path.Combine(data, "logs")).FullName;
        var cachedLog = Path.Combine(logs, "expired-fixture.log");
        File.WriteAllText(cachedLog, "disposable log");
        var evidence = Path.Combine(root, "artifacts/validation/ui-032/evidence/group-file-drawer-0238");
        Directory.CreateDirectory(evidence);
        var start = DesktopLaunch.Create(root);
        foreach (var arg in new[] { "--data", data, "--demo-workspace", "--page", "chat" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var app = FlaUI.Core.Application.Attach(process.Id);
        using var automation = new UIA3Automation();
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            Window? window = null;
            Wait(() => (window = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByName("群组更多操作")) is not null, 20);
            var main = TestWindow.BringAboveOverlays(window!);

            Window? TryFindWindow(string title) =>
                app.GetAllTopLevelWindows(automation).FirstOrDefault(w => w.Title == title) ??
                main.FindFirstDescendant(c => c.ByName(title).And(c.ByControlType(FlaUI.Core.Definitions.ControlType.Window)))?.AsWindow();
            void SayYes(string title)
            {
                AutomationElement? prompt = null;
                Wait(() => (prompt = main.FindFirstDescendant(c => c.ByAutomationId("Confirmation")))?.IsOffscreen == false &&
                    prompt.Name == title, 8);
                Assert.Null(TryFindWindow(title));
                var yes = prompt!.FindFirstDescendant(c => c.ByAutomationId("ConfirmAction"));
                Assert.NotNull(yes);
                yes.AsButton().Invoke();
            }

            Find(main, "群组更多操作").AsButton().Invoke();
            AutomationElement? trash = null;
            Wait(() => (trash = main.FindFirstDescendant(c => c.ByName("删除群组…")) ??
                automation.GetDesktop().FindFirstDescendant(c => c.ByProcessId(process.Id).And(c.ByName("删除群组…")))) is not null, 6);
            trash!.Patterns.Invoke.Pattern.Invoke();
            SayYes("移入回收站");
            AutomationElement? libraryButton = null;
            Wait(() => TryFindWindow("移入回收站") is null &&
                (libraryButton = main.FindFirstDescendant(c => c.ByName("归档与回收站")))?.IsEnabled == true, 8);
            libraryButton!.AsButton().Invoke();
            AutomationElement library = null!;
            Wait(() => (library = main.FindFirstDescendant(c => c.ByAutomationId("GroupLibrary"))!) is not null, 8);
            Assert.Null(TryFindWindow("归档与回收站"));
            var folder = Find(library!, "查看群文件位置");
            folder.Patterns.Toggle.Pattern.Toggle();
            Wait(() => library.FindFirstDescendant(c => c.ByName("在资源管理器中打开"))?.IsEnabled == true, 8);
            Assert.Null(TryFindWindow("群文件位置 · 方案协作组"));
            main.CaptureWindow(Path.Combine(evidence, "group-files-native.png"));
            folder.Patterns.Toggle.Pattern.Toggle();
            Wait(() => library.FindFirstDescendant(c => c.ByName("在资源管理器中打开"))?.IsOffscreen != false, 8);
            var recycleEvidence = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/inline-delete-0248")).FullName;
            var delete = Find(library, "永久删除…");
            var right = delete.BoundingRectangle.Right;
            var width = delete.BoundingRectangle.Width;
            var folderLeft = folder.BoundingRectangle.Left;
            var restoreLeft = Find(library, "恢复").BoundingRectangle.Left;
            main.CaptureWindow(Path.Combine(recycleEvidence, "delete-idle.png"));
            delete.AsButton().Invoke();
            Wait(() => library.FindFirstDescendant(c => c.ByName("确定删除"))?.IsOffscreen == false, 6);
            Assert.Null(TryFindWindow("永久删除群组"));
            var confirmDelete = Find(library, "确定删除");
            Assert.True(confirmDelete.BoundingRectangle.Width > width);
            Assert.InRange(Math.Abs(confirmDelete.BoundingRectangle.Right - right), 0, 2);
            Assert.True(folder.BoundingRectangle.Left < folderLeft);
            Assert.True(Find(library, "恢复").BoundingRectangle.Left < restoreLeft);
            main.CaptureWindow(Path.Combine(recycleEvidence, "delete-confirmation.png"));
            Find(library, "取消").AsButton().Invoke();
            Wait(() => library.FindFirstDescendant(c => c.ByName("永久删除…"))?.IsOffscreen == false, 6);
            Find(library, "永久删除…").AsButton().Invoke();
            Find(library, "确定删除").AsButton().Invoke();
            AutomationElement? recent = null;
            Wait(() => (recent = library.FindFirstDescendant(c => c.ByAutomationId("RecentGroupFiles")))?.IsOffscreen == false, 8);
            recent!.Patterns.ExpandCollapse.Pattern.Expand();
            Wait(() => library.FindFirstDescendant(c => c.ByName("在资源管理器中打开"))?.IsEnabled == true, 8);
            Assert.Null(TryFindWindow("群文件位置 · 方案协作组"));
            Assert.Null(library.FindFirstDescendant(c => c.ByName("关闭")));
            Assert.True(Find(main, "设置导航").IsEnabled);
            Find(main, "设置导航").AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("GroupLibrary")) is null, 6);
            var scan = Find(main, "扫描空间");
            scan.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            scan.AsButton().Invoke();
            Wait(() => main.FindFirstDescendant(c => c.ByName("聊天与任务数据库")) is not null, 8);
            Find(main, "清理缓存").AsButton().Invoke();
            Wait(() => !File.Exists(cachedLog) && Find(main, "清理群聊数据…").IsEnabled, 8);
            Find(main, "清理群聊数据…").AsButton().Invoke();
            SayYes("清理群聊数据");
            Wait(() => main.FindFirstDescendant(c => c.ByName("群聊数据已清理。")) is not null, 8);
            Find(main, "打开数据目录").Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            main.CaptureWindow(Path.Combine(evidence, "storage.png"));
            Find(main, "关闭窗口").AsButton().Invoke();
            Assert.True(process.WaitForExit(20000));
            Assert.Equal(0, process.ExitCode);
        }
        finally { if (!process.HasExited) process.Kill(true); SetThreadDpiAwarenessContext(dpi); }
    }

    [DesktopFact]
    public void AgentCatalogIsSavedOnceAndRefreshedFromSettings()
    {
        var root = FindRoot();
        var data = Path.Combine(root, "artifacts/validation/agent-catalog", Guid.NewGuid().ToString("N"));
        var saved = Path.Combine(data, "external-agent-catalog.json");
        var start = DesktopLaunch.Create(root);
        foreach (var arg in new[] { "--data", data, "--demo-workspace", "--page", "chat" })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start)!;
        using var app = FlaUI.Core.Application.Attach(process.Id);
        using var automation = new UIA3Automation();
        try
        {
            Window? window = null;
            Wait(() => (window = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByName("创建群组")) is not null, 20);
            var main = TestWindow.BringAboveOverlays(window!);
            Wait(() => File.Exists(saved), 20);
            var first = File.ReadAllText(saved);
            var initialWrite = File.GetLastWriteTimeUtc(saved);

            for (int i = 0; i < 2; i++)
            {
                Find(main, "创建群组").AsButton().Invoke();
                AutomationElement? editor = null;
                Wait(() => (editor = TestWindow.FindGroupEditor(main)) is not null, 8);
                Wait(() => editor!.FindFirstDescendant(c => c.ByAutomationId("RefreshExternalAgents"))?.IsEnabled == true, 5);
                Assert.Equal(initialWrite, File.GetLastWriteTimeUtc(saved));
                Assert.Equal(first, File.ReadAllText(saved));
                Find(editor!, "取消").AsButton().Invoke();
                Wait(() => TestWindow.FindGroupEditor(main) is null, 6);
            }

            Find(main, "设置导航").AsButton().Invoke();
            var refresh = Find(main, "检测并更新 Agent");
            refresh.AsButton().Invoke();
            Wait(() => File.GetLastWriteTimeUtc(saved) > initialWrite && refresh.IsEnabled, 20);
            Assert.NotEqual(first, File.ReadAllText(saved));
            var evidence = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/agent-catalog-0236"));
            refresh.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            main.CaptureWindow(Path.Combine(evidence.FullName, "settings-catalog.png"));
            Find(main, "关闭窗口").AsButton().Invoke();
            Assert.True(process.WaitForExit(20000));
            Assert.Equal(0, process.ExitCode);
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    private static ComboBox FindIconPicker(Window window) => window.FindFirstDescendant(c => c.ByAutomationId("IconPackPicker"))?.AsComboBox()
        ?? throw new InvalidOperationException("找不到图标风格下拉框。");
    private static string? ReadSelected(ComboBox picker)
    {
        picker.Expand();
        try { return picker.SelectedItem?.Text; }
        finally { picker.Collapse(); }
    }
    private static AutomationElement Find(AutomationElement window, string name)
        => window.FindFirstDescendant(c => c.ByName(name)) ?? throw new InvalidOperationException("找不到原生控件：" + name);
    private static void AssertNoInternalRecordText(Window window)
    {
        var texts = window.FindAllDescendants(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.Text)).Select(x => x.Name);
        Assert.DoesNotContain(texts, text => text.Contains("Choice {", StringComparison.Ordinal) || text.Contains("ProviderConnection {", StringComparison.Ordinal));
    }
    private static void Wait(Func<bool> predicate, int seconds)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (predicate()) return;
            Thread.Sleep(80);
        }
        Assert.True(predicate(), "等待原生UI状态超时。");
    }
    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "AgentWorkspace.sln"))) return directory.FullName;
        throw new DirectoryNotFoundException();
    }
}
