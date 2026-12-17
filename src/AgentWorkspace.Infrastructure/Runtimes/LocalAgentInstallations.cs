using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using Microsoft.Win32;

namespace AgentWorkspace.Infrastructure.Runtimes;

public static class LocalAgentInstallations
{
    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Resolve the native executable again at dispatch. Neither PATH text nor a
    // previous machine's cached executable is used as a shell command.
    internal static string? Find(string engine)
    {
        if (SeatEngines.IsWorkBuddy(engine)) return FindWorkBuddy(engine).Script;
        if (engine == "claude-haha")
        {
            var sidecar = Path.Combine(Local, "Claude Code Haha", "claude-sidecar.exe");
            return File.Exists(sidecar) ? sidecar : null;
        }
        string[] relative = engine switch
        {
            "node" => ["node.exe"],
            "claude" => ["claude.exe", @"node_modules\@anthropic-ai\claude-code\cli.exe",
                @"node_modules\@anthropic-ai\claude-code\node_modules\@anthropic-ai\claude-code-win32-x64\claude.exe"],
            "deveco" => ["deveco.exe", @"node_modules\@deveco\deveco-code\bin\deveco.exe"],
            "opencode" => ["opencode.exe", @"node_modules\opencode-ai\node_modules\opencode-windows-x64\bin\opencode.exe",
                @"node_modules\opencode-windows-x64\bin\opencode.exe"],
            _ => []
        };
        var roots = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(s => s.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Concat([Path.Combine(Home, ".local", "bin"), Path.Combine(Home, ".opencode", "bin"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm")]);
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (root.StartsWith(@"\\") || root.Equals(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var file in relative)
            {
                var path = Path.Combine(root, file);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    // The desktop bundles ship a lite module. The bin/codebuddy shim points at a
    // different (standalone) distribution, which need not exist on this machine.
    internal static string BuddyHome(string engine) => Path.Combine(Home, engine == "workbuddy-ai" ? ".workbuddy-ai" : ".workbuddy");

    internal static (string? Script, string? Node) FindWorkBuddy(string id)
    {
        string exeName = id == "workbuddy-ai" ? "WorkBuddyAI.exe" : "WorkBuddy.exe";
        foreach (var icon in DesktopIcons(id))
        {
            if (!Path.GetFileName(icon).Equals(exeName, StringComparison.OrdinalIgnoreCase)) continue;
            string script = Path.Combine(Path.GetDirectoryName(icon)!, "resources", "app.asar.unpacked",
                "cli", "dist", "codebuddy-lite-wb.mjs");
            if (!File.Exists(script)) continue;
            return (script, Find("node"));
        }
        return default;
    }

    public static async Task<ExternalAgentProbe[]> DetectAsync(CancellationToken ct)
    {
        var standalone = new[] { "claude", "claude-haha", "deveco", "opencode", "workbuddy", "workbuddy-ai" };
        var probes = await Task.WhenAll(standalone.Select(id => LocalCliModels.ProbeAsync(id, ct)));
        var present = probes.OfType<ExternalAgentProbe>().ToList();
        foreach (var id in InstalledDesktopApps().Order(StringComparer.Ordinal))
            if (present.All(p => p.Engine != id)) present.Add(new(id, ExternalAgentAvailability.DesktopOnly));
        return present.ToArray();
    }

    private static HashSet<string> InstalledDesktopApps()
    {
        var found = new HashSet<string>();
        string programs = Path.Combine(Local, "Programs");
        if (File.Exists(Path.Combine(programs, "antigravity", "Antigravity.exe"))) found.Add("antigravity");
        var qoder = Path.Combine(programs, "Qoder CN", ".qoder-versions");
        if (Directory.Exists(qoder))
        {
            try
            {
                if (Directory.EnumerateDirectories(qoder).Any(d => File.Exists(Path.Combine(d, "Qoder CN.exe"))))
                    found.Add("qoder-cn");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        foreach (var (id, _) in RegisteredApps()) found.Add(id);
        return found;
    }

    private static IEnumerable<string> DesktopIcons(string id) =>
        RegisteredApps().Where(item => item.Id == id).Select(item => item.Icon);

    private static List<(string Id, string Icon)> RegisteredApps()
    {
        var found = new List<(string, string)>();
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var path in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                                     @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            try
            {
                using var apps = root.OpenSubKey(path);
                if (apps is null) continue;
                foreach (var key in apps.GetSubKeyNames())
                {
                    using var app = apps.OpenSubKey(key);
                    if (app?.GetValue("DisplayName") is not string name) continue;
                    var id = name.Split(' ')[0].ToLowerInvariant() switch
                    {
                        "workbuddy" when name.StartsWith("WorkBuddy AI ", StringComparison.OrdinalIgnoreCase) => "workbuddy-ai",
                        "workbuddy" => "workbuddy",
                        "豆包" => "doubao",
                        "qoder" when name.StartsWith("Qoder CN", StringComparison.OrdinalIgnoreCase) => "qoder-cn",
                        "antigravity" or "qoder" or "zcode" or "cursor" or "windsurf" or "trae" or "kiro" => name.Split(' ')[0].ToLowerInvariant(),
                        _ => null
                    };
                    if (id is null) continue;
                    var icon = (app.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"');
                    if (icon is not null && Path.IsPathFullyQualified(icon) && !icon.StartsWith(@"\\") && File.Exists(icon))
                        found.Add((id, icon));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return found;
    }
}
