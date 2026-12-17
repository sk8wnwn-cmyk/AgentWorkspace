using System.Windows;
using System.Windows.Controls;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Views;

public partial class ActivityRail : UserControl
{
    public event Action<Button, ActivityPoint>? PointClicked;
    public event Action<Button>? AllClicked;
    public ActivityRail() => InitializeComponent();
    private void OpenAll(object sender, RoutedEventArgs e) => AllClicked?.Invoke(AllOperations);
    internal Button AllButton => AllOperations;
    private void OpenPoint(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ActivityPoint point } button)
            PointClicked?.Invoke(button, point);
    }
}
