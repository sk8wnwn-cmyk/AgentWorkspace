using System.Diagnostics;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class SettingsPageViewModel(ShellViewModel shell) : PageViewModel(shell)
{
    private bool _loading;
    [ObservableProperty] private string _theme = "WarmDark";
    [ObservableProperty] private string _accentTone = "Graphite";
    [ObservableProperty] private string _fontFamily = "HarmonyOS";
    [ObservableProperty] private string _iconPack = "Lucide";
    [ObservableProperty] private int _glassTransparency = AppSettings.DefaultGlassTransparency;
    [ObservableProperty] private bool _reduceMotion;
    partial void OnGlassTransparencyChanged(int value)
    {
        if (!_loading) Services.ThemeService.PreviewGlass(value);
    }
    [RelayCommand] private void ResetGlass() => GlassTransparency = AppSettings.DefaultGlassTransparency;
    [ObservableProperty] private bool _useSemanticRouter;
    [ObservableProperty] private string _routerProviderId = "demo";
    [ObservableProperty] private string _routerModelId = "demo";
    [ObservableProperty] private string _maxExecutions = "12";
    [ObservableProperty] private string _maxRequests = "40";
    [ObservableProperty] private string _maxTools = "24";
    [ObservableProperty] private string _maxMinutes = "15";

    public IReadOnlyList<Choice<string>> Themes { get; } =
    [
        new("Light", "日光冰晶（浅色）"),
        new("Alabaster", "暖白纸感（浅色）"),
        new("Dark", "烟熏黑曜石（深色）"),
        new("WarmDark", "暖碳柔光（深色）"),
        new("System", "跟随系统")
    ];
    public IReadOnlyList<Choice<string>> AccentTones { get; } =
    [
        new("Cobalt", "棱镜钴蓝"),
        new("Iris", "星云靛紫"),
        new("Emerald", "青瓷翠绿"),
        new("Amber", "暖金琥珀"),
        new("Graphite", "极简石墨")
    ];
    public IReadOnlyList<Choice<string>> IconPacks { get; } =
    [
        new("Lucide", "Lucide · 简约线条"), new("Fluent", "Fluent · 柔和轮廓"),
        new("Tabler", "Tabler · 几何线框"), new("Heroicons", "Heroicons · 实心")
    ];

    partial void OnThemeChanged(string value)
    {
        if (!_loading) Services.ThemeService.Apply(value, animate: true, reduceMotion: ReduceMotion, accentTone: AccentTone);
    }

    partial void OnAccentToneChanged(string value)
    {
        if (!_loading) Services.ThemeService.Apply(Theme, animate: true, reduceMotion: ReduceMotion, accentTone: value);
    }

    partial void OnIconPackChanged(string value)
    {
        if (!_loading) Services.ThemeService.ApplyIconPack(value);
    }
    public IReadOnlyList<Choice<string>> Fonts { get; } =
    [
        new("HarmonyOS", "HarmonyOS Sans SC（鸿蒙黑体）"),
        new("MiSans", "MiSans（小米字体）"),
        new("System", "系统默认（微软雅黑）")
    ];

    partial void OnFontFamilyChanged(string value)
    {
        if (_loading) return;
        Services.ThemeService.ApplyFont(value, animate: true, reduceMotion: ReduceMotion);
    }

    internal string[] IdleColors { get; private set; } = AuroraPalette.DefaultIdle();
    internal string[] RunningColors { get; private set; } = AuroraPalette.DefaultRunning();
    internal bool? PreviewRunning { get; private set; }
    internal event Action? PaletteChanged;
    internal event Action? PaletteReset;

    internal void PreviewPalette(bool? running, string[]? colors = null)
    {
        if (running.HasValue && colors is not null && AuroraPalette.IsValid(colors))
        {
            if (running.Value) RunningColors = colors;
            else IdleColors = colors;
        }
        PreviewRunning = running;
        PaletteChanged?.Invoke();
    }

    internal void ResetPreview()
    {
        PreviewPalette(null);
        PaletteReset?.Invoke();
    }

    public void Load()
    {
        _loading = true;
        try
        {
            var s = Shell.State.Settings;
            IdleColors = AuroraPalette.IsValid(s.IdleColors) ? [.. s.IdleColors] : AuroraPalette.DefaultIdle();
            RunningColors = AuroraPalette.IsValid(s.RunningColors) ? [.. s.RunningColors] : AuroraPalette.DefaultRunning();
            ResetPreview();
            GlassTransparency = Math.Clamp(s.GlassTransparency, 0, 100);
            Theme = Services.ThemeService.ResolveTheme(s.Theme);
            AccentTone = Services.ThemeService.ResolveAccent(s.AccentTone);
            Services.ThemeService.Apply(Theme, animate: false, reduceMotion: s.ReduceMotion, accentTone: AccentTone, transparency: GlassTransparency);
            IconPack = Services.ThemeService.ResolveIconPack(s.IconPack);
            Services.ThemeService.ApplyIconPack(IconPack);
            FontFamily = string.IsNullOrWhiteSpace(s.FontFamily) ? "HarmonyOS" : s.FontFamily;
            ReduceMotion = s.ReduceMotion;
            UseSemanticRouter = s.UseSemanticRouter;
            RouterProviderId = s.RouterProviderId;
            RouterModelId = s.RouterModelId;
            MaxExecutions = s.DefaultLimits.MaxExecutions.ToString();
            MaxRequests = s.DefaultLimits.MaxModelRequests.ToString();
            MaxTools = s.DefaultLimits.MaxToolCalls.ToString();
            MaxMinutes = s.DefaultLimits.MaxMinutes.ToString();
        }
        finally { _loading = false; }
    }

    [RelayCommand] private async Task SaveAsync()
    {
        if (!int.TryParse(MaxExecutions, out var exec) || !int.TryParse(MaxRequests, out var requests) || !int.TryParse(MaxTools, out var tools) || !int.TryParse(MaxMinutes, out var minutes))
        { Shell.Notice = "执行上限必须填写整数。"; return; }
        var value = new AppSettings
        {
            Theme = Theme,
            AccentTone = AccentTone,
            IdleColors = [.. IdleColors],
            RunningColors = [.. RunningColors],
            IconPack = IconPack,
            FontFamily = FontFamily,
            GlassTransparency = GlassTransparency,
            ReduceMotion = ReduceMotion,
            UseSemanticRouter = UseSemanticRouter,
            RouterProviderId = RouterProviderId,
            RouterModelId = RouterModelId,
            DefaultLimits = new() { MaxExecutions = exec, MaxModelRequests = requests, MaxToolCalls = tools, MaxMinutes = minutes }
        };
        if (await Shell.ActAsync(async () => await Shell.CallAsync<bool>("settings.save", value), "设置已保存，执行限额对新任务生效。"))
        {
            ResetPreview();
            Services.ThemeService.Apply(value.Theme, animate: true, reduceMotion: value.ReduceMotion, accentTone: value.AccentTone);
            Services.ThemeService.ApplyFont(FontFamily, animate: true, reduceMotion: ReduceMotion);
        }
    }

    [RelayCommand] private void OpenDataDirectory() => Process.Start(new ProcessStartInfo(Shell.DataRoot) { UseShellExecute = true });
    [RelayCommand] private async Task BackupAsync()
    {
        var picker = new Microsoft.Win32.SaveFileDialog { Filter = "SQLite一致性备份|*.db", FileName = "AgentWorkspace-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".db" };
        if (picker.ShowDialog() == true)
            await Shell.ActAsync(async () => await Shell.CallAsync<bool>("workspace.backup", new PathRequest("", picker.FileName)), "数据库已备份。产物文件需另行保留；备份不含API凭据。");
    }
}
