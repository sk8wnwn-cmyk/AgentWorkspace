using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Controls;

internal static class WorkspaceScrolling
{
    private static readonly PixelWheel Wheel = new();
    private static ScrollViewer? _active;

    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnWheel));
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler((_, _) => Stop()));
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewKeyDownEvent,
            new KeyEventHandler((_, _) => Stop()));
        EventManager.RegisterClassHandler(typeof(ScrollViewer), FrameworkElement.UnloadedEvent,
            new RoutedEventHandler((sender, _) => { if (sender == _active) Stop(); }));
    }

    public static void Stop()
    {
        Wheel.Stop();
        _active = null;
    }

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Delta == 0) return;
        // Tunnelling reaches outer viewers first. Pick the nearest viewport that can move.
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = Parent(node))
        {
            if (node is not ScrollViewer view || view.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) continue;
            if (e.Delta > 0 ? view.VerticalOffset <= 0 : view.VerticalOffset >= view.ScrollableHeight) continue;
            bool reduce = (Application.Current.MainWindow?.DataContext as ShellViewModel)?.State.Settings.ReduceMotion == true;
            _active = view;
            e.Handled = Wheel.Move(view, e, SystemParameters.ClientAreaAnimation && !reduce);
            return;
        }
    }

    private static DependencyObject? Parent(DependencyObject node) => node switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(node),
        FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
        _ => LogicalTreeHelper.GetParent(node)
    };
}
