using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using AgentWorkspace.Desktop.ViewModels;
using Microsoft.Win32;

namespace AgentWorkspace.Desktop.Services;

internal static class InstalledAgentIcons
{
    private static readonly Dictionary<AgentBrand, BitmapSource?> Cache = [];

    internal static BitmapSource? Get(AgentBrand brand)
    {
        if (brand is AgentBrand.Initial or AgentBrand.BuiltIn) return null;
        if (!Cache.TryGetValue(brand, out var icon))
            Cache[brand] = icon = TryRead(() => Normalize(brand switch
            {
                AgentBrand.Codex => ReadCodex(),
                AgentBrand.DeepSeekHarness => ReadDsh(),
                _ => ReadApplication(brand)
            }));
        return icon;
    }

    // Remove transparent installer padding only; retain the proportions of the actual artwork.
    private static BitmapSource? Normalize(BitmapSource? source)
    {
        if (source is null) return null;
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int w = bitmap.PixelWidth, h = bitmap.PixelHeight, left = w, top = h, right = -1, bottom = -1;
        if (w > 1024 || h > 1024) return null;
        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels(pixels, w * 4, 0);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (pixels[4 * (y * w + x) + 3] < 36) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        if (right < left || bottom < top) return null;
        var result = new CroppedBitmap(bitmap, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
        result.Freeze();
        return result;
    }

    private static readonly Lazy<Dictionary<AgentBrand, string>> Applications = new(DiscoverApplications);

    private static Dictionary<AgentBrand, string> DiscoverApplications()
    {
        var result = new Dictionary<AgentBrand, string>();
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var path in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                                     @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            using var apps = root.OpenSubKey(path);
            if (apps is null) continue;
            foreach (var key in apps.GetSubKeyNames())
            {
                using var app = apps.OpenSubKey(key);
                if (app?.GetValue("DisplayName") is not string name) continue;
                var brand = name.Split(' ')[0].ToLowerInvariant() switch
                {
                    "workbuddy" when name.StartsWith("WorkBuddy AI", StringComparison.OrdinalIgnoreCase) => AgentBrand.WorkBuddyAI,
                    "workbuddy" => AgentBrand.WorkBuddy,
                    "claude" when name.Contains("Haha") => AgentBrand.CCHaha,
                    "claude" => AgentBrand.Claude,
                    "deveco" => AgentBrand.DevEco,
                    "opencode" => AgentBrand.OpenCode,
                    "豆包" => AgentBrand.Doubao,
                    "qoder" => AgentBrand.Qoder,
                    "antigravity" => AgentBrand.Antigravity,
                    "zcode" => AgentBrand.ZCode,
                    _ => AgentBrand.Initial
                };
                if (brand == AgentBrand.Initial || app.GetValue("DisplayIcon") is not string spec) continue;
                var icon = spec.Split(',')[0].Trim('"');
                if (!Path.IsPathFullyQualified(icon) || icon.StartsWith(@"\\") || !File.Exists(icon)) continue;
                if (brand == AgentBrand.ZCode && File.Exists(Path.Combine(Path.GetDirectoryName(icon)!, "ZCode.exe")))
                    icon = Path.Combine(Path.GetDirectoryName(icon)!, "ZCode.exe");
                result.TryAdd(brand, icon);
            }
        }
        return result;
    }

    private static BitmapSource? ReadApplication(AgentBrand brand)
    {
        if (Applications.Value.TryGetValue(brand, out var icon)) return Extract(icon);
        if (brand == AgentBrand.Qoder)
        {
            var versions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Qoder CN", ".qoder-versions");
            if (Directory.Exists(versions))
                foreach (var dir in Directory.EnumerateDirectories(versions).OrderDescending())
                    if (File.Exists(Path.Combine(dir, "Qoder CN.exe"))) return Extract(Path.Combine(dir, "Qoder CN.exe"));
        }
        return null;
    }

    private static BitmapSource? Extract(string path)
    {
        using var icon = System.Drawing.Icon.ExtractIcon(path, 0, 128) ?? System.Drawing.Icon.ExtractAssociatedIcon(path);
        return icon is null ? null : Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
    }

    private static BitmapSource? TryRead(Func<BitmapSource?> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
            System.Runtime.InteropServices.ExternalException or ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    private static BitmapSource? ReadCodex()
    {
        const string repository = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        using var packages = Registry.CurrentUser.OpenSubKey(repository);
        if (packages is null) return null;
        var names = packages.GetSubKeyNames()
            .Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) && n.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(n => Version.TryParse(n.Split('_')[1], out var version) ? version : null);
        foreach (var name in names)
        {
            using var package = packages.OpenSubKey(name);
            if (package?.GetValue("PackageRootFolder") is not string root || !Path.IsPathFullyQualified(root)) continue;
            foreach (var fileName in new[] { "Square44x44Logo.targetsize-256_altform-lightunplated.png", "Square44x44Logo.targetsize-48_altform-lightunplated.png", "Square44x44Logo.targetsize-32_altform-lightunplated.png", "Square44x44Logo.png" })
            {
                var path = Path.Combine(root, "assets", fileName);
                if (!File.Exists(path)) continue;
                using var stream = File.OpenRead(path);
                var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                image.Freeze();
                return image;
            }
        }
        return null;
    }

    private static BitmapSource? ReadDsh()
    {
        const string registration = @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\1bf39983-50d0-5fe0-9ef4-cece76f67c5e";
        foreach (var hive in new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" })
        {
            if (Registry.GetValue(hive + registration, "InstallLocation", null) is not string root || !Path.IsPathFullyQualified(root)) continue;
            var executable = Path.Combine(root, "DeepSeek Harness.exe");
            if (!File.Exists(executable)) continue;
            return Extract(executable);
        }
        return null;
    }
}
