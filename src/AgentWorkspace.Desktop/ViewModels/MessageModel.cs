using System.Globalization;
using System.Windows.Media;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed record MessageModel(string Id, string Label, string? Brand)
{
    public Geometry? Glyph => Brand is null ? null :
        System.Windows.Application.Current?.TryFindResource("Model." + Brand) as Geometry;

    public static MessageModel? From(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "auto" or "demo" or "default") return null;
        var name = id.Split('/')[^1];
        var key = name.ToLowerInvariant();
        string? brand = key switch
        {
            _ when key.StartsWith("gpt-") || key.StartsWith("o3") || key.StartsWith("o4-") || key == "codex" => "openai",
            _ when key.StartsWith("deepseek") => "deepseek",
            _ when key.StartsWith("claude") => "claude",
            _ when key.StartsWith("gemini") => "gemini",
            _ when key.StartsWith("qwen") => "qwen",
            _ when key.StartsWith("glm-") => "zhipu",
            _ when key.StartsWith("kimi") => "kimi",
            _ when key.StartsWith("doubao") => "doubao",
            _ when key.StartsWith("hunyuan") => "hunyuan",
            _ when key.StartsWith("grok") => "grok",
            _ when key.StartsWith("minimax") => "minimax",
            _ => null
        };
        var label = brand == "openai" && key.StartsWith("gpt-") ? name[4..] :
            brand != null && key.StartsWith(brand + "-") ? name[(brand.Length + 1)..] : name;
        return new(id, string.IsNullOrEmpty(label) ? id : label, brand);
    }

    public static string Receipt(MessageUsage? usage)
    {
        if (usage == null) return "";
        static string Format(ReportedCharge c) => $"{c.Amount.ToString(c.Amount is > 0 and < 0.000001m ? "G4" : "0.######", CultureInfo.InvariantCulture)} {c.Unit}";
        var parts = usage.Charges.Select(Format).ToList();
        if (usage.Balance is { } balance) parts.Add($"余额 {Format(balance)}");
        if (usage.TotalTokens is { } tokens) parts.Add($"{tokens:N0} tokens");
        else
        {
            if (usage.InputTokens is { } input) parts.Add($"输入 {input:N0} tokens");
            if (usage.OutputTokens is { } output) parts.Add($"输出 {output:N0} tokens");
        }
        return string.Join("   ·   ", parts);
    }
}
