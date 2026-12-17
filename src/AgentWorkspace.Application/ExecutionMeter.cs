using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

internal static class ExecutionMeter
{
    // A usage event is one completed model call, never a cumulative session balance.
    internal static ChatMessage Record(ChatMessage message, AgentEvent item)
    {
        var model = item.ModelId?.Trim();
        if (model is { Length: > 0 and <= 160 } and not ("auto" or "default") &&
            !model.Any(char.IsControl) && !model.Contains("://"))
            message = message with { ModelId = model };
        static bool ValidCharge(ReportedCharge? c) => c is { Amount: >= 0 and <= 1_000_000_000, Unit.Length: > 0 and <= 16 }
            && c.Unit.All(char.IsLetter);
        var charges = (item.Charges ?? []).Where(ValidCharge).ToArray();
        var balance = ValidCharge(item.Balance) ? item.Balance : null;
        static long? Valid(long? n) => n is >= 0 and <= 1_000_000_000_000 ? n : null;
        var input = Valid(item.InputTokens);
        var output = Valid(item.OutputTokens);
        var total = Valid(item.TotalTokens) ?? (input + output);
        if (input is null && output is null && total is null && charges.Length == 0 && balance is null) return message;
        var previous = message.Usage;
        var costs = (previous?.Charges ?? []).Concat(charges).GroupBy(c => c.Unit)
            .Select(g => new ReportedCharge(g.Sum(c => c.Amount), g.Key)).ToArray();
        static long? Sum(long? a, long? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
        return message with { Usage = new(Sum(previous?.InputTokens, input), Sum(previous?.OutputTokens, output),
            Sum(previous?.TotalTokens, total), costs, balance ?? previous?.Balance) };
    }
}
