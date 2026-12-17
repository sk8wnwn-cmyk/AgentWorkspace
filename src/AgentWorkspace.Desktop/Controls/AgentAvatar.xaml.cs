using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Controls;

public partial class AgentAvatar : UserControl
{
    public static readonly DependencyProperty IdentityProperty = DependencyProperty.Register(nameof(Identity),
        typeof(AgentIdentity), typeof(AgentAvatar), new PropertyMetadata(null, (source, change) =>
            ((AgentAvatar)source).UpdateIcon((AgentIdentity?)change.NewValue)));

    public AgentIdentity? Identity { get => (AgentIdentity?)GetValue(IdentityProperty); set => SetValue(IdentityProperty, value); }

    public AgentAvatar()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            var radius = 0.24 * Math.Min(ActualWidth, ActualHeight);
            Tile.CornerRadius = new CornerRadius(radius);
            Tile.Clip = new System.Windows.Media.RectangleGeometry(new Rect(RenderSize), radius, radius);
        };
    }

    private void UpdateIcon(AgentIdentity? identity)
    {
        var brand = identity?.Brand ?? AgentBrand.Initial;
        BrandImage.Source = InstalledAgentIcons.Get(brand);
        var monochrome = brand == AgentBrand.Codex && BrandImage.Source is not null;
        Tile.Background = monochrome ? Brushes.White : null;
        BrandImage.Margin = new Thickness(monochrome ? double.IsNaN(Width) ? 2 : Math.Max(1, Width / 10) : 0);
        if (BrandImage.Source is null)
            Tile.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Identity.Color") { Source = this });
        var builtIn = brand == AgentBrand.BuiltIn;
        BuiltInIcon.Visibility = builtIn ? Visibility.Visible : Visibility.Collapsed;
        InitialMark.Visibility = BrandImage.Source is null && !builtIn ? Visibility.Visible : Visibility.Collapsed;
        InitialText.Text = brand switch { AgentBrand.Codex => "Cx", AgentBrand.DeepSeekHarness => "DS", AgentBrand.Claude => "Cl", AgentBrand.OpenCode => "OC", _ => identity?.Initial ?? "" };
    }
}
