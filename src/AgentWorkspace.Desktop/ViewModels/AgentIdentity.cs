using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.ViewModels;

public enum AgentBrand { Initial, BuiltIn, Codex, DeepSeekHarness, Claude, CCHaha, DevEco, OpenCode, WorkBuddy, WorkBuddyAI, Antigravity, Doubao, Qoder, ZCode }

public sealed record AgentIdentity(AgentBrand Brand, string Initial, string Color, string Role)
{
    public static AgentIdentity From(AgentDefinition? agent, string initial, string color, DialogueStage? taskStage = null)
    {
        var brand = BrandFor(agent?.Seat?.Engine, agent?.Runtime == RuntimeKind.BuiltIn);
        var role = agent is { Role: "主控", SeatGroupId: not null } ? "主控"
            : Labels.StageName(taskStage ?? agent?.Seat?.Stage) ?? agent?.Role ?? "";
        return new(brand, initial, color, role);
    }

    public static AgentBrand BrandFor(string? engine, bool builtIn = false) => engine switch
        {
            "codex" => AgentBrand.Codex,
            "dsh" or "dsh-desktop" => AgentBrand.DeepSeekHarness,
            "claude" => AgentBrand.Claude,
            "claude-haha" => AgentBrand.CCHaha,
            "deveco" => AgentBrand.DevEco,
            "opencode" => AgentBrand.OpenCode,
            "workbuddy" => AgentBrand.WorkBuddy,
            "workbuddy-ai" => AgentBrand.WorkBuddyAI,
            "antigravity" => AgentBrand.Antigravity,
            "doubao" => AgentBrand.Doubao,
            "qoder" or "qoder-cn" => AgentBrand.Qoder,
            "zcode" => AgentBrand.ZCode,
            _ when builtIn => AgentBrand.BuiltIn,
            _ => AgentBrand.Initial
        };
}
