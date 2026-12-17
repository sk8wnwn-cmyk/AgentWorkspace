using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentWorkspace.Desktop.Views;

public partial class GroupFilesDrawer : UserControl
{
    public static readonly DependencyProperty ShellProperty = DependencyProperty.Register(nameof(Shell), typeof(ShellViewModel), typeof(GroupFilesDrawer), new PropertyMetadata(null, ContextChanged));
    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(nameof(Group), typeof(ChatGroup), typeof(GroupFilesDrawer), new PropertyMetadata(null, ContextChanged));
    public static readonly DependencyProperty ReceiptProperty = DependencyProperty.Register(nameof(Receipt), typeof(StorageLocation[]), typeof(GroupFilesDrawer), new PropertyMetadata(null, ContextChanged));

    private StorageLocation[] _known = [];
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);
    private int _loadVersion;
    private bool _deleting;

    public ShellViewModel? Shell { get => (ShellViewModel?)GetValue(ShellProperty); set => SetValue(ShellProperty, value); }
    public ChatGroup? Group { get => (ChatGroup?)GetValue(GroupProperty); set => SetValue(GroupProperty, value); }
    public StorageLocation[]? Receipt { get => (StorageLocation[]?)GetValue(ReceiptProperty); set => SetValue(ReceiptProperty, value); }

    public GroupFilesDrawer()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible) await RefreshAsync();
            else _loadVersion++;
        };
    }

    private static async void ContextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var drawer = (GroupFilesDrawer)sender;
        drawer._known = [];
        drawer._removed.Clear();
        if (drawer.IsVisible) await drawer.RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        var version = ++_loadVersion;
        if (Receipt is { } receipt)
        {
            Render(receipt.Select(x => x with { CanDelete = false }).ToArray());
            SetStatus(null);
        }
        else if (Shell is { } shell && Group is { } group)
        {
            SetStatus("正在读取群文件…");
            try
            {
                var current = await shell.ReadGroupFilesAsync(group.Id);
                if (version != _loadVersion) return;
                _known = current.Concat(_known.Select(x => x with { CanDelete = false }))
                    .DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray();
                Render(_known);
                SetStatus(current.Length == 0 ? "没有可查看的群文件。" : null);
            }
            catch (Exception e)
            {
                if (version == _loadVersion) SetStatus(ShellViewModel.UserError(e));
            }
        }
    }

    private void Render(StorageLocation[] locations) => Entries.ItemsSource = locations.Select(x => new Row(x, _removed.Contains(x.Path))).ToArray();

    private void SetStatus(string? value)
    {
        Status.Text = value ?? "";
        Status.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Row { OpenFolder: { } folder } }) return;
        try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { SetStatus("无法打开所在文件夹。请检查路径或访问权限。"); }
    }

    private void AskDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Row { CanDelete: true } row }) return;
        foreach (var item in Entries.Items.OfType<Row>()) item.Confirming = ReferenceEquals(item, row);
        SetStatus(null);
    }

    private void CancelDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Row row }) row.Confirming = false;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_deleting || sender is not Button { DataContext: Row { CanDelete: true } row } ||
            Shell is not { IsBusy: false } shell || Group is not { IsTrashed: true } group) return;
        _deleting = true;
        Entries.IsEnabled = false;
        try
        {
            if (await shell.RemoveGroupFileAsync(group.Id, row.Location.Path))
            {
                _removed.Add(row.Location.Path);
                await RefreshAsync();
            }
            else SetStatus(shell.Notice);
        }
        finally { _deleting = false; Entries.IsEnabled = true; }
    }

    private sealed class Row(StorageLocation location, bool removed) : ObservableObject
    {
        private bool _confirming;
        public StorageLocation Location { get; } = location;
        public bool Present { get; } = location.IsFile ? File.Exists(location.Path) : Directory.Exists(location.Path);
        public string? OpenFolder => !Location.IsFile && Present ? Location.Path :
            Path.GetDirectoryName(Location.Path) is { } parent && Directory.Exists(parent) ? parent : null;
        public bool CanOpen => OpenFolder is not null;
        public bool CanDelete => Location.CanDelete && Present && !removed;
        public string? Detail => removed ? "已删除" : !Present && Location.Path.Length > 0 ? "路径不可用" : Location.Detail;
        public bool HasDetail => Detail is not null;
        public string Confirmation => Location.IsFile ? "永久删除此文件？" : "永久删除此目录及其全部内容？";
        public bool Confirming { get => _confirming; set => SetProperty(ref _confirming, value); }
    }
}
