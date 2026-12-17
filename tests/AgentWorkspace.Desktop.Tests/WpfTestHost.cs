using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;

namespace AgentWorkspace.Desktop.Tests;

// WPF application resources belong to the dispatcher's thread, including
// dynamic material brushes. Use one UI thread across all desktop fixtures.
internal static class WpfTestHost
{
    private static readonly Lazy<(Dispatcher Dispatcher, System.Windows.Application App)> SharedWpf = new(() =>
    {
        var ready = new TaskCompletionSource<(Dispatcher, System.Windows.Application)>();
        var sta = new Thread(() =>
        {
            var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (var style in new[] { "Tokens.xaml", "Icons.xaml", "ModelGlyphs.xaml", "IconPacks/Lucide.xaml", "Controls.xaml", "Scrolling.xaml" })
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/AgentWorkspace;component/Styles/{style}") });
            ready.SetResult((Dispatcher.CurrentDispatcher, app));
            Dispatcher.Run();
        }) { IsBackground = true, Name = "DesktopTests-SharedWpfSta" };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        return ready.Task.GetAwaiter().GetResult();
    });

    internal static void RunOnWpfSta(Action<System.Windows.Application> action)
    {
        var (dispatcher, app) = SharedWpf.Value;
        ExceptionDispatchInfo? failure = null;
        dispatcher.Invoke(() =>
        {
            try { action(app); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        failure?.Throw();
    }
}
