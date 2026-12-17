using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Worker.Bridges;

internal static partial class DshDesktopWindow
{
    private static DomainException Problem(string message) => new("DshWindow", message);
    private static AutomationElement? Named(AutomationElement root, string name) =>
        root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
    private static AutomationElement? Window(string exe)
    {
        foreach (var process in Process.GetProcessesByName("DeepSeek Harness"))
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle != 0 && string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)
                        && process.MainWindowTitle.EndsWith("DeepSeek Harness", StringComparison.OrdinalIgnoreCase))
                        return AutomationElement.FromHandle(process.MainWindowHandle);
                }
                catch (InvalidOperationException) { }
            }
        }
        return null;
    }

    private static AutomationElement Row(AutomationElement window, DshSessionOption session)
    {
        var tree = Named(window, "会话") ?? throw Problem("请在 DSH 展开左侧会话列表。");
        var items = tree.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem));
        var matches = new List<AutomationElement>();
        var inWorkspace = false;
        foreach (AutomationElement item in items)
        {
            var c = item.Current;
            if (c.ClassName.Contains("_projectRow")) inWorkspace = c.Name == session.WorkspaceTitle;
            else if (inWorkspace && c.ClassName.Contains("_sessionRow") &&
                     (c.Name == session.Title || c.Name.StartsWith(session.Title + " ", StringComparison.Ordinal))) matches.Add(item);
        }
        if (matches.Count != 1) throw Problem("请在 DSH 左栏展开对应工作区和会话（含「展开其余会话」），并确保会话名可区分。");
        return matches[0];
    }

    private static (AutomationElement Window, IntPtr Handle) OpenWindow(CancellationToken ct)
    {
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero) throw Problem("Windows 已锁屏或有安全桌面，请解锁后点击继续。尚未发送到 DSH。");
        CloseDesktop(desktop);
        var exe = DshSessionReader.Executable();
        var window = Window(exe);
        if (window is null)
        {
            using var launcher = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            for (int i = 0; i < 50 && window is null; i++) { Delay(200, ct); window = Window(exe); }
        }
        if (window is null) throw Problem("请打开并登录 DeepSeek Harness 桌面窗口，再继续。");
        var handle = (IntPtr)window.Current.NativeWindowHandle;
        if (IsIconic(handle)) ShowWindowAsync(handle, 9);
        for (var i = 0; i < 20 && GetForegroundWindow() != handle; i++)
        {
            SetForegroundWindow(handle);
            Delay(150, ct);
        }
        if (GetForegroundWindow() != handle) throw Problem("Windows 未将 DSH 切到前台，请回到 Agent Workspace 点击继续。");
        return (window, handle);
    }

    private static (AutomationElement Window, IntPtr Handle) OpenSession(DshSessionOption session, CancellationToken ct)
    {
        var (window, handle) = OpenWindow(ct);
        var row = FindSessionRow(window, handle, session, ct);
        var selection = (SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern);
        if (!selection.Current.IsSelected) selection.Select();
        for (var i = 0; i < 35 && !IsCurrentSession(window, handle, session); i++) Delay(150, ct);
        if (!IsCurrentSession(window, handle, session))
            throw Problem("请将 DSH 窗口置于前台并展开绑定会话，再继续。");
        return (window, handle);
    }

    private static bool IsCurrentSession(AutomationElement window, IntPtr handle, DshSessionOption session)
    {
        if (GetForegroundWindow() != handle || window.Current.Name != (session.IsBlank ? "DeepSeek Harness" : session.Title + " — DeepSeek Harness")) return false;
        return ((SelectionItemPattern)Row(window, session).GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;
    }

    internal static void Deliver(string workspace, DshSessionOption? session, DialogueSeat seat, string text,
        Action<string> bind, Action prepare, Action recordIntent, CancellationToken ct)
    {
        if (text.Length > 64000) throw Problem("待发送上下文超过 64000 字，请缩短任务。");
        var previous = GetForegroundWindow();
        var (window, handle) = session is null ? OpenWindow(ct) :
            session.IsBlank ? OpenBlankForBinding(workspace, session, ct) : OpenSession(session, ct);
        try
        {
            if (session is null)
            {
                var before = DshSessionReader.WorkspaceAsync(workspace, ct).GetAwaiter().GetResult();
                session = SelectBlank(window, handle, workspace, before, expectedId: null, ct);
                bind(session.Id);
            }
            DeliverToCurrentSession(window, handle, session, seat, text, prepare, recordIntent, ct);
        }
        finally { RestoreFocus(previous, handle); }
    }

    private static void RestoreFocus(IntPtr previous, IntPtr dshWindow)
    {
        if (previous != IntPtr.Zero && previous != dshWindow && GetForegroundWindow() == dshWindow)
            SetForegroundWindow(previous);
    }

    private static void DeliverToCurrentSession(AutomationElement window, IntPtr handle, DshSessionOption session, DialogueSeat seat,
        string text, Action prepare, Action recordIntent, CancellationToken ct)
    {
        string permission = seat.Permission switch {
            "read-only" => "仅可查看", "workspace-write" => "工作区内修改", "danger-full-access" => "完全权限",
            _ => throw Problem("请设置明确的访问权限。") };
        if (seat.DesktopSessionManaged) ApplyPermission(window, handle, session, permission, ct);
        bool TargetReady()
        {
            if (!IsCurrentSession(window, handle, session)) return false;
            if (Named(window, "访问模式，当前：" + permission) is null) return false;
            if (seat.Model.Length == 0 || seat.DesktopModelProvider.Length > 0) return true;
            var buttons = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            return buttons.Cast<AutomationElement>().Any(e => e.Current.Name.Split('，').Contains("当前 " + seat.Model));
        }
        for (var i = 0; i < 35 && !TargetReady(); i++) Delay(150, ct);
        if (!TargetReady()) throw Problem("请将 DSH 切到前台，确认会话名称、模型及权限与群席位一致，再继续。");

        AutomationElement Composer() => InputBox(window)
            ?? throw Problem("找不到 DSH 消息输入框。");
        string Draft() => ((ValuePattern)Composer().GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        // Chromium may add visual line breaks to the accessibility value.
        string DraftText() => Draft().Replace("\r", "").Replace("\n", "");
        bool DraftMatches() => DraftText() == text;
        if (!string.IsNullOrWhiteSpace(Draft()) && !DraftMatches())
            throw Problem("DSH 输入框内有其他草稿。请先处理草稿，再继续。");
        if (seat.DesktopModelProvider.Length > 0)
        {
            ApplyModel(window, () => IsCurrentSession(window, handle, session), seat.DesktopModelProvider, seat.Model, ct);
            if (!TargetReady() || (!string.IsNullOrWhiteSpace(Draft()) && !DraftMatches()))
                throw Problem("选择模型后 DSH 会话或草稿有变化，请核对后继续。");
        }
        prepare();
        if (!DraftMatches())
        {
            var edit = Composer();
            edit.SetFocus();
            Delay(100, ct);
            if (!Automation.Compare(edit, AutomationElement.FocusedElement) || !TargetReady()) throw Problem("DSH 输入焦点变化，已停止投递。");
            for (var offset = 0; offset < text.Length;)
            {
                if (GetForegroundWindow() != handle || !Automation.Compare(Composer(), AutomationElement.FocusedElement))
                    throw Problem("DSH 输入焦点变化，已暂停。");
                var end = Math.Min(text.Length, offset + 192);
                if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
                TypeUnicode(text[offset..end]);
                var expected = text[..end];
                for (var i = 0; i < 30 && DraftText() != expected; i++) Delay(80, ct);
                if (DraftText() != expected)
                    throw Problem("DSH 没有完整接收任务文字，已暂停且尚未发送。");
                offset = end;
            }
        }
        if (!DraftMatches() || !TargetReady()) throw Problem("DSH 草稿或窗口已变化，未点击发送。请核对草稿。");
        var send = Named(window, "发送消息");
        if (send is null || !send.Current.IsEnabled) throw Problem("DSH 发送按钮不可用，请检查当前会话。");
        var invoke = (InvokePattern)send.GetCurrentPattern(InvokePattern.Pattern);
        ct.ThrowIfCancellationRequested();
        recordIntent();
        if (!TargetReady() || !DraftMatches()) throw Problem("发送前窗口或草稿已变化，已保留投递记录，请核对原会话。");
        invoke.Invoke();
    }

    private static void Delay(int ms, CancellationToken ct) { if (ct.WaitHandle.WaitOne(ms)) ct.ThrowIfCancellationRequested(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct Key { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public Key Key; }
    private static void TypeUnicode(string text)
    {
        var events = new Input[text.Length * 2];
        for (var i = 0; i < text.Length; i++)
        {
            events[2 * i] = new Input { Type = 1, Key = new Key { Scan = text[i], Flags = 4 } };
            events[2 * i + 1] = new Input { Type = 1, Key = new Key { Scan = text[i], Flags = 6 } };
        }
        if (SendInput((uint)events.Length, events, Marshal.SizeOf<Input>()) != events.Length)
            throw Problem("Windows 未完成 DSH 输入，请核对原会话的草稿。");
    }

    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
