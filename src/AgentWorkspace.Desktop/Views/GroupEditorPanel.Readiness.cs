using System.Windows.Automation;
using System.Windows.Controls;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class GroupEditorPanel
{
    private sealed record SeatRow(string Name, string Role, string Status, bool NeedsSetup, AgentIdentity Identity);

    private void UpdateReadiness()
    {
        if (_initializing || _avatarOnly) return;
        foreach (ListBoxItem row in SeatList.Items)
            RenderSeatReadiness(row, CurrentSeat(row));
    }

    private DialogueSeat CurrentSeat(ListBoxItem row)
    {
        var seat = (DialogueSeat)row.Tag;
        return ReferenceEquals(seat, _editingSeat) && !_loadingSeat
            ? seat with { Name = SeatName.Text.Trim(), Engine = Value(Engine), Stage = SelectedStage }
            : seat;
    }

    private void RenderSeatReadiness(ListBoxItem row, DialogueSeat seat)
    {
        var issue = seat.Name.Length == 0 ? "待命名" : seat.Engine.Length == 0 ? "待选引擎" : null;
        if (issue is null)
        {
            if (_activeSource == DialogueSource.External && !ExternalEngineAvailable(seat.Engine))
                issue = DetectionLabel(seat.Engine) ?? "待检测";
            if (_activeSource == DialogueSource.Application && seat.Engine != "demo" &&
                !_providers.Any(provider => provider.Id == seat.Engine && provider.Enabled))
                issue = "连接不可用";
        }
        var display = new SeatRow(seat.Name.Length == 0 ? "未命名对话" : seat.Name,
            Labels.StageName(seat.Stage) ?? "未分工", issue ?? (seat.Engine == "demo" ? "离线演示" : ""), issue is not null,
            new AgentIdentity(AgentIdentity.BrandFor(seat.Engine, !seat.IsExternal), "·", "#E1EDFF", ""));
        if (Equals(row.Content, display)) return;
        row.Content = display;
        AutomationProperties.SetName(row, $"{display.Role} · {display.Name}");
        AutomationProperties.SetHelpText(row, display.Status);
        row.ToolTip = display.Status.Length == 0 ? display.Name : $"{display.Name} · {display.Status}";
    }
}
