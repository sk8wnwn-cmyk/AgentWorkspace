using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Controls;

public partial class TrafficSignal : UserControl
{
    public static readonly DependencyProperty SignalProperty = DependencyProperty.Register(
        nameof(Signal), typeof(WorkflowSignal), typeof(TrafficSignal), new PropertyMetadata(WorkflowSignal.Idle, Refresh));
    public static readonly DependencyProperty ReduceMotionProperty = DependencyProperty.Register(
        nameof(ReduceMotion), typeof(bool), typeof(TrafficSignal), new PropertyMetadata(false, Refresh));
    public WorkflowSignal Signal { get => (WorkflowSignal)GetValue(SignalProperty); set => SetValue(SignalProperty, value); }
    public bool ReduceMotion { get => (bool)GetValue(ReduceMotionProperty); set => SetValue(ReduceMotionProperty, value); }

    private sealed record LampUnit(Ellipse Lamp, ScaleTransform LampScale, Ellipse Halo, ScaleTransform HaloScale);
    private readonly List<LampUnit> _lights = [];

    public TrafficSignal()
    {
        InitializeComponent();
        var palette = new[]
        {
            Color.FromRgb(220, 63, 62),
            Color.FromRgb(225, 133, 8),
            Color.FromRgb(30, 160, 92)
        };
        foreach (var color in palette)
        {
            var cell = new Grid { Width = 18, Height = 18, ClipToBounds = false };
            var haloBrush = new RadialGradientBrush
            {
                GradientOrigin = new Point(0.5, 0.5),
                Center = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(215, color.R, color.G, color.B), 0.2));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(108, color.R, color.G, color.B), 0.65));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0));

            var haloScale = new ScaleTransform(1, 1);
            var halo = new Ellipse
            {
                Width = 16, Height = 16,
                Fill = haloBrush,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = haloScale,
                Opacity = 0,
                IsHitTestVisible = false
            };

            var lampScale = new ScaleTransform(1, 1);
            var lamp = new Ellipse
            {
                Width = 9, Height = 9,
                Fill = new SolidColorBrush(color),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = lampScale
            };

            cell.Children.Add(halo);
            cell.Children.Add(lamp);
            Lights.Children.Add(cell);
            _lights.Add(new LampUnit(lamp, lampScale, halo, haloScale));
        }

        IsVisibleChanged += (_, _) => UpdateLights(animateTransition: false);
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += SystemMotionChanged;
            UpdateLights(animateTransition: false);
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemMotionChanged;
            UpdateLights(animateTransition: false, allowMotion: false);
        };
    }

    private void SystemMotionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) UpdateLights(animateTransition: false);
    }

    private static void Refresh(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((TrafficSignal)d).UpdateLights(animateTransition: true);

    private void UpdateLights(bool animateTransition, bool allowMotion = true)
    {
        bool motion = allowMotion && IsLoaded && IsVisible && !ReduceMotion && SystemParameters.ClientAreaAnimation;
        int activeIndex = Signal switch { WorkflowSignal.Complete => 2, WorkflowSignal.Running or WorkflowSignal.Waiting => 1, _ => 0 };

        for (int i = 0; i < _lights.Count; i++)
        {
            var unit = _lights[i];
            var previousOpacity = unit.Lamp.Opacity;
            unit.Lamp.BeginAnimation(OpacityProperty, null);
            unit.LampScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            unit.LampScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            unit.Halo.BeginAnimation(OpacityProperty, null);
            unit.HaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            unit.HaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            bool active = i == activeIndex;
            unit.Lamp.Opacity = active ? 1 : 0.19;
            unit.Halo.Opacity = active ? 0.38 : 0;
            unit.LampScale.ScaleX = unit.LampScale.ScaleY = 1;
            unit.HaloScale.ScaleX = unit.HaloScale.ScaleY = 1;

            if (motion && active && Signal == WorkflowSignal.Running)
            {
                var lampScaleAnim = Breathe(1, 1.14);
                var haloExpand = Breathe(1, 1.45);
                var haloFade = Breathe(0.38, 0.9);
                unit.LampScale.BeginAnimation(ScaleTransform.ScaleXProperty, lampScaleAnim);
                unit.LampScale.BeginAnimation(ScaleTransform.ScaleYProperty, lampScaleAnim);
                unit.HaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, haloExpand);
                unit.HaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, haloExpand);
                unit.Halo.BeginAnimation(OpacityProperty, haloFade);

                static DoubleAnimation Breathe(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(1100))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
            }
            else if (motion && animateTransition && previousOpacity != unit.Lamp.Opacity)
            {
                unit.Lamp.BeginAnimation(OpacityProperty, new DoubleAnimation(previousOpacity, unit.Lamp.Opacity, TimeSpan.FromMilliseconds(180))
                { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
        }
    }
}
