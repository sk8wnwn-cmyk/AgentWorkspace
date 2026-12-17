using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgentWorkspace.Desktop.Effects;
using AgentWorkspace.Domain;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Views;

public partial class WorkspaceBackdrop : UserControl
{
    private ShellViewModel? _shell;
    private Window? _host;
    private AnimationClock? _ambientLight;
    private bool _paused;
    private bool _running;

    public WorkspaceBackdrop()
    {
        InitializeComponent();
        AuraSurface.SizeChanged += (_, _) => ClearLenses();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => SyncAmbientLight();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _shell = DataContext as ShellViewModel;
        if (_shell is not null)
        {
            _shell.PropertyChanged += OnShellPropertyChanged;
            _shell.SettingsPage.PaletteChanged += SyncAmbientLight;
        }
        _host = Window.GetWindow(this);
        if (_host is not null)
        {
            _host.Activated += OnWindowChanged;
            _host.Deactivated += OnWindowChanged;
            _host.StateChanged += OnWindowChanged;
        }
        SystemParameters.StaticPropertyChanged += OnSystemMotionChanged;
        RenderCapability.TierChanged += OnRenderingTierChanged;
        SyncAmbientLight();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ResetAmbientLight();
        if (_shell is not null)
        {
            _shell.PropertyChanged -= OnShellPropertyChanged;
            _shell.SettingsPage.PaletteChanged -= SyncAmbientLight;
            _shell = null;
        }
        if (_host is not null)
        {
            _host.Activated -= OnWindowChanged;
            _host.Deactivated -= OnWindowChanged;
            _host.StateChanged -= OnWindowChanged;
            _host = null;
        }
        SystemParameters.StaticPropertyChanged -= OnSystemMotionChanged;
        RenderCapability.TierChanged -= OnRenderingTierChanged;
        Aura.BeginAnimation(HomeAuroraEffect.HeatProperty, null);
    }

    internal void ClearLenses() =>
        Aura.ArrangeLenses(AuraSurface.RenderSize, Rect.Empty, Rect.Empty, Rect.Empty, Rect.Empty);

    internal void PlaceLenses(HomeView home)
    {
        if (!AuraSurface.IsVisible || AuraSurface.ActualWidth <= 0 || AuraSurface.ActualHeight <= 0) return;
        Rect Bounds(FrameworkElement item) => item.IsVisible && item.IsArrangeValid
            ? new Rect(item.TranslatePoint(new Point(), AuraSurface), item.RenderSize)
            : Rect.Empty;
        Aura.ArrangeLenses(AuraSurface.RenderSize, Bounds(home.HeroArtwork), Bounds(home.CreateGroup),
            Bounds(home.ProvidersShortcut), Bounds(home.AgentsShortcut));
    }

    private void OnWindowChanged(object? sender, EventArgs e) => SyncAmbientLight();

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.State) or nameof(ShellViewModel.Monitor) or
            nameof(ShellViewModel.IsConnected) or nameof(ShellViewModel.CurrentPage))
            SyncAmbientLight();
    }

    private void OnSystemMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))
            SyncAmbientLight();
    }

    private void OnRenderingTierChanged(object? sender, EventArgs e) => SyncAmbientLight();

    private string[] _idle = [], _busy = [];
    private LinearGradientBrush? _idleBrush, _busyBrush;

    private void UpdatePalette(bool running, string[] values, ref string[] previous, ref LinearGradientBrush? brush)
    {
        if (previous.AsSpan().SequenceEqual(values)) return;
        if (!AuroraPalette.IsValid(values))
            values = running ? AuroraPalette.DefaultRunning() : AuroraPalette.DefaultIdle();
        previous = [.. values];
        var colors = values.Select(value => (Color)ColorConverter.ConvertFromString(value)).ToArray();
        Aura.SetPalette(running, colors);
        var gradient = new LinearGradientBrush { StartPoint = new Point(0, 1), EndPoint = new Point(1, 0) };
        for (int i = 0; i < colors.Length; i++)
            gradient.GradientStops.Add(new GradientStop(colors[i], (double)i / Math.Max(1, colors.Length - 1)));
        gradient.Freeze();
        brush = gradient;
    }

    private void SyncAmbientLight()
    {
        if (_shell is null || !IsLoaded) return;
        var preview = _shell.CurrentPage == _shell.SettingsPage ? _shell.SettingsPage : null;
        var settings = _shell.State.Settings;
        UpdatePalette(false, preview?.IdleColors ?? settings.IdleColors, ref _idle, ref _idleBrush);
        UpdatePalette(true, preview?.RunningColors ?? settings.RunningColors, ref _busy, ref _busyBrush);
        bool supported = IsLoaded && !SystemParameters.HighContrast &&
            RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly &&
            RenderCapability.IsPixelShaderVersionSupported(3, 0);
        AuraSurface.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        StaticAura.Visibility = supported || SystemParameters.HighContrast ? Visibility.Collapsed : Visibility.Visible;

        bool reduced = settings.ReduceMotion ||
            !SystemParameters.ClientAreaAnimation;
        bool active = IsVisible && _host is { IsActive: true, WindowState: not WindowState.Minimized };
        bool running = preview?.PreviewRunning ?? _shell.ShowExecutionLight;
        if (!supported) StaticAura.Fill = running ? _busyBrush : _idleBrush;
        bool animate = supported && active && !reduced;
        if (_running != running || !animate)
        {
            double from = Aura.Heat;
            _running = running;
            Aura.Heat = running ? 1 : 0;
            Aura.BeginAnimation(HomeAuroraEffect.HeatProperty, animate
                ? new DoubleAnimation(from, running ? 1 : 0, TimeSpan.FromMilliseconds(running ? 2100 : 2350))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                    FillBehavior = FillBehavior.Stop
                }
                : null);
        }

        if (!supported || reduced)
        {
            ResetAmbientLight();
            return;
        }

        if (active)
        {
            if (_ambientLight is null)
                StartAmbientLight();
            else if (_paused)
            {
                _ambientLight.Controller!.Resume();
                _paused = false;
            }
            var clock = _ambientLight!.Controller!;
            double speed = running ? 1.18 : 1;
            if (clock.SpeedRatio != speed) clock.SpeedRatio = speed;
        }
        else if (_ambientLight is not null && !_paused)
        {
            _ambientLight.Controller!.Pause();
            _paused = true;
        }
    }

    private void StartAmbientLight()
    {
        var animation = new DoubleAnimation(Aura.Phase, Aura.Phase + 1, TimeSpan.FromSeconds(11.6))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _ambientLight = (AnimationClock)animation.CreateClock(true);
        Aura.ApplyAnimationClock(HomeAuroraEffect.PhaseProperty, _ambientLight);
        _paused = false;
    }

    private void ResetAmbientLight()
    {
        if (_ambientLight is null) return;
        _ambientLight.Controller!.Remove();
        Aura.ApplyAnimationClock(HomeAuroraEffect.PhaseProperty, null);
        _ambientLight = null;
        _paused = false;
    }
}
