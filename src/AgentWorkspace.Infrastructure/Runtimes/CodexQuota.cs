using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Infrastructure.Processes;

namespace AgentWorkspace.Infrastructure.Runtimes;

// Only client-reported account windows. A quota query never starts a thread or a model turn.
public static class CodexQuota
{
    public static async Task<AccountQuota> ReadAsync(CancellationToken ct)
    {
        var path = DialogueCliRuntime.FindCodexExecutable();
        if (path is null) return new([]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("app-server");
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var job = new ProcessJob(process);
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            async Task<JsonElement> Reply(int id)
            {
                while (await process.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    if (line.Length > 1_000_000) break;
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("id", out var value) || value.ValueKind != JsonValueKind.Number ||
                        !value.TryGetInt32(out var number) || number != id) continue;
                    if (root.TryGetProperty("result", out var result)) return result.Clone();
                    break;
                }
                throw new InvalidOperationException("Codex 未提供账号额度。");
            }
            await process.StandardInput.WriteLineAsync("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"agent_workspace","version":"0.3.6"}}}""");
            await Reply(1);
            await process.StandardInput.WriteLineAsync("""{"method":"initialized","params":{}}""");
            await process.StandardInput.WriteLineAsync("""{"id":2,"method":"account/rateLimits/read","params":{}}""");
            return Parse(await Reply(2));
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.HasExited) process.Kill(true);
            try { await drain; } catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
    }

    internal static AccountQuota Parse(JsonElement response)
    {
        static JsonElement Field(JsonElement parent, string key) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var result) ? result : default;
        var limit = Field(Field(response, "rateLimitsByLimitId"), "codex");
        if (limit.ValueKind != JsonValueKind.Object) limit = Field(response, "rateLimits");
        List<QuotaWindow> windows = [];
        foreach (string key in new[] { "primary", "secondary" })
        {
            var window = Field(limit, key);
            if (Field(window, "usedPercent") is not { ValueKind: JsonValueKind.Number } pct ||
                !pct.TryGetDecimal(out var used) || used is < 0 or > 100) continue;
            int? minutes = Field(window, "windowDurationMins") is { ValueKind: JsonValueKind.Number } length &&
                length.TryGetInt32(out var n) && n > 0 ? n : null;
            long? reset = Field(window, "resetsAt") is { ValueKind: JsonValueKind.Number } time &&
                time.TryGetInt64(out var ts) && ts is > 0 and < 253402300799 ? ts : null;
            windows.Add(new(minutes, used, reset));
        }
        var credits = Field(limit, "credits");
        decimal? balance = decimal.TryParse(Field(credits, "balance").ToString(), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var amount) ? amount : null;
        return new([.. windows], balance, balance.HasValue ? "credits" : null,
            Field(credits, "unlimited").ValueKind == JsonValueKind.True);
    }
}
