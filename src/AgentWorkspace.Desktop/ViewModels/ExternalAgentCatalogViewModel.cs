using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ExternalAgentCatalogViewModel(IWorkspaceClient client, Action<string>? notify = null) : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    [ObservableProperty] private string _codexLimit = "";
    [ObservableProperty] private string _quotaHint = "读取 Codex 账号当前额度";
    private DateTimeOffset _lastQuota;
    private bool _readingQuota;

    public static string FormatQuota(AccountQuota quota)
    {
        var parts = new List<string>();
        foreach (var window in quota.Windows)
        {
            string duration = window.Minutes switch
            {
                10080 => "周", int m when m % 60 == 0 => $"{m / 60} 小时",
                int m => $"{m} 分钟", _ => "周期"
            };
            parts.Add($"{duration}已用 {window.UsedPercent:0.##}% · 剩余 {100 - window.UsedPercent:0.##}%");
        }
        if (quota.Unlimited) parts.Add("credits 不限");
        else if (quota.Balance is { } balance) parts.Add($"余额 {balance:0.######} {quota.Unit}");
        return string.Join("　", parts);
    }

    [RelayCommand]
    private Task RefreshQuotaAsync() => UpdateQuotaAsync(force: true);

    internal async Task UpdateQuotaAsync(bool force = false)
    {
        if (_readingQuota || _lifetime.IsCancellationRequested || !force &&
            DateTimeOffset.UtcNow - _lastQuota < TimeSpan.FromSeconds(30)) return;
        _readingQuota = true;
        _lastQuota = DateTimeOffset.UtcNow;
        var token = _lifetime.Token;
        try
        {
            var quota = await client.SendAsync<AccountQuota>("engines.quota", new PathRequest("codex"), ct: token);
            if (token.IsCancellationRequested) return;
            CodexLimit = FormatQuota(quota);
            QuotaHint = $"Codex 账号额度 · {DateTime.Now:HH:mm} 更新" + string.Concat(quota.Windows.Where(w => w.ResetUtc.HasValue)
                .Select(w => $"\n{DateTimeOffset.FromUnixTimeSeconds(w.ResetUtc!.Value).LocalDateTime:MM-dd HH:mm} 重置"));
            if (CodexLimit.Length == 0 && force) notify?.Invoke("Codex 未返回额度，请核对登录状态。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CodexLimit = "";
            if (!token.IsCancellationRequested && force) notify?.Invoke("暂时无法读取 Codex 额度。");
        }
        finally { _readingQuota = false; }
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary)), NotifyPropertyChangedFor(nameof(Inventory))]
    private ExternalAgentCatalogStatus _status = new(null);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary)), NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isRefreshing;

    public sealed record InventoryRow(string Agent, string Source, string Models, string Engine)
    {
        public bool CanLogin => SeatEngines.HasLogin(Engine);
        public AgentIdentity Identity => new(AgentIdentity.BrandFor(Engine), Agent[..1], "#E1EDFF", "");
    }

    public IEnumerable<InventoryRow> Inventory
    {
        get
        {
            foreach (var probe in Status.Catalog?.Engines ?? [])
            {
                if (probe.Status == ExternalAgentAvailability.Missing) continue;
                var entries = EntriesFor(probe.Engine);
                if (entries.Length == 0)
                {
                    yield return new(SeatEngines.DisplayName(probe.Engine), "", SeatParameterCatalog.EngineHint(probe.Engine, probe.Status) ?? "未返回模型清单", probe.Engine);
                    continue;
                }
                foreach (var source in entries.GroupBy(e => e.SourceId))
                {
                    var models = source.Select(e => e.ModelId).Where(id => id.Length > 0).Distinct().ToList();
                    var efforts = source.Select(e => string.Join(", ", (e.ReasoningOptions ?? []).Select(x => x.Value))).Distinct().ToList();
                    var lines = new List<string> { models.Count == 0 ? "未返回清单，可在席位中手填模型 ID" : string.Join("  ·  ", models) };
                    if (efforts.Count == 1 && efforts[0].Length > 0) lines.Add("思考强度    " + efforts[0]);
                    if (efforts.Count > 1) lines.Add("思考强度随模型变化，选择模型后查看。");
                    if (probe.PermissionModes is { Length: > 0 } modes)
                        lines.Add("客户端权限    " + string.Join("  ·  ", modes));
                    if (probe.Origin == "model.json") lines.Add("仅本机偏好，客户端没有返回可用模型。");
                    if (probe.Engine is "deveco" or "opencode") lines.Add("群聊工具策略    plan · deny");
                    if (SeatEngines.IsWorkBuddy(probe.Engine)) lines.Add("需 CodeBuddy CLI 登录，帮助清单不代表账号可用。");
                    if (SeatEngines.HasPermissionMode(probe.Engine)) lines.Add("群聊保留逐次审批，不提供 bypassPermissions。");
                    if (probe.ActiveSourceId is { Length: > 0 } current && current != source.Key)
                        lines.Add("需在客户端启用此来源后再调用。");
                    var label = string.Join("  ·  ", new[] { source.First().SourceLabel, probe.Origin }
                        .Where(v => !string.IsNullOrWhiteSpace(v) && v != SeatEngines.Name(probe.Engine)));
                    yield return new(SeatEngines.DisplayName(probe.Engine), label, string.Join(Environment.NewLine, lines), probe.Engine);
                }
            }
        }
    }

    public string Summary
    {
        get
        {
            if (IsRefreshing) return Status.Catalog is null ? "正在首次检测本机 Agent 与模型…" : "正在更新本机 Agent 与模型…";
            if (Status.RefreshFailed) return Status.Catalog is null ? "检测失败，可点右上角刷新重试。" : "更新失败，当前显示上次检测结果。";
            if (Status.Catalog is not { } catalog) return "等待首次检测。";
            var available = catalog.Engines.Count(engine => engine.Status == ExternalAgentAvailability.Available);
            int cli = catalog.Engines.Count(e => e.Status == ExternalAgentAvailability.CliDetected);
            var models = catalog.Engines.Where(engine => SeatParameterCatalog.IsSelectable(engine.Status))
                .Sum(engine => EntriesFor(engine.Engine).Count(entry => entry.ModelId.Length > 0));
            return $"已就绪 {available} 个 Agent · {cli} 个命令行入口 · {models} 个模型选项 · 更新于 {catalog.CheckedUtc.LocalDateTime:MM-dd HH:mm}";
        }
    }

    public ExternalAgentProbe? Find(string? engine) => Status.Catalog?.Engines
        .FirstOrDefault(item => item.Engine == (engine == "dsh-desktop" ? "dsh" : engine));

    public AgentModelEntry[] EntriesFor(string? engine)
    {
        var normalized = engine == "dsh-desktop" ? "dsh" : engine ?? "";
        var probe = Find(normalized);
        if (probe is null) return [];
        if (probe.Entries is { Length: > 0 } entries) return entries;
        if (probe.Models is not { Length: > 0 } models) return [];

        // Old caches have IDs only. Don't infer provider-specific reasoning options.
        return models.Select(raw =>
        {
            int slash = normalized == "dsh" ? raw.IndexOf('/') : -1;
            var source = slash > 0 ? raw[..slash] : normalized switch
            {
                "codex" => "openai", "dsh" => "deepseek-account", _ => normalized
            };
            var id = slash > 0 ? raw[(slash + 1)..] : raw;
            return new AgentModelEntry(source, source, source is "openai" or "deepseek-account", id, id);
        }).ToArray();
    }

    [RelayCommand]
    private async Task LoginAsync(string? engine)
    {
        if (engine is null || !SeatEngines.HasLogin(engine)) return;
        try
        {
            if (engine == "codex") { CodexLimit = ""; _lastQuota = default; }
            var message = await client.SendAsync<string>("engines.login", new PathRequest(engine), ct: _lifetime.Token);
            notify?.Invoke(message);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { notify?.Invoke("无法打开登录入口，请检查客户端安装并刷新。"); }
    }

    public Task InitializeAsync() => UpdateAsync("engines.initialize");

    private bool CanRefresh() => !IsRefreshing && !_lifetime.IsCancellationRequested;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => UpdateAsync("engines.refresh");

    private async Task UpdateAsync(string method)
    {
        if (!CanRefresh()) return;
        var token = _lifetime.Token;
        IsRefreshing = true;
        try
        {
            Status = await client.SendAsync<ExternalAgentCatalogStatus>(method, ct: token);
            while (Status.IsRefreshing)
            {
                await Task.Delay(250, token);
                Status = await client.SendAsync<ExternalAgentCatalogStatus>("engines.catalog", ct: token);
            }
            if (method == "engines.refresh" && Find("codex")?.Status == ExternalAgentAvailability.Available)
                _ = UpdateQuotaAsync(force: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Status = Status with { IsRefreshing = false, RefreshFailed = true };
        }
        finally { IsRefreshing = false; }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
