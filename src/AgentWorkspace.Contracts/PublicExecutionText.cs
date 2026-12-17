using System.Text.RegularExpressions;

namespace AgentWorkspace.Contracts;

public static class PublicExecutionText
{
    private static readonly Regex Credentials = new(
        """(?ix)(?:\b(?:sk|ghp|github_pat)[-_][a-z0-9_-]{8,}|\b(?:bearer|basic)\s+[a-z0-9._+/=-]+|://[^\s/@]+:[^\s/@]+@|(?:[\w-]*(?:api[_-]?key|token|password|passwd|secret|credential|authorization|cookie)[\w-]*)["']?\s*[:=]\s*(?:"[^"]*"|'[^']*'|[^\s,;&}\]]+))""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Clean(string text, int limit = 500)
    {
        var normalized = string.Concat(text.Select(c => char.IsControl(c) && c != '\n' && c != '\t' ? ' ' : c));
        var clean = Credentials.Replace(normalized, "[已脱敏]").Trim();
        return clean.Length <= limit ? clean : clean[..limit] + "…";
    }

    public static string CommandName(string command)
    {
        var first = command.TrimStart().Split([' ', '\t', '\r', '\n'], 2)[0];
        return first.Length is > 0 and <= 48 && first.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            ? first : "";
    }
}
