using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed class WindowLayoutTests
{
    private readonly List<int> _started = [];
    [DesktopFact]
    public void HomeOpensBeforeAnyGroupAndShowsSavedGroupsOnEveryLaunch()
    {
        var root = FindRoot();
        var data = Path.Combine(root, "artifacts/validation/home", Guid.NewGuid().ToString("N"));
        var evidence = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/editor")).FullName;
        var interactionEvidence = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/interaction")).FullName;
        var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        using var automation = new UIA3Automation();
        try
        {
            for (var launch = 0; launch < 4; launch++)
            {
                using var process = Launch(root, data, demo: false);
                using var app = FlaUI.Core.Application.Attach(process.Id);
                try
                {
                    Window? window = null;
                    Wait(() => (window = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByAutomationId("HomeCreateGroup")) is not null,
                        () => $"launch={launch}, exited={process.HasExited}, win={window?.Title}, children={string.Join("|", (window?.FindAllChildren() ?? []).Select(x => x.Name + ":" + x.AutomationId))}");
                    var main = TestWindow.BringAboveOverlays(window!);
                    var home = main.FindFirstDescendant(c => c.ByAutomationId("HomeHeading"))!;
                    var groups = Find(main, "群组列表").AsListBox();
                    Assert.Null(main.FindFirstDescendant(c => c.ByName("消息输入框")));
                    Assert.Matches("^(早上好|中午好|下午好|晚上好|夜深了)。", home.Name);
                    Assert.Contains("今天想做些什么？", home.Name);
                    foreach (var id in new[] { "HomeProviders", "HomeAgents", "HomeSearchToggle", "HomeLogo" })
                        Assert.False(main.FindFirstDescendant(c => c.ByAutomationId(id))!.IsOffscreen);
                    if (launch <= 1)
                    {
                        Assert.Empty(groups.Items);
                        if (launch == 0)
                        {
                            main.CaptureWindow(Path.Combine(evidence, "home-first.png"));
                            var logo = main.FindFirstDescendant(c => c.ByAutomationId("HomeLogo"))!;
                            Assert.InRange(Math.Abs(logo.BoundingRectangle.Width - logo.BoundingRectangle.Height), 0, 1);
                            foreach (var (id, target) in new[] { ("HomeProviders", "模型连接列表"), ("HomeAgents", "Agent配置列表") })
                            {
                                var entry = main.FindFirstDescendant(c => c.ByAutomationId(id))!;
                                Assert.False(entry.IsOffscreen);
                                entry.AsButton().Invoke();
                                Wait(() => main.FindFirstDescendant(c => c.ByName(target)) != null);
                                Find(main, "首页").AsButton().Invoke();
                                Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("HomeLogo")) != null);
                            }
                            main.Close();
                            Assert.True(process.WaitForExit(15000));
                            Assert.Equal(0, process.ExitCode);
                            continue;
                        }
                        main.CaptureWindow(Path.Combine(evidence, "home-empty-return.png"));
                        Find(main, "创建第一个群聊").AsButton().Invoke();
                        AutomationElement? editor = null;
                        Wait(() => (editor = TestWindow.FindGroupEditor(main)) is not null);
                        Assert.Equal("新的群聊", editor!.FindFirstDescendant(c => c.ByAutomationId("NameField"))!.AsTextBox().Text);
                        editor.FindFirstDescendant(c => c.ByAutomationId("NameField"))!.Patterns.Value.Pattern.SetValue("首页验收组");
                        Find(editor, "提交新任务后自动运行").AsCheckBox().IsChecked = false;
                        Assert.False(Find(editor, "提交新任务后自动运行").AsCheckBox().IsChecked);
                        editor.FindFirstDescendant(c => c.ByAutomationId("SaveGroup"))!.AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByName("提交任务")) is not null);
                        Assert.Null(main.FindFirstDescendant(c => c.ByAutomationId("ComposerRoute")));
                        Find(main, "消息输入框").AsTextBox().Text = "请梳理人工启动的验收步骤";
                        main.CaptureWindow(Path.Combine(interactionEvidence, "composer-manual-route.png"));
                        Find(main, "提交任务").AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByName("开始任务"))?.IsEnabled == true);
                        Assert.NotNull(Find(main, "等待你开始"));
                        main.CaptureWindow(Path.Combine(evidence, "manual-start.png"));
                        Find(main, "开始任务").AsButton().Invoke();
                        // Application dialogue group: revise once so DemoAgentRuntime review returns [APPROVED] -> 已完成
                        Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("WorkflowDecision"))?.IsOffscreen == false);
                        main.FindFirstDescendant(c => c.ByAutomationId("WorkflowDecision"))!.AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("Feedback")) is not null);
                        main.FindFirstDescendant(c => c.ByAutomationId("Feedback"))!.Patterns.Value.Pattern.SetValue("补充验收步骤");
                        Find(main, "更新方案").AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("WorkflowStatus"))?.Name == "等待确认计划");
                        main.FindFirstDescendant(c => c.ByAutomationId("WorkflowDecision"))!.AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByName("提交方案"))?.IsEnabled == true);
                        Find(main, "提交方案").AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("WorkflowStatus"))?.Name == "已完成");
                    }
                    else
                    {
                        Assert.Equal("首页验收组", Assert.Single(groups.Items).Name);
                        var headingTop = home.BoundingRectangle.Top;
                        if (launch == 2) main.CaptureWindow(Path.Combine(evidence, "home-return.png"));
                        main.FindFirstDescendant(c => c.ByAutomationId("HomeSearchToggle"))!.AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("HomeMessageSearch"))?.IsOffscreen == false);
                        if (launch == 2)
                        {
                            main.FindFirstDescendant(c => c.ByAutomationId("HomeMessageSearch"))!.AsTextBox().Text = "人工启动的验收步骤";
                            main.FindFirstDescendant(c => c.ByAutomationId("HomeSearchSubmit"))!.AsButton().Invoke();
                            AutomationElement? hit = null;
                            Wait(() => (hit = main.FindFirstDescendant(c => c.ByName("请梳理人工启动的验收步骤").And(c.ByControlType(ControlType.Button)))) is not null);
                            var snippets = main.FindAllDescendants(c => c.ByControlType(ControlType.Button))
                                .Where(button => button.Name.Contains("人工启动的验收步骤")).ToArray();
                            Assert.True(snippets.Length > 1);
                            Assert.All(snippets, button =>
                            {
                                Assert.DoesNotContain('\n', button.Name);
                                Assert.InRange(button.BoundingRectangle.Height, 1, 90);
                            });
                            Assert.InRange(Math.Abs(home.BoundingRectangle.Top - headingTop), 0, 2);
                            main.CaptureWindow(Path.Combine(interactionEvidence, "home-message-search.png"));
                            hit!.AsButton().Invoke();
                        }
                        else
                        {
                            var shortcut = main.FindFirstDescendant(c => c.ByName("首页验收组").And(c.ByControlType(ControlType.Button)))!;
                            shortcut.AsButton().Invoke();
                        }
                        Wait(() => main.FindFirstDescendant(c => c.ByName("群消息列表")) is not null);
                        Assert.NotNull(Find(main, "已完成"));
                        if (launch == 2)
                        {
                            Find(main, "自由讨论").AsRadioButton().IsChecked = true;
                            Find(main, "消息输入框").AsTextBox().Text = "返回首页前的草稿";
                        }
                        else
                        {
                            Assert.Equal("返回首页前的草稿", Find(main, "消息输入框").AsTextBox().Text);
                            Assert.True(Find(main, "自由讨论").AsRadioButton().IsChecked);
                            Assert.Null(main.FindFirstDescendant(c => c.ByAutomationId("ComposerRoute")));
                            main.CaptureWindow(Path.Combine(interactionEvidence, "draft-restored.png"));
                        }
                        Find(main, "首页").AsButton().Invoke();
                        Wait(() => main.FindFirstDescendant(c => c.ByAutomationId("HomeHeading")) is not null);
                        groups.Items[0].Select();
                        Wait(() => main.FindFirstDescendant(c => c.ByName("消息输入框"))?.AsTextBox().Text == "返回首页前的草稿");
                    }
                    main.Close();
                    Assert.True(process.WaitForExit(15000));
                    Assert.Equal(0, process.ExitCode);
                }
                finally { if (!process.HasExited) process.Kill(true); }
            }
        }
        finally { SetThreadDpiAwarenessContext(previousDpi); }
    }
    [DesktopFact]
    public void GroupPicker_SavesPortraitAndKeepsNavigationBounds()
    {
        var root = FindRoot();
        var data = Path.Combine(root, "artifacts/validation/group-picker", Guid.NewGuid().ToString("N"));
        using var process = Launch(root, data);
        using var app = FlaUI.Core.Application.Attach(process.Id);
        using var automation = new UIA3Automation();
        try
        {
            Window? window = null;
            Wait(() => (window = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByName("消息输入框")) is not null);
            var main = TestWindow.BringAboveOverlays(window!);
            var list = Find(main, "群组列表").AsListBox();
            Find(main, "创建群组").AsButton().Invoke();
            AutomationElement? editor = null;
            Wait(() => (editor = TestWindow.FindGroupEditor(main)) is not null);
            var dialog = editor!;
            Assert.Empty(main.ModalWindows);
            Assert.Null(main.FindFirstDescendant(c => c.ByName("消息输入框")));
            Assert.True(main.BoundingRectangle.Contains(dialog.BoundingRectangle));
            Assert.NotNull(Find(dialog, "提交新任务后自动运行"));
            dialog.FindFirstDescendant(c => c.ByAutomationId("NameField"))!.Patterns.Value.Pattern.SetValue("资料协作组");
            Find(dialog, "新叶").AsRadioButton().IsChecked = true;
            dialog.FindFirstDescendant(c => c.ByAutomationId("SaveGroup"))!.AsButton().Invoke();
            Wait(() => list.Items.Length == 2);
            var nav = Find(main, "Agent导航").BoundingRectangle;
            var rows = list.Items.Select(i => i.BoundingRectangle).ToArray();
            foreach (var page in new[] { "Agent导航", "模型连接导航", "任务与产物导航", "设置导航" })
            {
                Find(main, page).AsButton().Invoke();
                Wait(() => main.FindFirstDescendant(c => c.ByName("消息输入框")) is null);
                Assert.Equal(rows, list.Items.Select(i => i.BoundingRectangle).ToArray());
                Assert.Equal(nav, Find(main, "Agent导航").BoundingRectangle);
            }
            Find(main, "首页").AsButton().Invoke();
            list.Items.Single(i => i.Name == "资料协作组").Select();
            Wait(() => main.FindFirstDescendant(c => c.ByName("消息输入框")) is not null);
            Assert.Equal(rows, list.Items.Select(i => i.BoundingRectangle).ToArray());
            Find(main, "消息输入框").AsTextBox().Text = "保留群聊草稿";
            Find(main, "查看群成员").AsButton().Invoke();
            Find(main, "管理").AsButton().Invoke();
            Wait(() => (editor = TestWindow.FindGroupEditor(main)) is not null);
            Assert.True(Find(editor!, "新叶").AsRadioButton().IsChecked);
            Find(editor!, "取消").AsButton().Invoke();
            Wait(() => TestWindow.FindGroupEditor(main) is null && main.FindFirstDescendant(c => c.ByName("消息输入框"))?.IsEnabled == true);
            Assert.Equal("保留群聊草稿", Find(main, "消息输入框").AsTextBox().Text);
            Find(main, "创建群组").AsButton().Invoke();
            Wait(() => (editor = TestWindow.FindGroupEditor(main)) is not null);
            editor!.FindFirstDescendant(c => c.ByAutomationId("NameField"))!.Patterns.Value.Pattern.SetValue("周会协作组");
            Find(editor, "新叶").AsRadioButton().IsChecked = true;
            Find(editor, "保存").AsButton().Invoke();
            Wait(() => list.Items.Length == 3);
            Find(main, "切换侧栏").AsButton().Invoke();
            Wait(() => list.FindFirstDescendant(c => c.ByName("资")) is not null && list.FindFirstDescendant(c => c.ByName("周")) is not null);
            main.Close();
            Assert.True(process.WaitForExit(15000));
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }
    [DesktopFact]
    public void NativeChrome_CanResizeDragMaximizeCollapseUseDropdownAndRestorePreferences()
    {
        var root = FindRoot();
        var data = Path.GetFullPath(Path.Combine(root, "artifacts/validation/window-layout", Guid.NewGuid().ToString("N")));
        var shots = Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence/native")).FullName;
        var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        using var automation = new UIA3Automation();
        try
        {
            using (var process = Launch(root, data))
            {
                using var app = FlaUI.Core.Application.Attach(process.Id);
                Window? window = null;
                Wait(() => { window = app.GetMainWindow(automation); return window?.FindFirstDescendant(c => c.ByName("消息输入框")) is not null; });
                var main = TestWindow.BringAboveOverlays(window!);
                Assert.True(main.Patterns.Transform.Pattern.CanResize.Value);
                main.Patterns.Transform.Pattern.Move(70, 60);
                var groupList = Find(main, "群组列表").AsListBox();
                var originalGroup = groupList.SelectedItem!;
                var groupRect = originalGroup.BoundingRectangle;
                var navRect = Find(main, "Agent导航").BoundingRectangle;
                foreach (var page in new[] { "Agent导航", "模型连接导航", "任务与产物导航", "设置导航" })
                {
                    Find(main, page).AsButton().Invoke();
                    Wait(() => main.FindFirstDescendant(c => c.ByName("消息输入框")) is null);
                    Assert.Equal(groupRect, groupList.SelectedItem!.BoundingRectangle);
                    Assert.Equal(navRect, Find(main, "Agent导航").BoundingRectangle);
                    groupList.SelectedItem.Click();
                    Wait(() => main.FindFirstDescendant(c => c.ByName("消息输入框")) is not null);
                }
                main.CaptureWindow(Path.Combine(shots, "native-main-v13.png"));
                Find(main, "创建群组").AsButton().Invoke();
                AutomationElement? editor = null;
                Wait(() => (editor = TestWindow.FindGroupEditor(main)) is not null);
                var dialog = editor!;
                dialog.FindFirstDescendant(c => c.ByAutomationId("NameField"))!.Patterns.Value.Pattern.SetValue("资料协作组");
                var portraits = dialog.FindAllDescendants(c => c.ByControlType(ControlType.RadioButton))
                    .Where(r => r.AutomationId is not ("ModeClassic" or "ModeApplication" or "ModeExternal")).ToArray();
                Assert.Equal(6, portraits.Length);
                var beforeAvatar = portraits.Single(p => p.AsRadioButton().IsChecked);
                var otherAvatar = portraits.First(p => p.Name != beforeAvatar.Name);
                otherAvatar.AsRadioButton().IsChecked = true;
                Assert.True(otherAvatar.AsRadioButton().IsChecked);
                beforeAvatar.AsRadioButton().IsChecked = true;
                Assert.False(Find(dialog, "发起任务后立即运行。需要确认计划或工具授权时，仍会等你处理。").IsOffscreen);
                main.CaptureWindow(Path.Combine(shots, "native-group-editor-v13.png"));
                Find(dialog, "保存").AsButton().Invoke();
                Wait(() => groupList.Items.Length == 2);
                var expanded = Find(main, "Agent导航").BoundingRectangle.Width;
                var collapseStarted = Stopwatch.StartNew();
                Find(main, "切换侧栏").AsButton().Invoke();
                Wait(() => collapseStarted.ElapsedMilliseconds >= 225 && Find(main, "Agent导航").BoundingRectangle.Width < expanded / 2);
                main.Patterns.Transform.Pattern.Resize(1080, 720);
                Wait(() => Math.Abs(main.BoundingRectangle.Width - 1080) < 20);
                static double CenterX(System.Drawing.Rectangle rectangle) => rectangle.Left + rectangle.Width / 2.0;
                var sidebarAxis = CenterX(groupList.BoundingRectangle);
                Assert.InRange(CenterX(groupList.SelectedItem!.BoundingRectangle), sidebarAxis - 2, sidebarAxis + 2);
                foreach (var navigation in new[] { "创建群组", "Agent导航", "模型连接导航", "任务与产物导航", "设置导航" })
                    Assert.InRange(CenterX(Find(main, navigation).BoundingRectangle), sidebarAxis - 2, sidebarAxis + 2);
                Assert.True(Find(main, "发起任务").BoundingRectangle.Right <= main.BoundingRectangle.Right);
                main.CaptureWindow(Path.Combine(shots, "native-compact-v13.png"));
                var before = main.BoundingRectangle;
                var from = new System.Drawing.Point(before.Right - 8, before.Bottom - 8);
                Mouse.Drag(from, new System.Drawing.Point(from.X + 90, from.Y + 50), MouseButton.Left);
                Wait(() => main.BoundingRectangle.Width > before.Width + 40 && main.BoundingRectangle.Height > before.Height + 20);
                var draggedWidth = main.BoundingRectangle.Width;
                Find(main, "最大化或还原窗口").AsButton().Invoke();
                Wait(() => main.Patterns.Window.Pattern.WindowVisualState.Value == WindowVisualState.Maximized);
                Assert.True(main.BoundingRectangle.Width >= draggedWidth);
                Find(main, "最大化或还原窗口").AsButton().Invoke();
                Wait(() => main.Patterns.Window.Pattern.WindowVisualState.Value == WindowVisualState.Normal);
                Assert.InRange(main.BoundingRectangle.Width, draggedWidth - 10, draggedWidth + 10);
                Find(main, "Agent导航").AsButton().Invoke();
                Wait(() => main.FindFirstDescendant(c => c.ByName("Agent运行方式")) is not null);
                var dropdown = Find(main, "Agent运行方式").AsComboBox();
                dropdown.Expand();
                Wait(() => dropdown.Items.Length >= 3);
                main.CaptureWindow(Path.Combine(shots, "native-dropdown-v13.png"));
                dropdown.Collapse();
                Find(main, "设置导航").AsButton().Invoke();
                Wait(() => main.FindFirstDescendant(c => c.ByName("保存设置")) is not null || main.FindFirstDescendant(c => c.ByName("输入检查点")) is not null);
                main.Close(); Assert.True(process.WaitForExit(20000)); Assert.Equal(0, process.ExitCode);
                Assert.True(File.Exists(Path.Combine(data, "ui-state.json")));
            }
            using (var restored = Launch(root, data))
            {
                using var app = FlaUI.Core.Application.Attach(restored.Id);
                Window? main = null;
                Wait(() => { main = app.GetMainWindow(automation); return main?.FindFirstDescendant(c => c.ByName("Agent导航")) is not null; });
                Assert.InRange(Find(main!, "Agent导航").BoundingRectangle.Width, 35, 100);
                Find(main!, "切换侧栏").AsButton().Invoke();
                Wait(() => Find(main!, "Agent导航").BoundingRectangle.Width > 160);
                TestWindow.BringAboveOverlays(main!).CaptureWindow(Path.Combine(shots, "native-sidebar-expanded-v13.png"));
                main!.Close(); Assert.True(restored.WaitForExit(20000)); Assert.Equal(0, restored.ExitCode);
            }
        }
        finally
        {
            foreach (var id in _started)
            {
                try { using var own = Process.GetProcessById(id); if (!own.HasExited) { own.CloseMainWindow(); if (!own.WaitForExit(5000)) own.Kill(true); } }
                catch (ArgumentException) { }
            }
            SetThreadDpiAwarenessContext(previousDpi);
        }
    }
    private Process Launch(string root, string data, bool demo = true)
    {
        var info = DesktopLaunch.Create(root);
        info.ArgumentList.Add("--data");
        info.ArgumentList.Add(data);
        if (demo)
        {
            foreach (var arg in new[] { "--demo-workspace", "--page", "chat" }) info.ArgumentList.Add(arg);
        }
        var process = Process.Start(info)!; _started.Add(process.Id); return process;
    }
    private static AutomationElement Find(AutomationElement main, string name)
        => main.FindFirstDescendant(c => c.ByName(name)) ?? throw new InvalidOperationException("缺少控件：" + name);
    private static void Wait(Func<bool> condition, Func<string>? detail = null)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < 20) { if (condition()) return; Thread.Sleep(80); }
        Assert.True(condition(), "等待窗口布局状态超时。" + (detail is null ? "" : " " + detail()));
    }
    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "AgentWorkspace.sln"))) return folder.FullName;
        throw new DirectoryNotFoundException();
    }
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
