using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private void OnFieldsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var fields = (UniformGrid)sender;
        double width = e.NewSize.Width + fields.Margin.Left + fields.Margin.Right;
        fields.Columns = width < 600 ? 1 : 2;
    }

    private void EndPalettePreview(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsPageViewModel { PreviewRunning: not null } settings)
            settings.ResetPreview();
    }
}
