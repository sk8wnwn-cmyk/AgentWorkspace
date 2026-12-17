using System.Text.Json;

namespace AgentWorkspace.Desktop.Services;

public sealed record WindowLayout(double Width = 1280, double Height = 820, bool SidebarCollapsed = false, bool Maximized = false);

/// <summary>UI preferences only; runtime scheduling and credentials remain in the Worker.</summary>
public static class WindowLayoutStore
{
    public static WindowLayout Load(string? path)
    {
        if (path is null || !File.Exists(path)) return new();
        try { return JsonSerializer.Deserialize<WindowLayout>(File.ReadAllText(path)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public static bool TrySave(string? path, WindowLayout state)
    {
        if (path is null) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
