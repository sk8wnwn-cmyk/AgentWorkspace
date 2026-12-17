using System.Windows.Automation;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Worker.Bridges;

internal static partial class DshDesktopWindow
{
    internal static void DecideApproval(DshSessionOption session, DshToolApproval approval, bool allow,
        Action verifyPending, Action beforeClick, CancellationToken ct)
    {
        var previous = GetForegroundWindow();
        var (window, handle) = OpenSession(session, ct);
        try
        {
            var click = WaitForElement(() => FindApprovalButton(window, approval, allow),
                "DSH 未显示可核对的审批卡片。请检查该请求是否仍在等待。", ct);
            verifyPending();
            if (!IsCurrentSession(window, handle, session) || FindApprovalButton(window, approval, allow) is not { } current ||
                !Automation.Compare(click, current))
                throw Problem("DSH 审批卡片已变化，请重新检查请求。");
            ct.ThrowIfCancellationRequested();
            beforeClick();
            ((InvokePattern)current.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        finally { RestoreFocus(previous, handle); }
    }

    private static AutomationElement? FindApprovalButton(AutomationElement window, DshToolApproval approval, bool allow)
    {
        var controls = window.FindAll(TreeScope.Descendants, Buttons).Cast<AutomationElement>()
            .Where(e => !e.Current.IsOffscreen && e.Current.IsEnabled && e.Current.Name == (allow ? "允许一次" : "拒绝")).ToArray();
        if (controls.Length != 1) return null;
        var button = controls[0];
        for (var parent = TreeWalker.RawViewWalker.GetParent(button); parent is not null;
             parent = TreeWalker.RawViewWalker.GetParent(parent))
        {
            if (Named(parent, "审批详情") is not { } detail || Named(parent, "等待审批") is null) continue;
            var description = detail.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                .Cast<AutomationElement>().Select(e => e.Current.Name);
            var expected = NormalizeApprovalText(approval.Reason);
            if (expected.Length == 0) expected = NormalizeApprovalText($"工具 {approval.ToolName} 请求越权执行");
            var shown = NormalizeApprovalText(string.Join(" ", description));
            return expected.Length != 0 && shown.Contains(expected, StringComparison.Ordinal) ? button : null;
        }
        return null;
    }

    private static string NormalizeApprovalText(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
}
