namespace AgentWorkspace.Domain;

public static class AuroraPalette
{
    public const int Limit = 5;
    public static string[] DefaultIdle() => ["#6884C3", "#4D9AAB", "#9677C2", "#C57291", "#55A899"];
    public static string[] DefaultRunning() => ["#ED4947", "#FF9233", "#FFCD50"];

    public static bool IsColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    public static bool IsValid(string[]? colors) => colors is { Length: >= 1 and <= Limit } && colors.All(IsColor);
}
