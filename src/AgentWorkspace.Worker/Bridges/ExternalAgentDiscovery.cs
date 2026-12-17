using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Processes;
using AgentWorkspace.Infrastructure.Runtimes;

namespace AgentWorkspace.Worker.Bridges;

internal static class ExternalAgentDiscovery
{
    public static async Task<ExternalAgentProbe[]> DetectAsync(CancellationToken ct)
    {
        var local = LocalAgentInstallations.DetectAsync(ct);
        var primary = await Task.WhenAll(ProbeCodexAsync(ct), ProbeDshAsync(ct));
        ct.ThrowIfCancellationRequested();
        return [.. primary, .. await local];
    }

    private static async Task<ExternalAgentProbe> ProbeCodexAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var status = await CheckCodexAsync(limit.Token);
            if (status == ExternalAgentAvailability.Missing) return new("codex", status);
            var entries = CodexModelCatalog.ReadEntries();
            var models = entries.Select(e => e.ModelId).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            return new("codex", status, models, entries, ["read-only", "workspace-write", "danger-full-access"], "models_cache.json · config.toml");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new("codex", ExternalAgentAvailability.Unavailable); }
        catch (Exception error) when (error is DomainException or Win32Exception or IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or System.Security.SecurityException)
        { return new("codex", ExternalAgentAvailability.Unavailable); }
    }

    private static async Task<ExternalAgentProbe> ProbeDshAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var fallbackEntries = DshModelCatalog.ReadEntries();
        string? probeDir = null;
        string? probeSessionId = null;
        try
        {
            probeDir = Path.Combine(Path.GetTempPath(), $"aw-dsh-probe-{Guid.NewGuid():N}");
            Directory.CreateDirectory(probeDir);
            var agent = new AgentDefinition
            {
                WorkspacePath = probeDir,
                Seat = new DialogueSeat { Engine = "dsh", Permission = "read-only" }
            };
            AgentModelEntry[] entries = fallbackEntries;
            await using (var connection = new DshAcpConnection(agent))
            {
                await connection.InitializeAsync(limit.Token);
                try
                {
                    var session = await connection.RequestAsync("session/new", new { cwd = probeDir, mcpServers = Array.Empty<object>() }, limit.Token);
                    if (session.TryGetProperty("sessionId", out var sidProp) && sidProp.ValueKind == JsonValueKind.String)
                        probeSessionId = sidProp.GetString();
                    if (session.TryGetProperty("configOptions", out var opts))
                        entries = DshModelCatalog.ParseAcpOptions(opts, fallbackEntries);
                    if (!string.IsNullOrWhiteSpace(probeSessionId))
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try { await connection.RequestAsync("session/close", new { sessionId = probeSessionId }, closeCts.Token); }
                        catch (Exception ex) when (ex is OperationCanceledException or DomainException or IOException) { }
                    }
                }
                catch (Exception ex) when (ex is DomainException or IOException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    // Initialize succeeded; keep fallback catalog if session/new failed (e.g. account signed out).
                }
            }
            var models = entries.Select(e => e.IsOfficialAccount ? e.ModelId : $"{e.SourceId}/{e.ModelId}")
                .Concat(entries.Select(e => e.ModelId))
                .Distinct(StringComparer.Ordinal).ToArray();
            return new("dsh", ExternalAgentAvailability.Available, models, entries, ["read-only", "workspace-write", "danger-full-access"], "ACP · DSH");
        }
        catch (DomainException error) when (error.Code == "DshMissing") { return new("dsh", ExternalAgentAvailability.Missing); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new("dsh", ExternalAgentAvailability.Unavailable); }
        catch (Exception error) when (error is DomainException or Win32Exception or IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or System.Security.SecurityException)
        { return new("dsh", ExternalAgentAvailability.Unavailable); }
        finally
        {
            CleanupDshProbeArtifacts(probeDir, probeSessionId);
        }
    }

    private static void CleanupDshProbeArtifacts(string? probeDir, string? probeSessionId)
    {
        if (probeDir is not null)
        {
            try { if (Directory.Exists(probeDir)) Directory.Delete(probeDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (!string.IsNullOrWhiteSpace(probeSessionId) && Guid.TryParseExact(probeSessionId, "D", out _))
        {
            try
            {
                var sessionsRoot = Path.Combine(DshModelCatalog.DshHome(), "sessions");
                if (Directory.Exists(sessionsRoot))
                {
                    foreach (var wsDir in Directory.EnumerateDirectories(sessionsRoot))
                    {
                        var target = Path.Combine(wsDir, probeSessionId);
                        if (Directory.Exists(target))
                        {
                            Directory.Delete(target, recursive: true);
                            if (!Directory.EnumerateFileSystemEntries(wsDir).Any())
                                Directory.Delete(wsDir, recursive: false);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<ExternalAgentAvailability> CheckCodexAsync(CancellationToken ct)
    {
        var path = DialogueCliRuntime.FindCodexExecutable();
        if (path is null) return ExternalAgentAvailability.Missing;
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath(),
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("login");
        start.ArgumentList.Add("status");
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            using var job = new ProcessJob(process);
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var status = (await output) + (await error);
            if (process.ExitCode == 0) return ExternalAgentAvailability.Available;
            return status.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
                ? ExternalAgentAvailability.NeedsLogin : ExternalAgentAvailability.Unavailable;
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}
