using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Worker.Bridges;

internal static class DshModelCatalog
{
    public const string OfficialSourceId = "deepseek-account";


    public static string[] Read() => ReadEntries().Select(e => e.IsOfficialAccount ? e.ModelId : $"{e.SourceId}/{e.ModelId}")
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static AgentModelEntry[] ReadEntries()
    {
        var entries = new List<AgentModelEntry>();
        var dshHome = DshHome();
        var patchPath = Path.Combine(dshHome, "profiles", "desktop", "cordis.patch.yml");
        string? defaultProvider = null;
        string? defaultModel = null;
        string defaultEffort = "";

        try
        {
            if (File.Exists(patchPath))
            {
                var lines = File.ReadAllLines(patchPath);
                bool inDefaultModel = false;
                bool inProviders = false;
                int providersIndent = -1;
                string? currentProvider = null;
                int providerIndent = -1;
                bool inModels = false;
                string? pendingModelId = null;
                string? pendingModelName = null;
                int? pendingContext = null;

                void FlushCustomModel()
                {
                    if (currentProvider is not null && !string.IsNullOrWhiteSpace(pendingModelId))
                    {
                        bool official = IsOfficial(currentProvider);
                        entries.Add(new(
                            currentProvider,
                            currentProvider,
                            official,
                            pendingModelId!,
                            string.IsNullOrWhiteSpace(pendingModelName) ? pendingModelId! : pendingModelName!,
                            [],
                            defaultEffort,
                            pendingContext,
                            SupportsCustomContextWindow: !official));
                    }
                    pendingModelId = null;
                    pendingModelName = null;
                    pendingContext = null;
                }

                foreach (var raw in lines)
                {
                    var trimmed = raw.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                    int indent = raw.Length - raw.TrimStart(' ').Length;

                    if (indent == 0 && trimmed.StartsWith("- id:", StringComparison.Ordinal))
                    {
                        FlushCustomModel();
                        inDefaultModel = trimmed.Contains("agent-default-model", StringComparison.Ordinal);
                        inProviders = false;
                        inModels = false;
                        currentProvider = null;
                        providerIndent = -1;
                        continue;
                    }

                    if (inDefaultModel)
                    {
                        if (trimmed.StartsWith("provider:", StringComparison.Ordinal))
                            defaultProvider = Unquote(trimmed["provider:".Length..]);
                        else if (trimmed.StartsWith("model:", StringComparison.Ordinal))
                            defaultModel = Unquote(trimmed["model:".Length..]);
                        else if (trimmed.StartsWith("reasoningEffort:", StringComparison.Ordinal))
                            defaultEffort = Unquote(trimmed["reasoningEffort:".Length..]);
                        continue;
                    }

                    if (trimmed == "providers:")
                    {
                        FlushCustomModel();
                        inProviders = true;
                        providersIndent = indent;
                        currentProvider = null;
                        inModels = false;
                        continue;
                    }

                    if (inProviders)
                    {
                        if (indent <= providersIndent)
                        {
                            FlushCustomModel();
                            inProviders = false;
                            inModels = false;
                            continue;
                        }
                        if (providerIndent < 0 || indent == providerIndent)
                        {
                            var m = Regex.Match(trimmed, @"^([A-Za-z0-9._-]+):\s*$");
                            if (m.Success)
                            {
                                FlushCustomModel();
                                providerIndent = indent;
                                currentProvider = m.Groups[1].Value;
                                inModels = false;
                                continue;
                            }
                        }
                        if (currentProvider is not null && trimmed == "models:")
                        {
                            FlushCustomModel();
                            inModels = true;
                            continue;
                        }
                        if (inModels && currentProvider is not null)
                        {
                            if (trimmed.StartsWith("- id:", StringComparison.Ordinal))
                            {
                                FlushCustomModel();
                                pendingModelId = Unquote(trimmed["- id:".Length..]);
                            }
                            else if (pendingModelId is not null && trimmed.StartsWith("name:", StringComparison.Ordinal))
                            {
                                pendingModelName = Unquote(trimmed["name:".Length..]);
                            }
                            else if (pendingModelId is not null && trimmed.StartsWith("contextWindow:", StringComparison.Ordinal) &&
                                     int.TryParse(Unquote(trimmed["contextWindow:".Length..]), out int cw) && cw > 0)
                            {
                                pendingContext = cw;
                            }
                        }
                    }
                }
                FlushCustomModel();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        if (!string.IsNullOrWhiteSpace(defaultProvider) && !string.IsNullOrWhiteSpace(defaultModel))
        {
            bool official = IsOfficial(defaultProvider);
            EnsureEntry(entries, defaultProvider, defaultProvider,
                official, defaultModel, defaultModel, defaultEffort, promoteToTop: true);
        }

        return entries.ToArray();
    }

    public static AgentModelEntry[] ParseAcpOptions(JsonElement configOptions, IReadOnlyList<AgentModelEntry> fallbackEntries)
    {
        var parsedEfforts = new List<AgentReasoningOption>();
        string defaultEffort = "";

        if (configOptions.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in configOptions.EnumerateArray())
            {
                if (!option.TryGetProperty("id", out var idProp) || idProp.GetString() != "reasoning_effort") continue;
                if (option.TryGetProperty("currentValue", out var cur) && cur.ValueKind == JsonValueKind.String)
                    defaultEffort = cur.GetString() ?? "";
                if (option.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in opts.EnumerateArray())
                    {
                        var val = item.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
                        if (val.Length == 0) continue;
                        var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? val : val;
                        parsedEfforts.Add(new(val, name));
                    }
                }
            }
        }

        var efforts = parsedEfforts.ToArray();
        var results = new List<AgentModelEntry>();

        if (configOptions.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in configOptions.EnumerateArray())
            {
                if (!option.TryGetProperty("id", out var idProp) || idProp.GetString() != "model") continue;
                if (!option.TryGetProperty("options", out var groups) || groups.ValueKind != JsonValueKind.Array) continue;

                foreach (var group in groups.EnumerateArray())
                {
                    var sourceId = group.TryGetProperty("group", out var g) ? g.GetString() ?? "" : "";
                    var groupName = group.TryGetProperty("name", out var gn) ? gn.GetString() ?? sourceId : sourceId;
                    if (string.IsNullOrWhiteSpace(sourceId)) continue;
                    bool official = IsOfficial(sourceId);
                    var sourceLabel = groupName;

                    if (!group.TryGetProperty("options", out var models) || models.ValueKind != JsonValueKind.Array) continue;
                    foreach (var model in models.EnumerateArray())
                    {
                        var rawValue = model.TryGetProperty("value", out var mv) ? mv.GetString() ?? "" : "";
                        var displayName = model.TryGetProperty("name", out var mn) ? mn.GetString() ?? "" : "";
                        var (prov, modelId) = ParseRouteValue(rawValue, sourceId);
                        if (string.IsNullOrWhiteSpace(modelId)) continue;
                        var patchMatch = fallbackEntries.FirstOrDefault(f =>
                            string.Equals(f.SourceId, prov, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(f.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
                        results.Add(new(
                            prov,
                            sourceLabel,
                            official,
                            modelId,
                            string.IsNullOrWhiteSpace(displayName) ? modelId : displayName,
                            efforts,
                            defaultEffort,
                            patchMatch?.DefaultContextWindow,
                            SupportsCustomContextWindow: !official && patchMatch is not null));
                    }
                }
            }
        }

        foreach (var extra in fallbackEntries)
        {
            if (!results.Any(r => string.Equals(r.SourceId, extra.SourceId, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(r.ModelId, extra.ModelId, StringComparison.OrdinalIgnoreCase)))
                results.Add(extra);
        }

        return results.Count > 0 ? results.ToArray() : fallbackEntries.ToArray();
    }

    public static bool IsOfficial(string? provider) =>
        string.Equals(provider, OfficialSourceId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, "deepseek-official", StringComparison.OrdinalIgnoreCase);

    public static string DshHome() =>
        Environment.GetEnvironmentVariable("DSH_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");

    private static (string Provider, string ModelId) ParseRouteValue(string rawValue, string fallbackProvider)
    {
        if (rawValue.StartsWith('['))
        {
            try
            {
                var pair = JsonSerializer.Deserialize<string[]>(rawValue);
                if (pair is { Length: 2 } && !string.IsNullOrWhiteSpace(pair[0]) && !string.IsNullOrWhiteSpace(pair[1]))
                    return (pair[0], pair[1]);
            }
            catch (JsonException) { }
        }
        int slash = rawValue.IndexOf('/');
        return slash > 0 ? (rawValue[..slash], rawValue[(slash + 1)..]) : (fallbackProvider, rawValue);
    }

    private static void EnsureEntry(List<AgentModelEntry> list, string sourceId, string sourceLabel, bool official,
        string modelId, string displayName, string defaultEffort, bool promoteToTop = false)
    {
        var idx = list.FindIndex(x => string.Equals(x.SourceId, sourceId, StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(x.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            if (promoteToTop && idx > 0)
            {
                var existing = list[idx];
                list.RemoveAt(idx);
                list.Insert(0, existing);
            }
            return;
        }
        var entry = new AgentModelEntry(sourceId, sourceLabel, official, modelId, displayName, [], defaultEffort,
            SupportsCustomContextWindow: !official);
        if (promoteToTop) list.Insert(0, entry);
        else list.Add(entry);
    }


    private static string Unquote(string value) => value.Trim().Trim('"', '\'');
}
