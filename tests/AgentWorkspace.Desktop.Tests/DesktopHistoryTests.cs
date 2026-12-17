using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed class DesktopHistoryFactAttribute : FactAttribute
{
    public DesktopHistoryFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AGENTWORKSPACE_HISTORY_RUN") != "1")
            Skip = "需要发布版程序及 1000 条隔离历史数据。";
    }
}

public sealed class EarliestDeliveryFactAttribute : FactAttribute
{
    public EarliestDeliveryFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AGENTWORKSPACE_EARLIEST_DELIVERY_RUN") != "1")
            Skip = "需要发布版程序及 21 轮、101 条产物的隔离夹具。";
    }
}

public sealed class DesktopHistoryTests
{
    [DesktopHistoryFact]
    public void NativeHistory_CanSwitchScrollSearchAndKeepDraft()
    {
        var program = Environment.GetEnvironmentVariable("AGENTWORKSPACE_HISTORY_EXE")!;
        var data = Environment.GetEnvironmentVariable("AGENTWORKSPACE_HISTORY_DATA")!;
        var outDir = Directory.CreateDirectory(Environment.GetEnvironmentVariable("AGENTWORKSPACE_HISTORY_EVIDENCE")!).FullName;
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(data);
        var startup = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        using var app = FlaUI.Core.Application.Attach(process.Id);
        using var automation = new UIA3Automation();
        var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            Window? main = null;
            WaitFor(() => (main = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByName("群组列表"))?.AsListBox().Items.Length >= 2);
            Find(main!, "群组列表").AsListBox().Items.Single(item => item.Name == "方案协作组").Select();
            WaitFor(() => main!.FindFirstDescendant(c => c.ByName("群消息列表")) is not null);
            var startupMs = startup.Elapsed.TotalMilliseconds;
            var window = TestWindow.BringAboveOverlays(main!);
            var groups = Find(window, "群组列表").AsListBox();
            var history = groups.SelectedItem!;
            var other = groups.Items.Single(item => item.Name == "历史对照群");
            Find(window, "消息输入框").AsTextBox().Text = "切群后保留这条草稿";
            var switches = new List<double>();
            var scrolls = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var t = Stopwatch.StartNew();
                other.Select();
                WaitFor(() => Find(window, "消息输入框").AsTextBox().Text == "");
                history.Select();
                WaitFor(() => Find(window, "消息输入框").AsTextBox().Text == "切群后保留这条草稿");
                switches.Add(t.Elapsed.TotalMilliseconds);
                var scroll = Find(window, "群消息列表").Patterns.Scroll.Pattern;
                WaitFor(() => scroll.VerticallyScrollable.Value);
                t.Restart();
                scroll.SetScrollPercent(-1, 52);
                WaitFor(() => scroll.VerticalScrollPercent.Value is > 45 and < 60);
                scrolls.Add(t.Elapsed.TotalMilliseconds);
            }

            bool useMenu = Environment.GetEnvironmentVariable("AGENTWORKSPACE_HISTORY_MENU") == "1";
            if (useMenu)
            {
                Find(window, "群组更多操作").AsButton().Invoke();
                AutomationElement? menuEntry = null;
                WaitFor(() => (menuEntry = window.FindFirstDescendant(c => c.ByName("搜索群消息…").And(c.ByControlType(ControlType.MenuItem)))
                    ?? automation.GetDesktop().FindFirstDescendant(c => c.ByProcessId(process.Id).And(c.ByName("搜索群消息…"))
                        .And(c.ByControlType(ControlType.MenuItem)))) is not null);
                menuEntry!.AsMenuItem().Invoke();
            }
            else
            {
                window.Focus();
                Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
            }
            var query = Find(window, "搜索关键词").AsTextBox();
            query.Text = "历史消息 0000";
            var results = Find(window, "群消息搜索结果");
            WaitFor(() => results.FindFirstDescendant(c => c.ByControlType(ControlType.Button)) is not null);
            var lookup = Stopwatch.StartNew();
            results.FindFirstDescendant(c => c.ByControlType(ControlType.Button))!.AsButton().Invoke();
            var list = Find(window, "群消息列表");
            const string oldest = "隔离历史消息 0000 · 按类别和金额核对 CSV 汇总";
            WaitFor(() => list.FindAllDescendants(c => c.ByControlType(ControlType.Edit))
                .Any(c => c.Patterns.Value.TryGetPattern(out var pattern) && pattern.Value.ValueOrDefault == oldest));
            var locateMs = lookup.Elapsed.TotalMilliseconds;
            Assert.Equal("切群后保留这条草稿", Find(window, "消息输入框").AsTextBox().Text);
            window.CaptureWindow(Path.Combine(outDir, "history-lookup.png"));
            Find(window, "关闭详情面板").AsButton().Invoke();
            Find(window, "首页").AsButton().Invoke();
            WaitFor(() => window.FindFirstDescendant(c => c.ByAutomationId("HomeSearchToggle"))?.IsOffscreen == false);
            window.FindFirstDescendant(c => c.ByAutomationId("HomeSearchToggle"))!.AsButton().Invoke();
            AutomationElement? homeSearch = null;
            WaitFor(() => (homeSearch = window.FindFirstDescendant(c => c.ByAutomationId("HomeMessageSearch")))?.IsOffscreen == false);
            homeSearch!.AsTextBox().Text = "历史消息 0000";
            window.FindFirstDescendant(c => c.ByAutomationId("HomeSearchSubmit"))!.AsButton().Invoke();
            AutomationElement? homeResult = null;
            WaitFor(() => (homeResult = window.FindFirstDescendant(c => c.ByName(oldest).And(c.ByControlType(ControlType.Button)))) is not null);
            window.CaptureWindow(Path.Combine(outDir, "home-history-lookup.png"));
            var homeLookup = Stopwatch.StartNew();
            homeResult!.AsButton().Invoke();
            ListBox? homeFeed = null;
            WaitFor(() =>
            {
                homeFeed = window.FindFirstDescendant(c => c.ByName("群消息列表"))?.AsListBox();
                return homeFeed?.FindAllDescendants(c => c.ByControlType(ControlType.Edit))
                    .Any(c => !c.IsOffscreen && c.Patterns.Value.TryGetPattern(out var pattern) && pattern.Value.ValueOrDefault == oldest) == true;
            });
            var homeLocateMs = homeLookup.Elapsed.TotalMilliseconds;
            list = homeFeed!;
            Assert.Equal("切群后保留这条草稿", Find(window, "消息输入框").AsTextBox().Text);
            var draft = Find(window, "消息输入框").AsTextBox();
            draft.Text = string.Concat(Enumerable.Repeat("隔离执行，按类别汇总并核对金额。", 25));
            Find(window, "发起任务").AsButton().Invoke();
            WaitFor(() => draft.Text.Length == 0);
            WaitFor(() => window.FindFirstDescendant(c => c.ByAutomationId("WorkflowStatus"))?.Name == "协作中");
            draft.Text = "输出期间继续输入这条草稿";
            WaitFor(() => window.FindFirstDescendant(c => c.ByAutomationId("WorkflowStatus"))?.Name == "已完成");
            Assert.Equal("输出期间继续输入这条草稿", draft.Text);
            Assert.Contains(list.FindAllDescendants(c => c.ByControlType(ControlType.Edit)),
                c => c.Patterns.Value.TryGetPattern(out var pattern) && pattern.Value.ValueOrDefault == oldest);
            var windowBounds = window.BoundingRectangle;
            Assert.True(SetCursorPos(windowBounds.Left + 140, windowBounds.Top + 24));
            Thread.Sleep(240);
            TestWindow.CaptureVisibleRegion(windowBounds, Path.Combine(outDir, "history-after-stream.png"));
            var inputRail = Find(window, "输入导航");
            var inputBounds = inputRail.BoundingRectangle;
            var visibleAnchors = inputRail.FindAllDescendants(c => c.ByControlType(ControlType.Button))
                .Where(item => !item.IsOffscreen && inputBounds.Contains(item.BoundingRectangle))
                .OrderBy(item => item.BoundingRectangle.Top).ToArray();
            Assert.InRange(visibleAnchors.Length, 8, 15);
            Assert.All(visibleAnchors, anchor => Assert.InRange(anchor.BoundingRectangle.Height, 10, 16));
            var inputShot = Path.Combine(outDir, "input-rail.png");
            TestWindow.CaptureVisibleRegion(inputBounds, inputShot);
            using var bitmap = new System.Drawing.Bitmap(inputShot);
            var middleAnchor = visibleAnchors[visibleAnchors.Length / 2];
            int midpoint = MarkerContrast(middleAnchor);
            int top = MarkerContrast(visibleAnchors[1]);
            int bottom = MarkerContrast(visibleAnchors[^2]);
            Assert.True(midpoint > top + 20 && midpoint > bottom + 20,
                $"两端标记应淡于中心，实测上端 {top}，中心 {midpoint}，下端 {bottom}");
            var recent = Find(window, "最近操作");
            var recentMarkers = recent.FindAllDescendants(c => c.ByControlType(ControlType.Button));
            Assert.Equal(8, recentMarkers.Length);
            Assert.DoesNotContain(recentMarkers, marker => marker.Name == "1 · 任务");
            var all = Find(window, "查看本轮全部操作");
            TestWindow.CaptureVisibleRegion(System.Drawing.Rectangle.Union(recent.BoundingRectangle, all.BoundingRectangle),
                Path.Combine(outDir, "operation-rail.png"));
            var hoverBounds = middleAnchor.BoundingRectangle;
            var strip = new System.Drawing.Rectangle(hoverBounds.Left, hoverBounds.Top + hoverBounds.Height / 2 - 2, hoverBounds.Width, 5);
            int idleSpan = ScreenMarkerSpan(strip);
            Assert.True(idleSpan >= 4);
            var cursor = middleAnchor.GetClickablePoint();
            Assert.True(SetCursorPos(cursor.X, cursor.Y));
            var hoverWidths = new List<int>();
            for (int frame = 0; frame < 24; frame++)
            {
                hoverWidths.Add(ScreenMarkerSpan(strip));
                Thread.Sleep(12);
            }
            int hoverSpan = hoverWidths[^1];
            bool animateHover = Environment.GetEnvironmentVariable("AGENTWORKSPACE_RAIL_HOVER") == "1";
            if (animateHover)
            {
                Assert.True(hoverSpan >= idleSpan + 8, $"悬停刻度宽度 {hoverSpan}，原宽度 {idleSpan}");
                Assert.Contains(hoverWidths, width => width > idleSpan + 1 && width < hoverSpan - 1);
            }
            else Assert.InRange(hoverSpan, idleSpan - 1, idleSpan + 1);
            Assert.Equal(hoverBounds, middleAnchor.BoundingRectangle);
            TestWindow.CaptureVisibleRegion(windowBounds, Path.Combine(outDir, "rail-hover.png"));
            Assert.True(SetCursorPos(windowBounds.Left + 140, windowBounds.Top + 24));
            WaitFor(() => Math.Abs(ScreenMarkerSpan(strip) - idleSpan) <= 1);
            all.AsButton().Invoke();
            var activity = Find(window, "协作操作详情");
            WaitFor(() => activity.FindFirstDescendant(c => c.ByName("1 · 任务")) is not null);
            window.CaptureWindow(Path.Combine(outDir, "operation-details.png"));
            Find(window, "关闭协作记录").AsButton().Invoke();
            File.WriteAllText(Path.Combine(outDir, "history.json"), JsonSerializer.Serialize(new
            {
                version = FileVersionInfo.GetVersionInfo(program).ProductVersion,
                history = 1000,
                startupMs, locateMs, homeLocateMs, switches, scrolls,
                draftAndOldestPreservedDuringExecution = true,
                searchEntry = useMenu ? "group menu via UI Automation" : "Ctrl+K via physical keyboard injection",
                dpi = GetDpiForWindow(window.Properties.NativeWindowHandle.Value),
                pixels = new { window.BoundingRectangle.Width, window.BoundingRectangle.Height }
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(outDir, "rails.json"), JsonSerializer.Serialize(new
            {
                visibleAnchors = visibleAnchors.Length, contrast = new { top, midpoint, bottom },
                recentOperations = recentMarkers.Length, firstOperationAvailable = true,
                animateHover, idleSpan, hoverSpan, hoverWidths
            }, new JsonSerializerOptions { WriteIndented = true }));
            window.Close();
            Assert.True(process.WaitForExit(15000));

            int MarkerContrast(AutomationElement anchor)
            {
                var bounds = anchor.BoundingRectangle;
                int y = bounds.Top + bounds.Height / 2 - inputBounds.Top;
                int background = Brightness(bitmap.GetPixel(bitmap.Width - 2, y));
                return Enumerable.Range(y - 2, 5)
                    .Max(row => Enumerable.Range(2, bitmap.Width - 4)
                        .Max(x => Math.Abs(Brightness(bitmap.GetPixel(x, row)) - background)));
            }

            static int ScreenMarkerSpan(System.Drawing.Rectangle area)
            {
                using var stripImage = new System.Drawing.Bitmap(area.Width, area.Height);
                using var graphics = System.Drawing.Graphics.FromImage(stripImage);
                graphics.CopyFromScreen(area.Location, System.Drawing.Point.Empty, area.Size);
                int background = Brightness(stripImage.GetPixel(area.Width - 2, area.Height / 2));
                return Enumerable.Range(2, area.Width - 4).Count(x =>
                    Enumerable.Range(0, area.Height).Any(y => Math.Abs(Brightness(stripImage.GetPixel(x, y)) - background) > 12));
            }

            static int Brightness(System.Drawing.Color color) => (color.R + color.G + color.B) / 3;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    [EarliestDeliveryFact]
    public void NativeEarliestExecutionCard_OpensHistoricalDeliveryOutsideSnapshot()
    {
        var program = Environment.GetEnvironmentVariable("AGENTWORKSPACE_EARLIEST_EXE")!;
        var data = Environment.GetEnvironmentVariable("AGENTWORKSPACE_EARLIEST_DATA")!;
        var outDir = Directory.CreateDirectory(Environment.GetEnvironmentVariable("AGENTWORKSPACE_EARLIEST_EVIDENCE")!).FullName;
        var existingNotepadPids = Process.GetProcessesByName("notepad").Select(p => { using (p) return p.Id; }).ToHashSet();
        int? openedPid = null;
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(data);
        using var process = Process.Start(start)!;
        using var app = FlaUI.Core.Application.Attach(process.Id);
        using var automation = new UIA3Automation();
        var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            Window? main = null;
            WaitFor(() => (main = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByName("群组列表"))?.AsListBox()
                .Items.Any(item => item.Name == "历史交付验证群") == true);
            var window = TestWindow.BringAboveOverlays(main!);
            Find(window, "群组列表").AsListBox().Items.Single(item => item.Name == "历史交付验证群").Select();
            WaitFor(() => window.FindFirstDescendant(c => c.ByName("群消息列表")) is not null);

            var expander = Find(window, "执行过程");
            if (expander.Patterns.ExpandCollapse.TryGetPattern(out var expandCollapse) &&
                expandCollapse.ExpandCollapseState.Value != ExpandCollapseState.Expanded)
            {
                expandCollapse.Expand();
            }

            AutomationElement? inspectBtn = null;
            WaitFor(() => (inspectBtn = window.FindFirstDescendant(c =>
                c.ByName("查看关联任务与文件").And(c.ByControlType(ControlType.Button)))) is not null);
            inspectBtn!.AsButton().Invoke();

            WaitFor(() => window.FindFirstDescendant(c => c.ByName("按工作项查看交付")) is not null);
            WaitFor(() => window.FindFirstDescendant(c => c.ByName("最早第 1 轮真实交付验证")) is not null);
            Assert.Null(window.FindFirstDescendant(c => c.ByName("当前无法读取任务记录")));

            var openBtn = Find(window, "打开 earliest-delivery-0261.txt");
            window.CaptureWindow(Path.Combine(outDir, "earliest-delivery-drawer.png"));
            openBtn.AsButton().Invoke();

            WaitFor(() =>
            {
                foreach (var p in Process.GetProcesses())
                {
                    using (p)
                    {
                        if (p.Id == process.Id || existingNotepadPids.Contains(p.Id)) continue;
                        if (p.MainWindowTitle.Contains("earliest-delivery-0261", StringComparison.OrdinalIgnoreCase))
                        {
                            openedPid = p.Id;
                            return true;
                        }
                    }
                }
                return false;
            });

            File.WriteAllText(Path.Combine(outDir, "earliest-delivery.json"), JsonSerializer.Serialize(new
            {
                version = FileVersionInfo.GetVersionInfo(program).ProductVersion,
                fixtureRuns = 21,
                fixtureArtifacts = 101,
                goalDisplayed = "最早第 1 轮真实交付验证",
                fileOpened = "earliest-delivery-0261.txt",
                openedProcessId = openedPid
            }, new JsonSerializerOptions { WriteIndented = true }));

            window.Close();
            Assert.True(process.WaitForExit(15000));
        }
        finally
        {
            if (openedPid is { } pid)
            {
                try
                {
                    using var ext = Process.GetProcessById(pid);
                    if (!ext.HasExited)
                    {
                        ext.CloseMainWindow();
                        if (!ext.WaitForExit(3000)) ext.Kill();
                    }
                }
                catch (ArgumentException) { }
            }
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private static AutomationElement Find(Window window, string name)
    {
        AutomationElement? result = null;
        WaitFor(() => (result = window.FindFirstDescendant(c => c.ByName(name))) is not null);
        return result!;
    }

    private static void WaitFor(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(() =>
        {
            if (condition()) return true;
            Thread.Sleep(25);
            return false;
        }, TimeSpan.FromSeconds(25)), "原生窗口未到达预期状态。");

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
}
