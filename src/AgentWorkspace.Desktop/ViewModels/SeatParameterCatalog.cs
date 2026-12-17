using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed record ParameterOption(string Value, string Label, string? Hint = null, bool Enabled = true)
{
    public override string ToString() => Label;
}

public static class SeatParameterCatalog
{
    private static readonly AgentReasoningOption[] ApplicationEfforts =
    [
        new("low", "低 (low)"),
        new("medium", "中 (medium)"),
        new("high", "高 (high)")
    ];

    public static readonly ParameterOption[] ContextPresets =
    [
        new("", "默认容量"),
        new("32768", "32K (32768)"),
        new("65536", "64K (65536)"),
        new("131072", "128K (131072)"),
        new("200000", "200K (200000)"),
        new("272000", "272K (272000)")
    ];

    public static bool IsActiveSource(ExternalAgentCatalogViewModel? catalog, string engine, string source) =>
        source.Length == 0 || source == engine || catalog?.Find(engine)?.ActiveSourceId is not { Length: > 0 } active || active == source;

    public static bool IsExternalEngine(string? engine) => SeatEngines.IsExternal(engine);

    public static bool IsSelectable(ExternalAgentAvailability? status) =>
        status is ExternalAgentAvailability.Available or ExternalAgentAvailability.CliDetected;

    public static string? EngineHint(string engine, ExternalAgentAvailability? status)
    {
        var name = SeatEngines.Name(engine);
        return status switch
        {
            ExternalAgentAvailability.Available => null,
            ExternalAgentAvailability.CliDetected when SeatEngines.IsWorkBuddy(engine) =>
                $"{name} 使用 CodeBuddy CLI。模型来自 --help，调用需要 CLI 登录。若提示 Authentication required，请在对应客户端的 CLI 运行 /login。",
            ExternalAgentAvailability.CliDetected => $"{name} 通过本机命令行接入。各席位支持原生工具或群聊审批，需要客户端已登录且模型能按格式请求工具。",
            ExternalAgentAvailability.DesktopOnly when engine is "antigravity" or "qoder-cn" or "qoder" =>
                $"检测到 {name} 桌面端，当前缺少可用的非交互 CLI 适配通道，不能直接派发。",
            ExternalAgentAvailability.DesktopOnly when SeatEngines.IsWorkBuddy(engine) =>
                $"检测到 {name} 桌面端，未找到配套 CodeBuddy 命令行模块。",
            ExternalAgentAvailability.Unavailable when engine == "deveco" =>
                "DevEco CLI 未提供可用模型。请在设置的本机 Agent 中登录并刷新，或运行 deveco models 核对。",
            ExternalAgentAvailability.Unavailable when SeatEngines.IsWorkBuddy(engine) =>
                $"未能启动 {name} 的 CodeBuddy CLI，或当前组件缺少必要参数。请检查 Node.js 与客户端版本。",
            ExternalAgentAvailability.DesktopOnly => $"已检测到 {name} 桌面端。当前版本没有适配它的任务接口，无法发送任务或读取回复。",
            ExternalAgentAvailability.NeedsLogin => $"请先在 {name} 客户端登录，再刷新本机 Agent。",
            ExternalAgentAvailability.Unavailable => $"未能读取 {name} 的运行状态。请确认客户端可正常启动，再点击刷新。",
            ExternalAgentAvailability.Missing => $"这台设备未找到 {name} 的命令行入口。请安装对应客户端后刷新。",
            _ => $"尚未取得 {name} 的检测结果。请等待检测完成或手动刷新。"
        };
    }

    public static IEnumerable<ParameterOption> Engines(bool external, IReadOnlyList<ProviderConnection> providers,
        ExternalAgentCatalogViewModel? catalog)
    {
        if (!external)
        {
            var enabled = providers.Where(p => p.Enabled).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (enabled.Count == 0) yield return new("demo", "离线演示");
            foreach (var provider in enabled) yield return new(provider.Id, provider.Name);
            yield break;
        }
        foreach (var probe in (catalog?.Status.Catalog?.Engines ?? [])
            .Where(p => p.Status != ExternalAgentAvailability.Missing)
            .OrderByDescending(p => IsSelectable(p.Status))
            .ThenBy(p => SeatEngines.Name(p.Engine), StringComparer.OrdinalIgnoreCase))
        {
            yield return new(probe.Engine, SeatEngines.DisplayName(probe.Engine), EngineHint(probe.Engine, probe.Status), IsSelectable(probe.Status));
        }
    }

    public static ParameterOption[] Permissions(string engine, bool external)
    {
        var list = new List<ParameterOption>();
        if (!external)
        {
            if (engine == "demo") return [new("official", "离线演示", "演示连接不调用客户端或工作区工具。")];
            list.Add(new("official", "应用内工具", "按连接能力读取工作区、生成独立产物。主控仅提供调度建议。"));
        }
        else if (SeatEngines.IsTextCli(engine))
        {
            list.Add(new("read-only", "群聊审批 · 只读", "逐次确认读取文件和列出目录。不能修改文件或执行命令。"));
            list.Add(new(SeatEngines.NativeTools, "客户端原生权限", "在共享工作目录启用客户端工具，由客户端处理授权。需要交互确认的操作可能被拒绝，群聊不会代为批准。"));
        }
        else
        {
            list.Add(new("read-only", "客户端原生 · 只读", "read-only · 由客户端限制写入。"));
            list.Add(new("workspace-write", "客户端原生 · 工作区读写", "workspace-write · 按客户端规则读写共享工作目录。"));
            list.Add(new("danger-full-access", "客户端原生 · 完全访问", "danger-full-access · 可能修改工作区外文件并执行命令，仅限可信任务。"));
        }
        if (SeatEngines.SupportsReviewedTools(engine))
            list.Add(new(SeatEngines.ReviewedTools, "群聊审批 · 读写和命令", engine == "dsh"
                ? "通过 DSH 的 ACP 询问策略，在群内处理客户端发起的授权请求。"
                : "关闭客户端内置工具。读取、列目录、写文件和运行受支持的命令都要在群内逐次确认。"));
        if (!external || SeatEngines.IsTextCli(engine))
            list.Add(new(SeatEngines.TextOnly, "仅收发文字", "关闭工具。审查时仍可单独授权复审一份已核验的交付。"));
        return list.ToArray();
    }

    public const string ModeHint = "控制客户端原生工具怎样申请权限。非交互调用中，需要弹窗确认的操作可能被客户端拒绝。";
    public static IEnumerable<ParameterOption> NativeModes(string engine, ExternalAgentCatalogViewModel? catalog)
    {
        if (!SeatEngines.HasPermissionMode(engine)) yield break;
        var detected = catalog?.Find(engine)?.PermissionModes ?? [];
        foreach (var mode in detected.Distinct().OrderByDescending(m => m == "default"))
        {
            if (!SeatEngines.CanUseMode(engine, mode)) continue;
            var option = mode switch
            {
                "default" => new ParameterOption(mode, "默认", "按客户端已有规则处理。需要交互授权的请求可能被拒绝。"),
                "plan" => new(mode, "计划模式", "允许调查和规划，限制写入和执行修改操作。"),
                "acceptEdits" => new(mode, "自动接受编辑", "客户端自动批准符合规则的文件修改，命令仍受其权限规则约束。"),
                "dontAsk" => new(mode, "不询问", "已允许的工具仍可使用，其他需要确认的请求直接拒绝。"),
                "auto" => new(mode, "自动判断", "由客户端判断工具请求是否可自动放行。"),
                _ => null
            };
            if (option is not null) yield return option with { Hint = $"{option.Hint}（{mode}）" };
        }
    }

    public static AgentModelEntry[] ResolveEntries(string? engine, IReadOnlyList<ProviderConnection> providers, ExternalAgentCatalogViewModel? externalAgents)
    {
        if (string.IsNullOrWhiteSpace(engine)) return [];
        if (IsExternalEngine(engine))
        {
            var detected = externalAgents?.EntriesFor(engine) ?? [];
            if (detected.Length > 0) return detected;
            return [new(engine, "客户端默认", false, "", "")];
        }

        var provider = providers.FirstOrDefault(p => p.Id == engine);
        if (provider is null) return [];
        if (provider.Kind == ProviderKind.Demo)
            return [new(provider.Id, "内置离线演示", false, "demo", "demo", [], "", null, false)];

        var modelId = string.IsNullOrWhiteSpace(provider.DefaultModel) ? "" : provider.DefaultModel;
        return
        [
            new(provider.Id, $"自配连接 · {provider.Name}", false, modelId,
                modelId.Length > 0 ? modelId : "连接默认模型", ApplicationEfforts, "", null,
                SupportsCustomContextWindow: provider.Kind == ProviderKind.Ollama)
        ];
    }

    public static ParameterOption[] ResolveSources(AgentModelEntry[] entries, string? currentSource = null, string? activeId = null)
    {
        var list = entries
            .GroupBy(e => e.SourceId, StringComparer.OrdinalIgnoreCase)
            .Select(g => string.IsNullOrWhiteSpace(activeId) || activeId == g.Key
                ? new ParameterOption(g.Key, g.First().SourceLabel)
                : new ParameterOption(g.Key, g.First().SourceLabel, "请在原客户端启用这个来源后刷新，避免调用到其他账号。", false))
            .ToList();
        if (!string.IsNullOrWhiteSpace(currentSource) &&
            list.All(x => !string.Equals(x.Value, currentSource, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(new(currentSource!, currentSource!, "上次保存的来源已不在本机清单中。", false));
        }
        return list.ToArray();
    }

    public static ParameterOption[] ResolveModels(AgentModelEntry[] entries, string? sourceId, string? currentModel = null)
    {
        var filtered = string.IsNullOrWhiteSpace(sourceId)
            ? entries
            : entries.Where(e => string.Equals(e.SourceId, sourceId, StringComparison.OrdinalIgnoreCase)).ToArray();


        var list = new List<ParameterOption>();
        foreach (var e in filtered)
        {
            if (string.IsNullOrWhiteSpace(e.ModelId)) continue;
            if (list.Any(x => string.Equals(x.Value, e.ModelId, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(new(e.ModelId, e.ModelId, e.DisplayName));
        }
        if (!string.IsNullOrWhiteSpace(currentModel) &&
            list.All(x => !string.Equals(x.Value, currentModel, StringComparison.OrdinalIgnoreCase)))
        {
            list.Insert(0, new(currentModel!, currentModel!));
        }
        return list.ToArray();
    }

    public static ParameterOption[] ResolveEfforts(AgentModelEntry[] entries, string? sourceId, string? modelId, string? currentEffort = null)
    {
        var match = FindEntry(entries, sourceId, modelId);
        if (match is not null && modelId?.Length > 0 && modelId != match.ModelId &&
            match.SourceId is "openai" or "deepseek-account") match = null;
        var defaultHint = match is { DefaultReasoningEffort.Length: > 0 } d ? $"默认 ({d.DefaultReasoningEffort})" : "默认";
        var list = new List<ParameterOption> { new("", defaultHint) };
        foreach (var opt in match?.ReasoningOptions ?? [])
        {
            if (!string.IsNullOrWhiteSpace(opt.Value) && list.All(x => !string.Equals(x.Value, opt.Value, StringComparison.OrdinalIgnoreCase)))
                list.Add(new(opt.Value, opt.Value, opt.Label));
        }
        if (!string.IsNullOrWhiteSpace(currentEffort) && modelId?.Contains('/') == true && list.All(x => x.Value != currentEffort))
            list.Add(new(currentEffort, currentEffort));
        return list.ToArray();
    }

    public static bool SupportsCustomContext(string? engine, AgentModelEntry[] entries, string? sourceId, string? modelId, IReadOnlyList<ProviderConnection> providers)
    {
        if (engine == "codex") return true;
        if (!IsExternalEngine(engine))
        {
            var p = providers.FirstOrDefault(x => x.Id == engine);
            return p is not null && p.Kind != ProviderKind.Demo;
        }
        return FindEntry(entries, sourceId, modelId)?.SupportsCustomContextWindow == true;
    }

    public static AgentModelEntry? FindEntry(AgentModelEntry[] entries, string? sourceId, string? modelId)
    {
        if (entries.Length == 0) return null;
        return entries.FirstOrDefault(e =>
                   (string.IsNullOrWhiteSpace(sourceId) || string.Equals(e.SourceId, sourceId, StringComparison.OrdinalIgnoreCase)) &&
                   !string.IsNullOrWhiteSpace(modelId) && string.Equals(e.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
               ?? entries.FirstOrDefault(e => string.IsNullOrWhiteSpace(sourceId) || string.Equals(e.SourceId, sourceId, StringComparison.OrdinalIgnoreCase))
               ?? entries[0];
    }

    public static int? ParseContextWindow(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = text.Trim();
        var preset = ContextPresets.FirstOrDefault(p =>
            string.Equals(p.Label, clean, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Value, clean, StringComparison.OrdinalIgnoreCase));
        if (preset is not null)
            return int.TryParse(preset.Value, out int pv) && pv >= 1024 ? pv : null;
        if (int.TryParse(clean, out int exact) && exact >= 1024) return exact;
        if (clean.EndsWith("k", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(clean[..^1].Trim(), out int kVal) && kVal >= 1)
            return kVal * 1024;
        return null;
    }
}
