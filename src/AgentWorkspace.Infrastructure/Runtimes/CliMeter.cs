using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

internal static class CliMeter
{
    private static JsonElement Get(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;

    private static long? Tokens(JsonElement node, string key) =>
        Get(node, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var n) &&
        n is >= 0 and <= 1_000_000_000_000 ? n : null;

    private static decimal? Amount(JsonElement node, string key) =>
        Get(node, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetDecimal(out var n) &&
        n is >= 0 and <= 1_000_000_000 ? n : null;

    internal static AgentEvent? Read(JsonElement root, string? model = null, bool claude = false, bool step = false)
    {
        var usage = Get(root, step ? "tokens" : "usage");
        if (Get(root, "model") is { ValueKind: JsonValueKind.String } id) model = id.GetString();
        var models = Get(root, "modelUsage");
        if (models.ValueKind == JsonValueKind.Object && models.EnumerateObject().Take(2).ToArray() is [var only])
            model = only.Name;

        long? input = Tokens(usage, "input_tokens") ?? Tokens(usage, "inputTokens") ?? Tokens(usage, "input");
        long? output = Tokens(usage, "output_tokens") ?? Tokens(usage, "outputTokens") ?? Tokens(usage, "output");
        long? total = Tokens(usage, "total_tokens") ?? Tokens(usage, "totalTokens") ?? Tokens(usage, "total");
        // Anthropic input excludes cached reads and writes. Codex cached_input_tokens is already part of input_tokens.
        if (claude && input.HasValue)
            input += (Tokens(usage, "cache_creation_input_tokens") ?? 0) + (Tokens(usage, "cache_read_input_tokens") ?? 0);
        if (step && input.HasValue)
            input += (Tokens(Get(usage, "cache"), "read") ?? 0) + (Tokens(Get(usage, "cache"), "write") ?? 0);
        var charges = new List<ReportedCharge>();
        // WorkBuddy emits a literal zero here even when billing is unavailable.
        if (Amount(root, "total_cost_usd") is { } usd && usd > 0) charges.Add(new(usd, "USD"));
        if ((Amount(root, "credits") ?? Amount(usage, "credits")) is { } credits) charges.Add(new(credits, "credits"));
        var cost = Get(usage, "cost");
        if (charges.Count == 0 && Amount(cost, "amount") is { } amount && Get(cost, "currency") is { ValueKind: JsonValueKind.String } unit)
            charges.Add(new(amount, unit.GetString()!));
        static ReportedCharge? ReadBalance(JsonElement source)
        {
            var field = Get(source, "balance");
            if (Amount(field, "amount") is { } value && Get(field, "currency") is { ValueKind: JsonValueKind.String } currency)
                return new(value, currency.GetString()!);
            return Amount(source, "credits_remaining") is { } remaining ? new(remaining, "credits") : null;
        }
        var balance = ReadBalance(root) ?? ReadBalance(usage);
        if (balance is null && input is null && output is null && total is null && charges.Count == 0 && string.IsNullOrWhiteSpace(model)) return null;
        return new("usage", InputTokens: input, OutputTokens: output, ModelId: model, TotalTokens: total, Charges: [.. charges], Balance: balance);
    }
}
