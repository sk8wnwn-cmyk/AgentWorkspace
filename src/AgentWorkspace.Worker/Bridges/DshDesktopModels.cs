using System.Windows.Automation;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Worker.Bridges;

internal static partial class DshDesktopWindow
{
    private static readonly PropertyCondition Buttons = new(AutomationElement.ControlTypeProperty, ControlType.Button);
    private static readonly PropertyCondition MenuItems = new(AutomationElement.ControlTypeProperty, ControlType.MenuItem);
    private static readonly PropertyCondition Groups = new(AutomationElement.ControlTypeProperty, ControlType.Group);
    private static readonly PropertyCondition RadioButtons = new(AutomationElement.ControlTypeProperty, ControlType.RadioButton);

    internal static List<DshDesktopModelOption> ListModels(DshSessionOption? session, CancellationToken ct)
    {
        var previous = GetForegroundWindow();
        var (window, handle) = session is null || session.IsBlank ? OpenWindow(ct) : OpenSession(session, ct);
        var title = window.Current.Name;
        bool Current() => session is null || session.IsBlank
            ? GetForegroundWindow() == handle && window.Current.Name == title
            : IsCurrentSession(window, handle, session);
        try
        {
            return WithModelMenu(window, Current, menu =>
                ReadModelRows(menu).Select(row => session is null ? row.Option with { IsCurrent = false } : row.Option).ToList(), ct);
        }
        finally { RestoreFocus(previous, handle); }
    }

    private static void ApplyModel(AutomationElement window, Func<bool> isCurrent, string provider, string model, CancellationToken ct)
    {
        var changed = WithModelMenu(window, isCurrent, menu =>
        {
            var row = FindModel(menu, provider, model);
            if (row.Option.IsCurrent) return false;
            RequireCurrent(isCurrent, ct);
            ((InvokePattern)row.Element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            return true;
        }, ct);
        if (!changed) return;

        // The picker UI applies the selection asynchronously. Check the actual radio
        // state because two channels can expose the same model display name.
        var applied = WithModelMenu(window, isCurrent, menu => FindModel(menu, provider, model).Option.IsCurrent, ct);
        if (!applied) throw Problem("DSH 未确认选中的渠道和模型。请检查该模型是否可用，再继续。");
    }

    private static ModelRow FindModel(AutomationElement menu, string provider, string model)
    {
        var matches = ReadModelRows(menu).Where(row => row.Option.Provider == provider && row.Option.Model == model).ToArray();
        return matches.Length == 1 ? matches[0] : throw Problem("DSH 渠道或模型已不可用，或存在同名条目。请刷新模型列表。");
    }

    private static T WithModelMenu<T>(AutomationElement window, Func<bool> isCurrent, Func<AutomationElement, T> read, CancellationToken ct)
    {
        RequireCurrent(isCurrent, ct);
        var trigger = window.FindAll(TreeScope.Descendants, Buttons).Cast<AutomationElement>()
            .FirstOrDefault(e => !e.Current.IsOffscreen && e.Current.Name.StartsWith("选择模型", StringComparison.Ordinal));
        if (trigger is null || !trigger.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern))
            throw Problem("未找到 DSH 模型选择器。请确认 DSH 版本及会话界面。");
        var chooser = (ExpandCollapsePattern)pattern;
        try
        {
            if (chooser.Current.ExpandCollapseState == ExpandCollapseState.Expanded) chooser.Collapse();
            chooser.Expand();
            var cell = AwaitModelElement(() => window.FindAll(TreeScope.Descendants, MenuItems).Cast<AutomationElement>()
                .FirstOrDefault(e => !e.Current.IsOffscreen && (e.Current.Name == "模型" || e.Current.Name.StartsWith("模型 ", StringComparison.Ordinal))),
                isCurrent, ct);
            ((InvokePattern)cell.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            var menu = AwaitModelElement(() =>
            {
                var candidate = window.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu),
                    new PropertyCondition(AutomationElement.NameProperty, "模型")));
                return candidate is not null && candidate.FindFirst(TreeScope.Descendants, RadioButtons) is not null ? candidate : null;
            }, isCurrent, ct);
            RequireCurrent(isCurrent, ct);
            return read(menu);
        }
        finally
        {
            try
            {
                if (isCurrent() && chooser.Current.ExpandCollapseState == ExpandCollapseState.Expanded) chooser.Collapse();
            }
            catch (InvalidOperationException) { /* DSH already closed the picker */ }
        }
    }

    private static AutomationElement AwaitModelElement(Func<AutomationElement?> find, Func<bool> isCurrent, CancellationToken ct)
    {
        for (var i = 0; i < 35; i++)
        {
            RequireCurrent(isCurrent, ct);
            if (find() is { } element) return element;
            Delay(150, ct);
        }
        throw Problem("DSH 未显示可用模型。请检查 DSH 的登录状态或已配置渠道，再刷新。");
    }

    private static void RequireCurrent(Func<bool> isCurrent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!isCurrent()) throw Problem("DSH 前台会话已切换，请回到 Agent Workspace 重试。");
    }

    private sealed record ModelRow(DshDesktopModelOption Option, AutomationElement Element);

    private static IEnumerable<ModelRow> ReadModelRows(AutomationElement menu)
    {
        foreach (AutomationElement group in menu.FindAll(TreeScope.Children, Groups))
        {
            var provider = group.Current.Name;
            if (string.IsNullOrWhiteSpace(provider) || provider.Length > 128) continue;
            foreach (AutomationElement radio in group.FindAll(TreeScope.Descendants, RadioButtons))
            {
                var model = radio.Current.Name;
                if (!radio.Current.IsEnabled || string.IsNullOrWhiteSpace(model) || model.Length > 128 ||
                    !radio.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selected)) continue;
                yield return new(new(provider, model, ((SelectionItemPattern)selected).Current.IsSelected), radio);
            }
        }
    }
}
