using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Worker.Bridges;

internal static partial class DshDesktopWindow
{
    private static readonly PropertyCondition TreeItems = new(AutomationElement.ControlTypeProperty, ControlType.TreeItem);
    private static readonly PropertyCondition Edits = new(AutomationElement.ControlTypeProperty, ControlType.Edit);

    private static (AutomationElement Window, IntPtr Handle) OpenBlankForBinding(string workspace, DshSessionOption session, CancellationToken ct)
    {
        var (window, handle) = OpenWindow(ct);
        var before = DshSessionReader.WorkspaceAsync(workspace, ct).GetAwaiter().GetResult();
        SelectBlank(window, handle, workspace, before, session.Id, ct);
        return (window, handle);
    }

    private static DshSessionOption SelectBlank(AutomationElement window, IntPtr handle, string workspace, DshWorkspaceOption before,
        string? expectedId, CancellationToken ct)
    {
        if (GetForegroundWindow() != handle) throw Problem("DSH 窗口焦点变化，已暂停创建会话。");
        ExpandSidebar(window, ct);
        var create = window.FindAll(TreeScope.Descendants, Buttons).Cast<AutomationElement>()
            .FirstOrDefault(e => !e.Current.IsOffscreen && e.Current.Name == "新建会话" && e.Current.ClassName.Contains("_newSession"));
        var alreadySelected = before.Registered && IsSelectedBlank(window, handle, before.Title);
        if (!alreadySelected)
        {
            if (create is null || !create.Current.IsEnabled) throw Problem("未找到 DSH 的新建会话按钮。");
            ((InvokePattern)create.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        var picker = WaitForElement(() => VisibleNamed(window, "选择工作区", ControlType.Button), "未找到 DSH 新会话的工作区选择器。", ct);
        if (!before.Registered || !IsSelectedBlank(window, handle, before.Title))
        {
            if (GetForegroundWindow() != handle) throw Problem("DSH 窗口焦点变化，已暂停选择工作区。");
            ((ExpandCollapsePattern)picker.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
            var title = before.Registered ? before.Title : "添加工作区…";
            var entry = WaitForElement(() => VisibleNamed(window, title, ControlType.MenuItem), "未找到所选的 DSH 工作区。", ct);
            ((InvokePattern)entry.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            if (!before.Registered) SelectNativeFolder(window, handle, workspace, ct);
        }
        var previousIds = before.Sessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < 12; i++)
        {
            if (GetForegroundWindow() != handle) throw Problem("DSH 窗口焦点变化，已暂停绑定新会话。");
            var target = DshSessionReader.WorkspaceAsync(workspace, ct).GetAwaiter().GetResult();
            if (target.Registered && IsSelectedBlank(window, handle, target.Title))
            {
                var blank = target.Sessions.Where(s => s.IsBlank).ToArray();
                var newBlank = blank.Where(s => !previousIds.Contains(s.Id)).ToArray();
                var candidate = newBlank.Length == 1 ? newBlank[0] : blank.Length == 1 ? blank[0] : null;
                if (candidate is not null)
                {
                    if (expectedId is not null && candidate.Id != expectedId)
                        throw Problem("原 DSH 会话未能重新打开，已保留绑定。");
                    var edit = InputBox(window);
                    if (edit is not null && ((ValuePattern)edit.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Length == 0)
                        return candidate;
                    throw Problem("DSH 新会话里有未发送的草稿，已保留草稿。");
                }
            }
            Delay(180, ct);
        }
        throw Problem("无法确认新 DSH 会话属于所选目录，请检查 DSH 中的工作区。");
    }

    private static bool IsSelectedBlank(AutomationElement window, IntPtr handle, string workspaceTitle)
    {
        if (GetForegroundWindow() != handle || window.Current.Name != "DeepSeek Harness" ||
            VisibleNamed(window, "选择工作区", ControlType.Button) is null) return false;
        var matchedWorkspace = false;
        foreach (AutomationElement item in window.FindAll(TreeScope.Descendants, TreeItems))
        {
            var current = item.Current;
            if (current.ClassName.Contains("_projectRow")) matchedWorkspace = current.Name == workspaceTitle;
            else if (matchedWorkspace && current.ClassName.Contains("_sessionRow") && current.Name == "新会话" &&
                     item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection) &&
                     ((SelectionItemPattern)selection).Current.IsSelected) return true;
        }
        return false;
    }

    private static AutomationElement FindSessionRow(AutomationElement window, IntPtr handle, DshSessionOption session, CancellationToken ct)
    {
        ExpandSidebar(window, ct);
        if (session.IsBlank && IsSelectedBlank(window, handle, session.WorkspaceTitle)) return Row(window, session);
        var tree = Named(window, "会话") ?? throw Problem("未找到 DSH 工作区会话列表。");
        for (var i = 0; i < 24; i++)
        {
            if (GetForegroundWindow() != handle) throw Problem("DSH 窗口焦点变化，已暂停选择会话。");
            try { return Row(window, session); }
            catch (AgentWorkspace.Domain.DomainException) when (!session.IsBlank) { }
            var project = tree.FindAll(TreeScope.Descendants, TreeItems).Cast<AutomationElement>()
                .SingleOrDefault(e => e.Current.ClassName.Contains("_projectRow") && e.Current.Name == session.WorkspaceTitle);
            if (project is null) break;
            var expand = (ExpandCollapsePattern)project.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            if (expand.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
            {
                expand.Expand();
                Delay(200, ct);
                continue;
            }

            // Overflow controls are siblings of the workspace's visible rows.
            var inside = false;
            AutomationElement? more = null;
            foreach (AutomationElement element in tree.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            {
                var current = element.Current;
                if (current.ClassName.Contains("_projectRow"))
                {
                    if (inside) break;
                    inside = current.Name == session.WorkspaceTitle;
                }
                if (inside && current.ControlType == ControlType.Button && current.Name.StartsWith("展开其余 ", StringComparison.Ordinal))
                { more = element; break; }
            }
            if (more is null) break;
            ((InvokePattern)more.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            Delay(160, ct);
        }
        return Row(window, session);
    }

    private static void ExpandSidebar(AutomationElement window, CancellationToken ct)
    {
        if (VisibleNamed(window, "展开侧边栏", ControlType.Button) is not { } sidebar) return;
        ((InvokePattern)sidebar.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        WaitForElement(() => Named(window, "会话"), "未找到展开后的 DSH 会话列表。", ct);
    }

    private static void ApplyPermission(AutomationElement window, IntPtr handle, DshSessionOption session, string required, CancellationToken ct)
    {
        if (VisibleNamed(window, "访问模式，当前：" + required, ControlType.Button) is not null) return;
        if (!IsCurrentSession(window, handle, session)) throw Problem("DSH 会话或窗口发生变化，已暂停配置权限。");
        var trigger = window.FindAll(TreeScope.Descendants, Buttons).Cast<AutomationElement>()
            .FirstOrDefault(e => !e.Current.IsOffscreen && e.Current.Name.StartsWith("访问模式，当前：", StringComparison.Ordinal));
        if (trigger is null) throw Problem("未找到 DSH 会话权限按钮。");
        ((InvokePattern)trigger.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        var selection = WaitForElement(() => VisibleNamed(window, required, ControlType.MenuItem), "DSH 未提供所选的会话权限。", ct);
        if (!IsCurrentSession(window, handle, session)) throw Problem("DSH 会话或窗口发生变化，已暂停配置权限。");
        ((InvokePattern)selection.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    private static AutomationElement? InputBox(AutomationElement window) => window.FindAll(TreeScope.Descendants, Edits).Cast<AutomationElement>()
        .FirstOrDefault(e => !e.Current.IsOffscreen &&
            (e.Current.Name.StartsWith("描述你想要构建的内容,", StringComparison.Ordinal) ||
             e.Current.Name.StartsWith("发消息或创建任务,", StringComparison.Ordinal)));

    private static AutomationElement? VisibleNamed(AutomationElement window, string name, ControlType type) =>
        window.FindAll(TreeScope.Descendants, new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
            new PropertyCondition(AutomationElement.ControlTypeProperty, type))).Cast<AutomationElement>()
            .FirstOrDefault(e => !e.Current.IsOffscreen && e.Current.IsEnabled);

    private static AutomationElement WaitForElement(Func<AutomationElement?> find, string error, CancellationToken ct)
    {
        for (var i = 0; i < 35; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { if (find() is { } element) return element; }
            catch (ElementNotAvailableException) { /* DSH is replacing this part of the UI tree */ }
            Delay(150, ct);
        }
        throw Problem(error);
    }

    private static void SelectNativeFolder(AutomationElement window, IntPtr mainWindow, string workspace, CancellationToken ct)
    {
        var dialog = WaitForElement(() =>
        {
            var foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero || foreground == mainWindow) return null;
            var candidate = AutomationElement.FromHandle(foreground);
            return candidate.Current.ProcessId == window.Current.ProcessId && candidate.Current.ClassName == "#32770" &&
                candidate.Current.Name == "选择文件夹" && GetWindow(foreground, 4) == mainWindow ? candidate : null;
        }, "未找到 DSH 打开的 Windows 文件夹选择窗口。", ct);
        var handle = (IntPtr)dialog.Current.NativeWindowHandle;
        var submitted = false;
        for (var i = 0; i < 25 && GetForegroundWindow() == handle; i++)
        {
            Delay(120, ct);
            var edit = GetDlgItem(handle, 1152);
            var accept = GetDlgItem(handle, 1);
            if (edit == IntPtr.Zero || accept == IntPtr.Zero || GetForegroundWindow() != handle) continue;

            SendWindowText(edit, 0x000c, IntPtr.Zero, workspace);
            var value = new StringBuilder(Math.Max(1024, workspace.Length + 1));
            ReadWindowText(edit, 0x000d, (IntPtr)value.Capacity, value);
            if (value.ToString() != workspace || GetForegroundWindow() != handle) continue;
            submitted = PostMessage(accept, 0x00f5, IntPtr.Zero, IntPtr.Zero);
            break;
        }
        if (!submitted) throw Problem("无法确认选中的 DSH 工作目录。");
        for (var i = 0; i < 40 && GetForegroundWindow() == handle; i++) Delay(150, ct);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendWindowText(IntPtr window, uint message, IntPtr parameter, string value);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr ReadWindowText(IntPtr window, uint message, IntPtr parameter, StringBuilder value);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr parameter, IntPtr value);
}
