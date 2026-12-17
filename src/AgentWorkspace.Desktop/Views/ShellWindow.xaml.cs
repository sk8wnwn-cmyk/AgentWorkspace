using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgentWorkspace.Desktop.Controls;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Views;
public partial class ShellWindow : Window
{
    private const double CompactSidebarWidth = 64;
    private const double ExpandedSidebarWidth = 224;
    public static readonly RoutedUICommand ToggleSidebarCommand = new("切换侧栏", nameof(ToggleSidebarCommand), typeof(ShellWindow));
    public static readonly RoutedUICommand TogglePinCommand = new("置顶窗口", nameof(TogglePinCommand), typeof(ShellWindow));
    public static readonly DependencyProperty IsSidebarCompactProperty = DependencyProperty.Register(nameof(IsSidebarCompact), typeof(bool), typeof(ShellWindow), new PropertyMetadata(false));
    public bool IsSidebarCompact { get => (bool)GetValue(IsSidebarCompactProperty); private set => SetValue(IsSidebarCompactProperty, value); }
    public static readonly DependencyProperty SidebarLabelsOpacityProperty = DependencyProperty.Register(
        nameof(SidebarLabelsOpacity), typeof(double), typeof(ShellWindow), new PropertyMetadata(1d));
    public double SidebarLabelsOpacity => (double)GetValue(SidebarLabelsOpacityProperty);
    public static readonly DependencyProperty IsNativeResizingProperty = DependencyProperty.Register(nameof(IsNativeResizing), typeof(bool), typeof(ShellWindow));
    public bool IsNativeResizing { get => (bool)GetValue(IsNativeResizingProperty); private set => SetValue(IsNativeResizingProperty, value); }
    private readonly string? _layoutPath;
    private bool _sidebarCollapsed;
    private bool _forceExpanded;
    public bool AllowClose { get; set; }
    public event Func<Task>? CloseRequested;
    public ShellWindow(string? layoutPath = null)
    {
        _layoutPath = layoutPath;
        InitializeComponent();
        var saved = WindowLayoutStore.Load(layoutPath);
        _sidebarCollapsed = saved.SidebarCollapsed;
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(680, Math.Max(480, area.Width - 24));
        MinHeight = Math.Min(480, Math.Max(360, area.Height - 24));
        Width = Math.Clamp(double.IsFinite(saved.Width) ? saved.Width : 1280, MinWidth, Math.Max(MinWidth, area.Width - 24));
        Height = Math.Clamp(double.IsFinite(saved.Height) ? saved.Height : 820, MinHeight, Math.Max(MinHeight, area.Height - 24));
        Left = area.Left + (area.Width - Width) / 2; Top = area.Top + (area.Height - Height) / 2;
        NativeWindowSizing.Attach(this, resizing => IsNativeResizing = resizing);
        SizeChanged += (_, _) => UpdateLayoutState();
        StateChanged += (_, _) => UpdateLayoutState();
        Loaded += (_, _) => { if (saved.Maximized) WindowState = WindowState.Maximized; UpdateLayoutState(); };
        Closing += OnClosing;
    }
    private void ToggleSidebar_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        _sidebarCollapsed = SidebarLane.Width.Value != CompactSidebarWidth;
        _forceExpanded = !_sidebarCollapsed;
        UpdateLayoutState(animate: Equals(e.Parameter, "animate")); SaveLayout();
    }
    private void UpdateLayoutState(bool animate = false)
    {
        bool compact = _sidebarCollapsed || (!_forceExpanded && ActualWidth < 980);
        var width = compact ? CompactSidebarWidth : ExpandedSidebarWidth;
        if (SidebarLane.Width.Value != width) PresentSidebar(width, animate);
        WindowFrame.CornerRadius = WindowState == WindowState.Maximized ? new CornerRadius(0) : (CornerRadius)FindResource("WindowRadius");
        MaximizeIcon.Data = (Geometry)FindResource(WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize");
        WindowResizeGrip.Visibility = WindowState == WindowState.Normal ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PresentSidebar(double width, bool animate)
    {
        var chat = App.FindVisual<ChatView>(WorkspacePage);
        bool slide = animate && Sidebar.ActualHeight > 1 && !IsNativeResizing && SystemParameters.ClientAreaAnimation &&
            DataContext is ShellViewModel vm && !vm.State.Settings.ReduceMotion;
        var from = Sidebar.Width;
        double fromOpacity = SidebarLabelsOpacity;
        bool compact = width == CompactSidebarWidth;
        double targetOpacity = compact ? 0 : 1;
        chat?.PrepareMessageWidthChange(SidebarLane.Width.Value - width);
        var offset = PageOffset.X + SidebarLane.Width.Value - width;
        SidebarLane.Width = new GridLength(width);
        PageOffset.BeginAnimation(TranslateTransform.XProperty, slide ? DrawerMotion.Slide(offset, 0) : null);
        // Keep the page at its final layout throughout the slide. Only the rail
        // within its fixed slot changes width. No final clip or label swap.
        IsSidebarCompact = compact;
        Sidebar.Width = width;
        Sidebar.BeginAnimation(WidthProperty, slide ? DrawerMotion.Slide(from, width) : null);
        SetValue(SidebarLabelsOpacityProperty, targetOpacity);
        BeginAnimation(SidebarLabelsOpacityProperty, slide ? DrawerMotion.FadeSidebarLabels(fromOpacity, compact) : null);
    }

    private void SaveLayout()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(0, 0, ActualWidth, ActualHeight) : RestoreBounds;
        WindowLayoutStore.TrySave(_layoutPath, new(bounds.Width, bounds.Height, _sidebarCollapsed, WindowState == WindowState.Maximized));
    }
    private void Group_Activate(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.ListBox list && e.OriginalSource is DependencyObject source &&
            System.Windows.Controls.ItemsControl.ContainerFromElement(list, source) is System.Windows.Controls.ListBoxItem { DataContext: AgentWorkspace.Domain.ChatGroup group } &&
            DataContext is ShellViewModel vm) vm.OpenGroupCommand.Execute(group);
    }
    private void Group_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is System.Windows.Controls.ListBox { SelectedItem: AgentWorkspace.Domain.ChatGroup group } &&
            DataContext is ShellViewModel vm) vm.OpenGroupCommand.Execute(group);
    }
    private void TogglePin_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        Topmost = !Topmost;
        PinButton.SetResourceReference(BackgroundProperty, Topmost ? "Selected" : DependencyProperty.UnsetValue);
        if (!Topmost) PinButton.Background = Brushes.Transparent;
        PinIcon.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, Topmost ? "Accent" : "SecondaryText");
        PinButton.ToolTip = Topmost ? "取消窗口置顶 (Ctrl+Shift+T)" : "置顶窗口 (Ctrl+Shift+T)";
    }
    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Maximize_Click(object sender, RoutedEventArgs e) { if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this); }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        if (_confirmation is not null || !IsEnabled) return;
        if (DataContext is ShellViewModel vm &&
            (vm.CanStop || vm.State.Runs.Any(r => r.Status is AgentWorkspace.Domain.RunStatus.Running or AgentWorkspace.Domain.RunStatus.Pausing or AgentWorkspace.Domain.RunStatus.Stopping)) &&
            !await AskAsync("关闭软件会结束后台连接并中断当前任务。已保存消息与产物会保留。继续关闭？", "仍有任务进行中", "继续关闭")) return;
        if (DataContext is ShellViewModel editor && editor.AgentsPage.HasDrafts &&
            !await AskAsync("还有未保存的成员配置。放弃草稿并关闭窗口？", "未保存的配置", "放弃并关闭")) return;
        if ((CurrentPanel is GroupEditorPanel || _creationEditor is not null) && !await AskAsync("关闭后未保存的群聊设置会丢失。", "放弃群聊设置？", "放弃并关闭")) return;
        CurrentPanel?.Close();
        SaveLayout();
        IsEnabled = false;
        if (CloseRequested is not null) await CloseRequested();
        AllowClose = true; Close();
    }
}
