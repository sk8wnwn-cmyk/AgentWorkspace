using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Desktop.Views;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop;

public partial class App : System.Windows.Application
{
    private WorkerHost? _worker;
    private ShellViewModel? _viewModel;
    private Mutex? _instance;
    private bool _ownsMutex;
    private string _dataRoot = "";
    private bool _capture;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Controls.WorkspaceScrolling.Register();
        _dataRoot = Path.GetFullPath(Argument(e.Args, "--data") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentWorkspace"));
        _capture = Argument(e.Args, "--screenshot") is not null;
        Directory.CreateDirectory(Path.Combine(_dataRoot, "logs"));
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_dataRoot.ToUpperInvariant())))[..24];
        _instance = new Mutex(true, "Local\\AgentWorkspace.Desktop." + identity, out _ownsMutex);
        if (!_ownsMutex) { MessageBox.Show("该工作区已经打开，请使用已运行的窗口。", "Agent Workspace"); Shutdown(); return; }
        DispatcherUnhandledException += (_, error) =>
        {
            LogError(error.Exception);
            if (_viewModel is not null) _viewModel.Notice = "界面操作遇到异常，详细信息已记录。已保存的数据不受影响。";
            error.Handled = true;
        };
        if (_capture)
        {
            PresentationTraceSources.DataBindingSource.Listeners.Add(new TextWriterTraceListener(Path.Combine(_dataRoot, "logs/bindings.log")));
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        }
        try
        {
            bool demoRun = e.Args.Contains("--demo-run");
            _worker = new(_dataRoot, demoRun || e.Args.Contains("--demo-workspace"));
            using var start = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await _worker.StartAsync(start.Token);
            var layoutPath = Path.Combine(_dataRoot, "ui-state.json");
            _viewModel = new(_worker.Client!, _dataRoot);
            var defaults = _viewModel.State.Settings;
            ThemeService.Apply(defaults.Theme, accentTone: defaults.AccentTone);
            var window = new ShellWindow(layoutPath) { DataContext = _viewModel };
            window.CloseRequested += CloseServicesAsync;
            MainWindow = window;
            window.Show();
            await _viewModel.InitializeAsync();
            _ = _viewModel.ExternalAgents.InitializeAsync();
            ThemeService.Apply(Argument(e.Args, "--theme") ?? _viewModel.State.Settings.Theme,
                accentTone: Argument(e.Args, "--accent") ?? _viewModel.State.Settings.AccentTone, transparency: _viewModel.State.Settings.GlassTransparency);
            ThemeService.ApplyIconPack(_viewModel.State.Settings.IconPack);
            ThemeService.ApplyFont(Argument(e.Args, "--font") ?? _viewModel.State.Settings.FontFamily, animate: false);
            if (demoRun)
            {
                if (_viewModel.Groups.Count == 0)
                {
                    await _viewModel.CallAsync<bool>("groups.save", new Contracts.GroupRequest(
                        "新的群聊", [], null, true, 0,
                        [
                            new Domain.DialogueSeat { Name = "规划", Engine = "demo", ModelSource = "demo", Model = "demo", Stage = Domain.DialogueStage.Plan },
                            new Domain.DialogueSeat { Name = "执行", Engine = "demo", ModelSource = "demo", Model = "demo", Stage = Domain.DialogueStage.Execute },
                            new Domain.DialogueSeat { Name = "审查", Engine = "demo", ModelSource = "demo", Model = "demo", Stage = Domain.DialogueStage.Review }
                        ],
                        "", Domain.DialogueSource.Application, null, new Contracts.CoordinatorConfig("demo", "demo", 6)));
                    await _viewModel.RefreshAsync();
                }
                if (_viewModel.Groups.FirstOrDefault() is { } demoGroup)
                {
                    _viewModel.OpenGroupCommand.Execute(demoGroup);
                    await _viewModel.RefreshAsync();
                    _viewModel.Draft = "请整理多 Agent 协作软件的实施步骤，并检查暂停、去重与结束条件。";
                    _viewModel.SendMode = Domain.InputMode.NewTask;
                    await _viewModel.SendCommand.ExecuteAsync(null);
                    var timer = Stopwatch.StartNew();
                    while (timer.Elapsed < TimeSpan.FromSeconds(30) && _viewModel.ActiveRun?.Status is not (Domain.RunStatus.Completed or Domain.RunStatus.Failed or Domain.RunStatus.Interrupted))
                    { await Task.Delay(160); }
                    await _viewModel.RefreshAsync();
                }
            }
            if (Argument(e.Args, "--page") is { } page) _viewModel.NavigateCommand.Execute(page);
            if (Argument(e.Args, "--theme") is { } cliTheme) _viewModel.SettingsPage.Theme = cliTheme;
            if (Argument(e.Args, "--accent") is { } cliAccent) _viewModel.SettingsPage.AccentTone = cliAccent;
            ThemeService.Apply(Argument(e.Args, "--theme") ?? _viewModel.State.Settings.Theme,
                accentTone: Argument(e.Args, "--accent") ?? _viewModel.State.Settings.AccentTone, transparency: _viewModel.State.Settings.GlassTransparency);
            if (Argument(e.Args, "--screenshot") is { } output)
            {
                var waitCat = Stopwatch.StartNew();
                while (waitCat.Elapsed.TotalSeconds < 12 && _viewModel.ExternalAgents.Status.Catalog is null)
                    await Task.Delay(200);
                await Task.Delay(500);
                Window targetWindow = window;
                GroupEditorPanel? editorWindow = null;
                if (Argument(e.Args, "--capture-editor") is { } editorMode)
                {
                    _viewModel.NewGroupCommand.Execute(null);
                    await Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
                    editorWindow = FindVisual<GroupEditorPanel>(window) ?? throw new InvalidOperationException("创建页未加载。");
                    editorWindow.SelectExternalForCapture(editorMode, Environment.CurrentDirectory);
                    await Task.Delay(250);
                }
                if (e.Args.Contains("--capture-members"))
                {
                    FindVisual<ChatView>(window)?.OpenMembersAndAuraForCapture(e.Args.Contains("--capture-aura"));
                    await Task.Delay(300);
                }
                if (int.TryParse(Argument(e.Args, "--capture-message-index"), out var messageIndex)) FindVisual<ChatView>(window)?.ScrollToMessage(messageIndex);
                await Dispatcher.InvokeAsync(() => targetWindow.UpdateLayout(), DispatcherPriority.ApplicationIdle);
                SaveScreenshot(targetWindow, Path.GetFullPath(output));
                editorWindow?.Close();
                window.AllowClose = true;
                await CloseServicesAsync();
                window.Close();
            }
        }
        catch (Exception ex)
        {
            LogError(ex);
            if (!_capture) MessageBox.Show("无法启动本机工作区。请检查安装文件和数据权限。\n\n日志目录：" + Path.Combine(_dataRoot, "logs"), "Agent Workspace", MessageBoxButton.OK, MessageBoxImage.Error);
            await CloseServicesAsync();
            Shutdown(1);
        }
    }
    private async Task CloseServicesAsync()
    {
        _viewModel?.Dispose(); _viewModel = null;
        if (_worker is not null) { await _worker.DisposeAsync(); _worker = null; }
        if (_instance is not null)
        {
            if (_ownsMutex) { try { _instance.ReleaseMutex(); } catch (ApplicationException) { } _ownsMutex = false; }
            _instance.Dispose();
            _instance = null;
        }
    }
    private void LogError(Exception ex)
    {
        try { File.AppendAllText(Path.Combine(_dataRoot, "logs/desktop-errors.log"), DateTimeOffset.Now.ToString("O") + " " + ex + Environment.NewLine); }
        catch (IOException) { }
    }
    private static string? Argument(string[] args, string name)
    { var index = Array.IndexOf(args, name); return index >= 0 && index + 1 < args.Length ? args[index + 1] : null; }
    private static void SaveScreenshot(Window window, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path); encoder.Save(file);
    }
    internal static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(parent, i)) is { } result) return result;
        return null;
    }
    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsMutex) _instance?.ReleaseMutex(); _instance?.Dispose();
        base.OnExit(e);
    }
}
