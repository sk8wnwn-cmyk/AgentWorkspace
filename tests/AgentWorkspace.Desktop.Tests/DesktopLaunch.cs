using System.Diagnostics;

namespace AgentWorkspace.Desktop.Tests;

internal static class DesktopLaunch
{
    internal static ProcessStartInfo Create(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "artifacts/validation/ui-032/evidence"));
        var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
        var target = Environment.GetEnvironmentVariable("AGENTWORKSPACE_TEST_EXE");
        if (!string.IsNullOrWhiteSpace(target))
        {
            info.FileName = Path.GetFullPath(target);
            info.WorkingDirectory = Path.GetDirectoryName(info.FileName)!;
        }
        else
        {
            var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            info.FileName = Path.Combine(root, ".tools/dotnet/dotnet.exe");
            info.Environment["DOTNET_ROOT"] = Path.Combine(root, ".tools/dotnet");
            info.ArgumentList.Add(Path.Combine(root, $"src/AgentWorkspace.Desktop/bin/{config}/net10.0-windows/AgentWorkspace.dll"));
        }
        return info;
    }
}
