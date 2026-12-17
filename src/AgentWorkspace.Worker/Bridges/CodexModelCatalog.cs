using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Worker.Bridges;

internal static class CodexModelCatalog
{
    public const string OfficialSourceId = "openai";

    public static string[] Read() => ReadEntries().Select(e => e.ModelId).Distinct(StringComparer.Ordinal).ToArray();

    public static AgentModelEntry[] ReadEntries()
    {
        var folder = Environment.GetEnvironmentVariable("CODEX_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var sources = ReadConfigSources(Path.Combine(folder, "config.toml"), out var configuredModel, out var configuredEffort, out var provider);
        var models = new List<(string Slug, string DisplayName, AgentReasoningOption[] Efforts, string DefaultEffort, int? ContextWindow)>();

        try
        {
            var cachePath = Path.Combine(folder, "models_cache.json");
            if (File.Exists(cachePath))
            {
                using var stream = File.OpenRead(cachePath);
                using var json = JsonDocument.Parse(stream);
                if (json.RootElement.TryGetProperty("models", out var rows) && rows.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in rows.EnumerateArray())
                    {
                        if (!m.TryGetProperty("visibility", out var v) || v.GetString() != "list") continue;
                        var slug = m.TryGetProperty("slug", out var s) ? s.GetString() : null;
                        if (string.IsNullOrWhiteSpace(slug)) continue;
                        var display = m.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dn.GetString())
                            ? dn.GetString()!
                            : slug!;
                        var defEffort = m.TryGetProperty("default_reasoning_level", out var dr) && dr.ValueKind == JsonValueKind.String
                            ? dr.GetString() ?? ""
                            : configuredEffort;
                        int? contextWindow = m.TryGetProperty("context_window", out var cw) && cw.TryGetInt32(out int cwVal) && cwVal > 0
                            ? cwVal
                            : null;
                        var efforts = new List<AgentReasoningOption>();
                        if (m.TryGetProperty("supported_reasoning_levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var lv in levels.EnumerateArray())
                            {
                                var effort = lv.ValueKind == JsonValueKind.Object && lv.TryGetProperty("effort", out var ef)
                                    ? ef.GetString()
                                    : lv.ValueKind == JsonValueKind.String ? lv.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(effort) && efforts.All(x => x.Value != effort))
                                    efforts.Add(new(effort!, effort!));
                            }
                        }
                        models.Add((slug!, display, efforts.ToArray(), defEffort, contextWindow));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }

        if (!string.IsNullOrWhiteSpace(configuredModel) && models.All(m => !string.Equals(m.Slug, configuredModel, StringComparison.Ordinal)))
            models.Insert(0, (configuredModel!, configuredModel!, [], configuredEffort, null));

        var results = new List<AgentModelEntry>();
        foreach (var (sourceId, sourceLabel, isOfficial) in sources)
        {
            if (sourceId != provider || models.Count == 0)
            {
                results.Add(new(sourceId, sourceLabel, isOfficial, "", "", SupportsCustomContextWindow: true));
                continue;
            }
            foreach (var m in models)
            {
                results.Add(new(
                    sourceId,
                    sourceLabel,
                    isOfficial,
                    m.Slug,
                    m.DisplayName,
                    m.Efforts,
                    m.DefaultEffort,
                    m.ContextWindow,
                    SupportsCustomContextWindow: true));
            }
        }
        return results.ToArray();
    }

    private static List<(string Id, string Label, bool Official)> ReadConfigSources(string configPath, out string? defaultModel, out string defaultEffort, out string provider)
    {
        defaultModel = null;
        defaultEffort = "";
        var list = new List<(string Id, string Label, bool Official)>
        {
            (OfficialSourceId, OfficialSourceId, true)
        };
        string? activeProvider = null;

        try
        {
            if (File.Exists(configPath))
            {
                string? currentCustomId = null;
                string? currentCustomName = null;
                void FlushCustom()
                {
                    if (!string.IsNullOrWhiteSpace(currentCustomId) &&
                        !string.Equals(currentCustomId, OfficialSourceId, StringComparison.OrdinalIgnoreCase) &&
                        list.All(x => !string.Equals(x.Id, currentCustomId, StringComparison.OrdinalIgnoreCase)))
                    {
                        var label = string.IsNullOrWhiteSpace(currentCustomName) ? currentCustomId! : currentCustomName!;
                        list.Add((currentCustomId!, label, false));
                    }
                    currentCustomId = null;
                    currentCustomName = null;
                }

                bool inRoot = true;
                foreach (var raw in File.ReadAllLines(configPath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    if (line.StartsWith('['))
                    {
                        FlushCustom();
                        inRoot = false;
                        var m = Regex.Match(line, @"^\[model_providers\.([A-Za-z0-9._-]+)\]$");
                        if (m.Success) currentCustomId = m.Groups[1].Value;
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line[..eq].Trim();
                    var val = line[(eq + 1)..].Trim().Trim('"', '\'');
                    if (inRoot)
                    {
                        if (key == "model_provider" && val.Length > 0) activeProvider = val;
                        else if (key == "model" && val.Length > 0) defaultModel = val;
                        else if (key == "model_reasoning_effort" && val.Length > 0) defaultEffort = val;
                    }
                    else if (currentCustomId is not null && key == "name" && val.Length > 0)
                    {
                        currentCustomName = val;
                    }
                }
                FlushCustom();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        if (!string.IsNullOrWhiteSpace(activeProvider) &&
            !string.Equals(activeProvider, OfficialSourceId, StringComparison.OrdinalIgnoreCase) &&
            list.All(x => !string.Equals(x.Id, activeProvider, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add((activeProvider!, activeProvider!, false));
        }
        provider = activeProvider ?? OfficialSourceId;
        return list.OrderByDescending(s => s.Id == (activeProvider ?? OfficialSourceId)).ToList();
    }
}
