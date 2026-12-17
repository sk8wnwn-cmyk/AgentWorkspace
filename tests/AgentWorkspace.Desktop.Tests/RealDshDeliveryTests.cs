using System.Diagnostics;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed class RealDshDeliveryFactAttribute : FactAttribute
{
    public RealDshDeliveryFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AGENTWORKSPACE_REAL_DSH_UI") != "1")
            Skip = "需要已经完成的隔离 DSH 任务；此测试仅查看交付。";
    }
}

public sealed class RealDshDeliveryTests
{
    [RealDshDeliveryFact]
    public void NativeDeliveryOpensVerifiedFileAndLocatesRealExecution()
    {
        var data = Environment.GetEnvironmentVariable("AGENTWORKSPACE_DSH_DATA")!;
        var executable = Environment.GetEnvironmentVariable("AGENTWORKSPACE_DSH_EXE")!;
        var evidence = Directory.CreateDirectory(Environment.GetEnvironmentVariable("AGENTWORKSPACE_DSH_EVIDENCE")!).FullName;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(data);
        using var process = Process.Start(start)!;
        using var app = FlaUI.Core.Application.Attach(process.Id);
        using var automation = new UIA3Automation();
        try
        {
            Window? main = null;
            Wait(() => (main = app.GetMainWindow(automation))?.FindFirstDescendant(c => c.ByName("群组列表"))?.AsListBox()
                .Items.Any(item => item.Name == "DSH 隔离验收 · 金额汇总") == true);
            var window = TestWindow.BringAboveOverlays(main!);
            var groups = Find(window, "群组列表").AsListBox();
            var group = groups.Items.Single(g => g.Name == "DSH 隔离验收 · 金额汇总");
            group.Select();
            var summary = Find(window, "查看本轮全部交付文件", ControlType.Button);
            window.CaptureWindow(Path.Combine(evidence, "real-completed.png"));
            summary.AsButton().Invoke();
            var tasks = Find(window, "按工作项查看交付");
            var open = Find(window, "打开 HOWTO.txt", ControlType.Button);
            Assert.NotNull(Find(window, "打开 totals.py", ControlType.Button));
            Assert.NotNull(Find(window, "在文件夹中显示 totals.py", ControlType.Button));
            window.CaptureWindow(Path.Combine(evidence, "real-delivery.png"));
            open.AsButton().Invoke();
            Wait(() => Process.GetProcesses().Any(p =>
            {
                using (p) return p.MainWindowTitle.Contains("HOWTO", StringComparison.OrdinalIgnoreCase) && p.Id != process.Id;
            }));
            var locate = tasks.FindAllDescendants(c => c.ByName("定位执行记录").And(c.ByControlType(ControlType.Button)));
            Assert.Equal(5, locate.Length);
            locate[2].AsButton().Invoke();
            Assert.NotNull(Find(window, "执行时间线"));
            window.CaptureWindow(Path.Combine(evidence, "real-execution.png"));
            File.WriteAllText(Path.Combine(evidence, "native-open.json"), JsonSerializer.Serialize(new
            {
                version = FileVersionInfo.GetVersionInfo(executable).ProductVersion,
                file = "HOWTO.txt", openedFromNativeWindow = true, linkedExecution = true, totalsFileVisible = true
            }, new JsonSerializerOptions { WriteIndented = true }));
            window.Close();
            Assert.True(process.WaitForExit(15000));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static AutomationElement Find(Window window, string name, ControlType? type = null)
    {
        AutomationElement? match = null;
        Wait(() => (match = window.FindFirstDescendant(c =>
            type is { } target ? c.ByName(name).And(c.ByControlType(target)) : c.ByName(name))) is not null);
        return match!;
    }

    private static void Wait(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(() =>
        {
            if (condition()) return true;
            Thread.Sleep(25);
            return false;
        }, TimeSpan.FromSeconds(25)), "原生交付验收未到达预期状态。");
}
