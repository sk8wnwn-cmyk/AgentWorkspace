using System.Text.Json.Serialization;

namespace AgentWorkspace.Domain;

public enum DialogueSource { Application, External }

public enum DialogueStage { Plan, Execute, Review }

public sealed record DialogueSeat
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Engine { get; set; } = "demo";
    public DialogueStage Stage { get; set; } = DialogueStage.Execute;
    public string Instructions { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ModelSource { get; set; } = "";
    public string Model { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ReasoningEffort { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ContextWindow { get; set; }
    public string DesktopModelProvider { get; set; } = "";
    public bool DesktopSessionManaged { get; set; }
    public string DesktopSessionId { get; set; } = "";
    [JsonIgnore]
    public bool IsExternal => SeatEngines.IsExternal(Engine);
    public string NativeMode { get; set; } = "";
    public string Permission { get; set; } = "official";
}
