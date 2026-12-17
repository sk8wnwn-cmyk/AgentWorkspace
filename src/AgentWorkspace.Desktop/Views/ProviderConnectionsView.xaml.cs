using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using AgentWorkspace.Desktop.ViewModels;
namespace AgentWorkspace.Desktop.Views;
public partial class ProviderConnectionsView : UserControl
{
    private ProvidersPageViewModel? _vm;
    public ProviderConnectionsView()
    {
        InitializeComponent(); Loaded += (_, _) => { _vm = DataContext as ProvidersPageViewModel; if (_vm is not null) _vm.PropertyChanged += VmChanged; };
        Unloaded += (_, _) => { if (_vm is not null) _vm.PropertyChanged -= VmChanged; _vm = null; ApiKeyBox.Clear(); };
        SizeChanged += (_, _) => ProviderListColumn.Width = new(ActualWidth < 680 ? 150 : 210);
    }
    private void Password_Changed(object sender, RoutedEventArgs e) { if (_vm is not null) _vm.ApiKey = ApiKeyBox.Password; }
    private void VmChanged(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(ProvidersPageViewModel.ApiKey) && string.IsNullOrEmpty(_vm?.ApiKey) && ApiKeyBox.Password.Length > 0) ApiKeyBox.Clear(); }
}
