using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Processes;
using Microsoft.Win32;

namespace AgentWorkspace.Infrastructure.Runtimes;

/// <summary>One explicit CLI turn per dispatch. Session identities are owned by individual group seats.</summary>
public sealed class DialogueCliRuntime : IAgentRuntime
{
    public RuntimeCapabilities Capabilities { get; } = new(false, true, true, "按引擎支持的参数运行独立对话并转发公开事件。",
        TracksExternalDispatch: true);

    public static ProcessStartInfo StartInfo(AgentDefinition agent) => BuildStartInfo(agent, out _);

    private static ProcessStartInfo BuildStartInfo(AgentDefinition agent, out string? tempPatchPath)
    {
        tempPatchPath = null;
        var seat = agent.Seat!;
        var start = new ProcessStartInfo { WorkingDirectory = agent.WorkspacePath, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        var args = start.ArgumentList;
        if (seat.Engine == "codex")
        {
            start.FileName = FindCodexExecutable()
                ?? throw new DomainException("CliMissing", "找不到官方 Codex CLI，请安装后重新打开软件。");
            var sandbox = seat.Permission is "read-only" or "workspace-write" or "danger-full-access" ? seat.Permission : "read-only";
            // Prefer the supported Windows sandbox while preserving the seat's permissions and managed requirements.
            args.Add("-c"); args.Add("features.prefer_mxc=true");
            if (seat.ModelSource.Length > 0 && seat.ModelSource != "codex")
            {
                args.Add("-c"); args.Add($"model_provider={JsonSerializer.Serialize(seat.ModelSource)}");
            }
            if (seat.ReasoningEffort.Length > 0)
            {
                args.Add("-c"); args.Add($"model_reasoning_effort={JsonSerializer.Serialize(seat.ReasoningEffort)}");
            }
            if (seat.ContextWindow is > 0)
            {
                args.Add("-c"); args.Add($"model_context_window={seat.ContextWindow.Value}");
            }
            args.Add("exec"); args.Add("--sandbox"); args.Add(sandbox); args.Add("--skip-git-repo-check"); args.Add("--json");
            if (seat.Model.Length > 0) { args.Add("--model"); args.Add(seat.Model); }
            if (agent.SessionId.Length > 0) { args.Add("resume"); args.Add(agent.SessionId); }
        }
        else if (seat.Engine == "dsh")
        {
            const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\1bf39983-50d0-5fe0-9ef4-cece76f67c5e";
            var folder = new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" }.Select(h => Registry.GetValue(h + "\\" + key, "InstallLocation", null) as string)
                .FirstOrDefault(p => p is not null && File.Exists(Path.Combine(p, "DeepSeek Harness.exe")));
            if (folder is null) throw new DomainException("CliMissing", "未发现带官方 headless 命令的 DeepSeek Harness 桌面安装。");
            start.FileName = Path.Combine(folder, "DeepSeek Harness.exe");
            // Same entry point as the desktop installation's runtime/cli/bin/dsh.cmd; prompts never enter cmd.exe.
            start.Environment["ELECTRON_RUN_AS_NODE"] = "1"; args.Add("--expose-internals");
            args.Add(Path.Combine(folder, @"resources\app.asar\dsh\node_modules\@deepseek-ai\dsh-desktop-host\lib\cli.js"));
            args.Add("headless");

            var dshHome = Environment.GetEnvironmentVariable("DSH_HOME")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
            var desktopPatch = Path.Combine(dshHome, "profiles", "desktop", "cordis.patch.yml");
            if (File.Exists(desktopPatch)) { args.Add("--patch"); args.Add(desktopPatch); }

            tempPatchPath = WriteDshRuntimePatch(seat.ModelSource.Trim(), seat.Model.Trim(), seat.ReasoningEffort.Trim());
            args.Add("--patch"); args.Add(tempPatchPath);

            args.Add("--json");
            if (seat.Permission is "read-only" or "workspace-write" or "danger-full-access")
            {
                args.Add("--permission-mode"); args.Add(seat.Permission);
                args.Add("--approval-policy"); args.Add("never");
            }
            if (agent.SessionId.Length > 0) { args.Add("--session-id"); args.Add(agent.SessionId); }
        }
        else throw new DomainException("UnsupportedEngine", "暂不支持该引擎。");
        args.Add("-"); return start;
    }

    public static string? FindCodexExecutable()
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return DesktopCodex() ?? paths.Select(dir => dir.Trim('"')).Where(Path.IsPathFullyQualified)
            .SelectMany(dir => new[]
            {
                Path.Combine(dir, "codex.exe"),
                Path.Combine(dir, @"node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe")
            }).FirstOrDefault(File.Exists);
    }

    private static string? DesktopCodex()
    {
        const string path = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        using var packages = Registry.CurrentUser.OpenSubKey(path);
        if (packages is null) return null;
        var names = packages.GetSubKeyNames().Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
            && n.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(n => Version.TryParse(n.Split('_')[1], out var v) ? v : null);
        foreach (var name in names)
        {
            using var key = packages.OpenSubKey(name);
            if (key?.GetValue("PackageRootFolder") is string root && Path.IsPathFullyQualified(root))
            {
                var cli = Path.Combine(root, "app", "resources", "codex.exe");
                if (File.Exists(cli)) return cli;
            }
        }
        return null;
    }

    private static string WriteDshRuntimePatch(string source, string spec, string effort)
    {
        var sb = new StringBuilder();
        sb.AppendLine("- id: credentials");
        sb.AppendLine("  name: \"@deepseek-ai/dsh-credentials-local\"");
        sb.AppendLine("  disabled: false");
        sb.AppendLine("- id: deepseek-account");
        sb.AppendLine("  name: \"@deepseek-ai/dsh-deepseek-account\"");
        sb.AppendLine("  disabled: false");
        if (!string.IsNullOrWhiteSpace(spec) || !string.IsNullOrWhiteSpace(source) || !string.IsNullOrWhiteSpace(effort))
        {
            var slash = spec.IndexOf('/');
            var provider = !string.IsNullOrWhiteSpace(source) ? source : slash > 0 ? spec[..slash].Trim() : "";
            var model = slash > 0 ? spec[(slash + 1)..].Trim() : spec;
            sb.AppendLine("- id: agent-default-model");
            sb.AppendLine("  name: \"@deepseek-ai/dsh-agent-default-model\"");
            sb.AppendLine("  config:");
            if (provider.Length > 0) sb.AppendLine($"    provider: {JsonSerializer.Serialize(provider)}");
            if (model.Length > 0) sb.AppendLine($"    model: {JsonSerializer.Serialize(model)}");
            if (effort.Length > 0) sb.AppendLine($"    reasoningEffort: {JsonSerializer.Serialize(effort)}");
        }
        var path = Path.Combine(Path.GetTempPath(), $"agentworkspace-dsh-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services, [EnumeratorCancellation] CancellationToken ct)
    {
        var start = BuildStartInfo(request.Agent, out var tempPatch);
        try
        {
            await services.ReserveModelCall(ct);
            if (services.MarkExternalDispatch is { } mark) await mark(ct);
            ct.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new DomainException("CliStart", "无法启动官方 CLI。");
            try
            {
                using var job = new ProcessJob(process);
                using var cancel = ct.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
                var stderrTask = ReadBoundedAsync(process.StandardError, 2048, ct);
                await process.StandardInput.WriteLineAsync(string.Join("\n\n", request.Context.Select(m => m.Content)).AsMemory(), ct);
                process.StandardInput.Close();
                var response = new CliTurnResult();
                var events = new List<AgentEvent>();
                while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    events.Clear();
                    var session = response.Read(line, request.Agent.Seat!.Engine, events);
                    if (session is not null)
                    {
                        if (request.Agent.SessionId.Length != 0 && session != request.Agent.SessionId)
                            throw new DomainException("SessionMismatch", "引擎返回了其他会话，已停止。");
                        yield return new("session", session);
                    }
                    foreach (var item in events) yield return item;
                }
                await process.WaitForExitAsync(ct);
                var stderr = await stderrTask;
                if (process.ExitCode != 0 || !response.Completed || !response.HasSession || string.IsNullOrWhiteSpace(response.Text))
                    throw new DomainException("CliTurnFailed", FormatCliError(request.Agent.Seat!.Engine, response, stderr, process.ExitCode));
                yield return new("result", response.Text);
                yield return new("done");
            }
            finally { if (!process.HasExited) process.Kill(true); }
        }
        finally
        {
            if (tempPatch is not null) try { File.Delete(tempPatch); } catch (IOException) { }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[512];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (sb.Length < maxChars)
                sb.Append(buffer, 0, Math.Min(read, maxChars - sb.Length));
        }
        return sb.ToString();
    }

    public static string FormatCliError(string engine, CliTurnResult result, string stderr, int exitCode)
    {
        var label = engine == "dsh" ? "DSH" : engine == "codex" ? "Codex" : engine;
        var detail = !string.IsNullOrWhiteSpace(result.ErrorMessage) ? result.ErrorMessage : ExtractStderrError(stderr);
        detail = PublicExecutionText.Clean(detail);
        if (result.ErrorCode == "MISSING_CREDENTIAL" || detail.Contains("MISSING_CREDENTIAL", StringComparison.OrdinalIgnoreCase))
            return $"{label} 缺少凭据：{detail}（请在客户端 Models 页面配置 API Key 或切换已配置模型）";
        if (result.ErrorCode == "TRANSPORT")
            return $"{label} 网络连接失败（TRANSPORT）：{detail}（请确认本地模型服务/代理端口已启动且地址可达）";
        if (!string.IsNullOrWhiteSpace(result.ErrorCode) && !string.IsNullOrWhiteSpace(detail))
            return $"{label} 执行失败（{PublicExecutionText.Clean(result.ErrorCode, 80)}）：{detail}";
        if (!string.IsNullOrWhiteSpace(detail))
            return $"{label} 执行失败：{detail}";
        return $"{label} 未完整交付（退出码 {exitCode}），请检查官方客户端登录、模型、权限与工作目录。";
    }

    private static string ExtractStderrError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "";
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())
            .Where(l => !l.Contains("patch: entry ", StringComparison.OrdinalIgnoreCase)).ToList();
        return lines.LastOrDefault() ?? "";
    }

}

public sealed class CliTurnResult
{
    public bool Completed { get; private set; }
    public bool HasSession { get; private set; }
    public string Text { get; private set; } = "";
    public string ErrorCode { get; private set; } = "";
    public string ErrorMessage { get; private set; } = "";
    private string _lastMessageId = "";

    public string? Read(string line, string engine, List<AgentEvent>? events = null)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var type = root.GetProperty("type").GetString();
        if (type == (engine == "codex" ? "thread.started" : "session"))
        {
            var id = root.GetProperty(engine == "codex" ? "thread_id" : "sessionId").GetString();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 160 || id.StartsWith('-')) throw new DomainException("InvalidSession", "引擎会话标识无效。");
            HasSession = true; return id;
        }
        if (engine == "codex" && type is "item.started" or "item.updated" or "item.completed" &&
            root.TryGetProperty("item", out var item))
        {
            if (CodexToolProgress.Field(item, "type") == "agent_message")
            {
                var text = CodexToolProgress.Field(item, "text");
                var id = CodexToolProgress.Field(item, "id");
                if (type == "item.completed")
                {
                    if (Text.Length > 0 && _lastMessageId.Length > 0 && _lastMessageId != id)
                        events?.Add(new("activity", Operation: new("codex:public:" + _lastMessageId, "公开进度", "已输出", Text)));
                    Text = text;
                    _lastMessageId = id;
                }
                if (text.Length > 0) events?.Add(new("preview", text));
            }
            else if (CodexToolProgress.Read(item, type == "item.completed") is { } progress) events?.Add(progress);
        }
        if ((engine == "codex" && type == "turn.completed" || engine == "dsh" && type == "final") &&
            CliMeter.Read(root) is { } usage) events?.Add(usage);
        if (engine == "codex" && type == "turn.completed") Completed = true;
        if (engine == "dsh" && type == "final")
        {
            ExtractNestedError(root);
            Text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            Completed = string.IsNullOrEmpty(ErrorMessage);
        }
        if (engine == "dsh" && type == "status") ExtractNestedError(root);
        if (type is "turn.failed" or "error")
        {
            ExtractNestedError(root);
            if (string.IsNullOrEmpty(ErrorMessage) && root.TryGetProperty("message", out var msg)) ErrorMessage = msg.GetString() ?? "";
            if (string.IsNullOrEmpty(ErrorMessage) && root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var em)) ErrorMessage = em.GetString() ?? "";
            throw new DomainException("CliError", DialogueCliRuntime.FormatCliError(engine, this, "", 1));
        }
        return null;
    }

    private void ExtractNestedError(JsonElement root)
    {
        if (!root.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.Object) return;
        if (reason.TryGetProperty("kind", out var kind) && kind.GetString() == "error" &&
            reason.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            if (err.TryGetProperty("code", out var c)) ErrorCode = c.GetString() ?? "";
            if (err.TryGetProperty("message", out var m)) ErrorMessage = m.GetString() ?? "";
        }
    }
}
