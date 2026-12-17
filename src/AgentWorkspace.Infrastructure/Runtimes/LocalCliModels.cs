using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

internal static class LocalCliModels
{
    private static readonly Regex ModelId = new(@"^[A-Za-z0-9][A-Za-z0-9._:/@+-]{0,127}$", RegexOptions.CultureInvariant);

    internal static async Task<ExternalAgentProbe?> ProbeAsync(string engine, CancellationToken ct)
    {
        bool buddy = SeatEngines.IsWorkBuddy(engine);
        try
        {
            string? path = LocalAgentInstallations.Find(engine);
            if (path is null) return null;
            var node = buddy ? LocalAgentInstallations.Find("node") : null;
            if (buddy && node is null) return new(engine, ExternalAgentAvailability.Unavailable);
            if (engine is "opencode" or "deveco")
            {
                string stdout = await InspectAsync(path, engine == "deveco" ? ["models", "--pure"] : ["models"], ct);
                var ids = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(m => m.Contains('/') && ModelId.IsMatch(m)).Distinct().Take(256).ToArray();
                string helpText = await InspectAsync(path, ["run", "--help"], ct, includeError: true);
                var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
                if (string.IsNullOrEmpty(state))
                    state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
                var file = Path.Combine(state, engine, "model.json");
                var entries = CliProfile.VariantModels(file, ids.Length > 0 ? ids : Configured(file, false),
                    helpText.Contains("--variant", StringComparison.Ordinal));
                return new(engine, ids.Length == 0 && engine == "deveco" ? ExternalAgentAvailability.Unavailable : ExternalAgentAvailability.CliDetected, entries.Select(e => e.ModelId).ToArray(), entries,
                    null, ids.Length == 0 ? "model.json" : "models");
            }
            var help = await InspectAsync(node ?? path, buddy ? [path, "--help"] :
                engine == "claude-haha" ? ["cli", "--app-root", Path.GetDirectoryName(path)!, "--help"] : ["--help"], ct);
            string[] required = ["--print", "--tools", "--strict-mcp-config", "--permission-mode", "--output-format",
                "--no-session-persistence", "--include-partial-messages"];
            if ((buddy && !help.Contains("--max-turns", StringComparison.Ordinal)) || !required.All(flag => help.Contains(flag, StringComparison.Ordinal)))
                return new(engine, ExternalAgentAvailability.Unavailable);
            var modes = CliProfile.HelpValues(help, "--permission-mode");
            var efforts = CliProfile.HelpValues(help, "--effort").Select(e => new AgentReasoningOption(e, e)).ToArray();
            if (engine == "claude-haha")
            {
                var profiles = CliProfile.Profiles(CliProfile.ProfilesPath, efforts, out var active);
                if (profiles.Length > 0)
                    return new(engine, ExternalAgentAvailability.CliDetected, profiles.Select(e => e.ModelId).Distinct().ToArray(),
                        profiles, modes, "cc-haha/providers.json", active);
            }
            var choices = (buddy ? WorkBuddyModels(help) :
                Configured(Path.Combine(CliProfile.ClaudeHome, "settings.json"), true).ToArray()).Take(256).ToArray();
            var options = (choices.Length > 0 ? choices : [""]).Select(m =>
                new AgentModelEntry(engine, SeatEngines.Name(engine), false, m, m, efforts)).ToArray();
            return new(engine, ExternalAgentAvailability.CliDetected, choices, options, modes,
                buddy ? engine == "workbuddy-ai" ? "--model · 档位" : "--model" : "settings.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or JsonException or ArgumentException or InvalidOperationException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new(engine, ExternalAgentAvailability.Unavailable);
        }
    }

    internal static string[] WorkBuddyModels(string help)
    {
        var match = Regex.Match(help, @"(?m)^\s*--model\s+<model>[^\r\n]*?Currently supported:\s*\(([^)]+)\)");
        return match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(m => ModelId.IsMatch(m)).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static List<string> Configured(string path, bool claude)
    {
        var result = new List<string>();
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || !File.Exists(path) ||
            new FileInfo(path).Length > 1024 * 1024) return result;
        using var document = JsonDocument.Parse(File.ReadAllText(path), new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = document.RootElement;
        void Add(string? model)
        {
            if (model is not null && ModelId.IsMatch(model) && !result.Contains(model)) result.Add(model);
        }
        if (claude)
        {
            if (root.TryGetProperty("model", out var value)) Add(value.GetString());
            if (root.TryGetProperty("availableModels", out var models) && models.ValueKind == JsonValueKind.Array)
                foreach (var model in models.EnumerateArray()) Add(model.GetString());
            if (root.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object)
                foreach (var key in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL",
                    "ANTHROPIC_DEFAULT_HAIKU_MODEL", "CLAUDE_CODE_SUBAGENT_MODEL" })
                    if (env.TryGetProperty(key, out var model)) Add(model.GetString());
        }
        else
        {
            foreach (var key in new[] { "favorite", "recent" })
                if (root.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var entry in list.EnumerateArray())
                        if (entry.TryGetProperty("providerID", out var p) && entry.TryGetProperty("modelID", out var m))
                            Add(p.GetString() + "/" + m.GetString());
            if (root.TryGetProperty("variant", out var variants) && variants.ValueKind == JsonValueKind.Object)
                foreach (var pair in variants.EnumerateObject()) if (pair.Name.Contains('/')) Add(pair.Name);
        }
        return result;
    }

    private static async Task<string> InspectAsync(string executable, string[] arguments, CancellationToken ct, bool includeError = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var token = limit.Token;
        var options = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var arg in arguments) options.ArgumentList.Add(arg);
        foreach (var prefix in new[] { "OPENCODE_", "DEVECO_" })
        {
            options.Environment[prefix + "DISABLE_AUTOUPDATE"] = "true";
            options.Environment[prefix + "DISABLE_MODELS_FETCH"] = "true";
        }
        options.Environment["NO_COLOR"] = "1";
        using var process = Process.Start(options)!;
        try
        {
            process.StandardInput.Close();
            var error = includeError ? process.StandardError.ReadToEndAsync(token) : null;
            var drain = includeError ? Task.CompletedTask : process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var text = new StringBuilder();
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (text.Length + line.Length > 512000) return "";
                text.AppendLine(line);
            }
            await process.WaitForExitAsync(token);
            await drain;
            var diagnostic = error is null ? "" : await error;
            return process.ExitCode == 0 ? text.ToString() + diagnostic : "";
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
