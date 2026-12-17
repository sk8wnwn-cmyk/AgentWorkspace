using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

// Only project display metadata into the catalogue. The client owns authentication.
internal static class CliProfile
{
    internal static string ClaudeHome => Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } root
        ? root : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    internal static string ProfilesPath => Path.Combine(ClaudeHome, "cc-haha", "providers.json");

    internal static string[] HelpValues(string help, string name)
    {
        var line = help.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith(name + " ", StringComparison.Ordinal));
        if (line is null) return [];
        var match = Regex.Match(line, name == "--permission-mode" ? @"(?i)choices:\s*([^)\r\n.]+)" : @"\(([^)]+)\)");
        return match.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.Trim('"', '\'', ' ')).Where(x => Regex.IsMatch(x, "^[a-zA-Z0-9_-]{1,32}$")).Distinct().ToArray();
    }

    internal static AgentModelEntry[] Profiles(string path, AgentReasoningOption[] efforts, out string active)
    {
        active = "";
        if (!File.Exists(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || new FileInfo(path).Length > 1_048_576) return [];
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        static string Field(JsonElement e, string key) => e.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString()?.Trim() ?? "" : "";
        var current = Field(root, "activeId");
        active = current;
        if (!root.TryGetProperty("providers", out var providers) || providers.ValueKind != JsonValueKind.Array) return [];
        var list = new List<AgentModelEntry>();
        foreach (var p in providers.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object)
                     .OrderByDescending(p => Field(p, "id") == current))
        {
            var id = Field(p, "id");
            var name = Field(p, "name");
            if (!Regex.IsMatch(id, "^[A-Za-z0-9._-]{1,128}$") || !p.TryGetProperty("models", out var models) ||
                models.ValueKind != JsonValueKind.Object) continue;
            foreach (var key in new[] { "main", "haiku", "sonnet", "opus" })
            {
                var model = Field(models, key);
                if (model.Length is 0 or > 128 || model.StartsWith('-') || model.Any(char.IsControl) ||
                    list.Any(m => m.SourceId == id && m.ModelId == model)) continue;
                list.Add(new(id, name.Length > 0 ? name : id, false, model, model, efforts));
            }
        }
        return list.ToArray();
    }

    internal static AgentModelEntry[] VariantModels(string path, IEnumerable<string> ids, bool supportsVariants)
    {
        var preferred = new Dictionary<string, string>();
        if (supportsVariants && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") &&
            File.Exists(path) && new FileInfo(path).Length <= 1048576)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.TryGetProperty("variant", out var items) && items.ValueKind == JsonValueKind.Object)
                foreach (var kv in items.EnumerateObject())
                    if (kv.Value.ValueKind == JsonValueKind.String && kv.Value.GetString() is { } value &&
                        Regex.IsMatch(value, "^[a-zA-Z0-9_+-]{1,32}$")) preferred[kv.Name] = value;
        }
        return ids.Where(id => id.IndexOf('/') > 0).Select(id =>
        {
            string provider = id[..id.IndexOf('/')];
            return new AgentModelEntry(provider, provider, false, id, id,
                preferred.TryGetValue(id, out var variant) ? [new(variant, variant)] : []);
        }).ToArray();
    }

    internal static string ModelArgument(DialogueSeat seat)
    {
        var model = seat.Model;
        if (seat.Engine is "deveco" or "opencode" && seat.ModelSource.Length > 0 && seat.ModelSource != seat.Engine &&
            !model.Contains('/')) model = seat.ModelSource + "/" + model;
        if (model.StartsWith('-') || model.Any(char.IsControl) || model.Length > 128)
            throw new DomainException("InvalidModel", "请检查模型 ID。");
        return model;
    }

    internal static void AppendOptions(DialogueSeat seat, ICollection<string> args)
    {
        if (!SeatEngines.CanUseMode(seat.Engine, seat.NativeMode))
            throw new DomainException("InvalidMode", "当前客户端权限模式不受支持。");
        if (seat.Engine == "claude-haha" && seat.ModelSource.Length > 0 && seat.ModelSource != seat.Engine)
        {
            Profiles(ProfilesPath, [], out var active);
            if (active != seat.ModelSource)
                throw new DomainException("SourceChanged", "请在 Claude Code Haha 激活所选来源，再刷新本机 Agent。");
        }
        if (!string.IsNullOrWhiteSpace(seat.Model))
        {
            args.Add("--model");
            args.Add(ModelArgument(seat));
        }
        if (seat.ReasoningEffort is { Length: > 0 } effort)
        {
            if (!Regex.IsMatch(effort, "^[a-zA-Z0-9_+-]{1,32}$"))
                throw new DomainException("InvalidEffort", "请检查思考强度 ID。");
            args.Add(seat.Engine is "deveco" or "opencode" ? "--variant" : "--effort");
            args.Add(effort);
        }
    }
}
