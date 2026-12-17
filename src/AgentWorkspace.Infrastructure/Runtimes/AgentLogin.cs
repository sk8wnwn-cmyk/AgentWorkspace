using System.Diagnostics;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

public static class AgentLogin
{
    public static string Open(string engine, Func<string> dshClient)
    {
        var (start, hint) = Resolve(engine, dshClient);
        try
        {
            using var process = Process.Start(start);
            if (process is null) throw Missing();
            return hint + "，完成后请刷新本机 Agent。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw Missing();
        }
    }

    private static DomainException Missing() => new("LoginUnavailable", "未找到可用的原生登录入口，请确认安装后刷新。");

    internal static (ProcessStartInfo, string) Resolve(string engine, Func<string> dshClient)
    {
        static ProcessStartInfo Start(string? path, params string[] args)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw Missing();
            var start = new ProcessStartInfo(path) { WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false, CreateNoWindow = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return start;
        }
        const string hint = "请在原客户端完成登录";
        if (SeatEngines.IsWorkBuddy(engine))
        {
            var (script, node) = LocalAgentInstallations.FindWorkBuddy(engine);
            if (script is null) throw Missing();
            var start = Start(node, script);
            start.Environment["CODEBUDDY_CONFIG_DIR"] = LocalAgentInstallations.BuddyHome(engine);
            return (start, "请在打开的 CodeBuddy CLI 中输入 /login");
        }
        return engine switch
        {
            "dsh" or "dsh-desktop" => (Start(dshClient()), hint),
            "codex" => (Start(DialogueCliRuntime.FindCodexExecutable(), "login"), hint),
            "deveco" or "opencode" or "claude" => (Start(LocalAgentInstallations.Find(engine), "auth", "login"), hint),
            "claude-haha" => (Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Claude Code Haha", "claude-code-desktop.exe")), "请在 CCHaha 中登录或配置模型来源"),
            _ => throw Missing()
        };
    }
}
