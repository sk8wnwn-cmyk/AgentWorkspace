using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Processes;

namespace AgentWorkspace.Worker.Bridges;

internal sealed class DshAcpConnection : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ProcessJob _job;
    private readonly Task _drainErrors;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly string _patch;
    private int _sequence;
    internal (string Provider, string Model) Route { get; }

    internal static string ClientPermission(string permission) => permission switch
    {
        SeatEngines.ReviewedTools => "workspace-write",
        "workspace-write" or "danger-full-access" => permission,
        _ => "read-only"
    };
    internal static string ApprovalPatch(string permission) => permission == SeatEngines.ReviewedTools
        ? "- id: approval\n  config:\n    policy: ask\n" : "";

    internal DshAcpConnection(AgentDefinition agent)
    {
        string path = DshSessionReader.Executable();
        var start = new ProcessStartInfo(path) { WorkingDirectory = agent.WorkspacePath, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
        start.Environment["ELECTRON_RUN_AS_NODE"] = "1";
        start.Environment["DSH_PERMISSION_MODE"] = ClientPermission(agent.Seat!.Permission);
        start.ArgumentList.Add("--expose-internals");
        start.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(path)!, @"resources\app.asar\dsh\node_modules\@deepseek-ai\dsh-desktop-host\lib\cli.js"));
        start.ArgumentList.Add("acp");

        var home = Environment.GetEnvironmentVariable("DSH_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
        var desktopPatch = Path.Combine(home, "profiles", "desktop", "cordis.patch.yml");
        var route = DesktopRoute(desktopPatch);
        var explicitSource = agent.Seat.ModelSource.Trim();
        if (explicitSource.Length > 0) route = (explicitSource, route.Model);
        else if (agent.Seat.DesktopModelProvider.Length > 0) route = (agent.Seat.DesktopModelProvider, route.Model);

        var requested = agent.Seat.Model.Trim();
        if (requested.Length > 0)
        {
            int slash = requested.IndexOf('/');
            route = slash > 0 && explicitSource.Length == 0
                ? (requested[..slash], requested[(slash + 1)..])
                : slash > 0 && string.Equals(requested[..slash], explicitSource, StringComparison.OrdinalIgnoreCase)
                    ? (explicitSource, requested[(slash + 1)..])
                    : (route.Provider, requested);
        }
        Route = route;
        if (File.Exists(desktopPatch)) { start.ArgumentList.Add("--patch"); start.ArgumentList.Add(desktopPatch); }
        _patch = Path.Combine(Path.GetTempPath(), $"agentworkspace-dsh-acp-{Guid.NewGuid():N}.yml");
        File.WriteAllText(_patch, ApprovalPatch(agent.Seat.Permission) + "- id: acp\n  config:\n" +
            $"    provider: {JsonSerializer.Serialize(route.Provider)}\n    model: {JsonSerializer.Serialize(route.Model)}\n", new UTF8Encoding(false));
        start.ArgumentList.Add("--patch");
        start.ArgumentList.Add(_patch);
        try
        {
            _process = Process.Start(start) ?? throw Error("无法启动 DeepSeek Harness 后台接口。");
            try { _job = new ProcessJob(_process); }
            catch { _process.Kill(true); _process.Dispose(); throw; }
            _drainErrors = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        }
        catch { RemovePatch(); throw; }
    }

    internal async Task InitializeAsync(CancellationToken ct)
    {
        var hello = await RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, ct);
        if (!hello.TryGetProperty("protocolVersion", out var version) || !version.TryGetInt32(out var number) || number != 1)
            throw Error("本机 DSH 的 ACP 协议版本不兼容。");
    }

    internal async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct,
        Func<JsonElement, Task>? receive = null)
    {
        int id = ++_sequence;
        await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct);
        while (await _process.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith('{')) continue;
            using var document = JsonDocument.Parse(line);
            var frame = document.RootElement;
            if (frame.TryGetProperty("method", out _))
            {
                if (receive is not null) await receive(frame);
                else if (frame.TryGetProperty("id", out var call)) await UnsupportedAsync(call, ct);
                continue;
            }
            if (!frame.TryGetProperty("id", out var response) || response.ValueKind != JsonValueKind.Number || response.GetInt32() != id) continue;
            if (frame.TryGetProperty("error", out var error))
            {
                var detail = error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                    ? PublicExecutionText.Clean(message.GetString() ?? "") : "";
                if (method == "session/prompt" &&
                    (detail.Contains("Insufficient Balance", StringComparison.OrdinalIgnoreCase) ||
                     detail.Contains("ACCOUNT_QUOTA", StringComparison.OrdinalIgnoreCase) ||
                     detail.Contains("QUOTA", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new DomainException("DshQuota", $"DSH 账户余额或额度不足（{detail}）。请在 DeepSeek 充值或在 DSH 中切换可用模型渠道后点「继续」。");
                }
                throw Error(method switch
                {
                    "initialize" => "本机 DeepSeek Harness 无法初始化 ACP，请更新 DSH 安装。",
                    "session/new" or "session/resume" => "DSH 无法准备会话。请检查模型配置、工作目录或已有会话状态。",
                    "session/set_config_option" => detail.Length > 0 ? $"DSH 模型或思考强度设置不受支持：{detail}" : "DSH 模型或思考强度设置失败。",
                    _ => detail.Length > 0 ? $"DSH 请求失败：{detail}" : "DSH 没有完成请求。请检查模型连接和权限。"
                });
            }
            return frame.GetProperty("result").Clone();
        }
        throw Error("DSH 后台进程已退出。请确认本机版本支持 ACP，且已配置可用模型。");
    }

    internal Task ReplyAsync(JsonElement id, object result, CancellationToken ct) => SendAsync(new { jsonrpc = "2.0", id, result }, ct);
    internal Task UnsupportedAsync(JsonElement id, CancellationToken ct) => SendAsync(new
    { jsonrpc = "2.0", id, error = new { code = -32601, message = "Unsupported client request" } }, ct);

    internal async Task CancelAsync(string sessionId)
    {
        if (_process.HasExited) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await SendAsync(new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId } }, timeout.Token); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
    }

    private async Task SendAsync<T>(T message, CancellationToken ct)
    {
        await _writer.WaitAsync(ct);
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message, WireJson.Options).AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }
        finally { _writer.Release(); }
    }

    private static (string Provider, string Model) DesktopRoute(string path)
    {
        string provider = "deepseek-account", model = "deepseek-flash";
        if (!File.Exists(path)) return (provider, model);
        bool inDefault = false;
        foreach (var raw in File.ReadLines(path))
        {
            var text = raw.Trim();
            if (text.StartsWith("- id:", StringComparison.Ordinal))
            {
                if (inDefault) break;
                inDefault = text[5..].Trim().Trim('\'', '"') == "agent-default-model";
            }
            if (!inDefault) continue;
            var value = text[(text.IndexOf(':') + 1)..].Trim().Trim('\'', '"');
            if (value.Length is 0 or > 128 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) continue;
            if (text.StartsWith("provider:", StringComparison.Ordinal)) provider = value;
            if (text.StartsWith("model:", StringComparison.Ordinal)) model = value;
        }
        return (provider, model);
    }

    private void RemovePatch() { try { File.Delete(_patch); } catch (IOException) { } }

    public async ValueTask DisposeAsync()
    {
        try
        {
            try { _process.StandardInput.Close(); } catch (IOException) { }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await _process.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { _job.Dispose(); }
            try { await _drainErrors.WaitAsync(timeout.Token); } catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
        finally { _job.Dispose(); _process.Dispose(); _writer.Dispose(); RemovePatch(); }
    }

    internal static DomainException Error(string message) => new("DshAcp", message);
}
