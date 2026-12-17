using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace AgentWorkspace.Desktop.Effects;

public sealed class HomeAuroraEffect : ShaderEffect
{
    private static readonly PixelShader AuroraShader = LoadShader();

    public static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        nameof(Phase), typeof(double), typeof(HomeAuroraEffect),
        new UIPropertyMetadata(0.14, PixelShaderConstantCallback(0)));

    private static readonly DependencyProperty[] IdleStops = Stops("Idle", 1, 2, 3, 4, 12);
    private static readonly DependencyProperty[] RunningStops = Stops("Running", 13, 14, 15, 16, 17);

    private static DependencyProperty[] Stops(string prefix, params int[] registers) =>
        registers.Select((register, index) => DependencyProperty.Register(prefix + index, typeof(Color),
            typeof(HomeAuroraEffect), new UIPropertyMetadata(Colors.Black, PixelShaderConstantCallback(register)))).ToArray();

    internal void SetPalette(bool running, Color[] colors)
    {
        // Reuse the same five folds even with a single hue. The shader only
        // interpolates colors, and never needs a variable-length GPU loop.
        var stops = running ? RunningStops : IdleStops;
        for (int i = 0; i < stops.Length; i++)
        {
            var color = colors[i % colors.Length];
            if ((Color)GetValue(stops[i]) != color) SetValue(stops[i], color);
        }
    }

    public static readonly DependencyProperty RimStrengthProperty = DependencyProperty.Register(
        nameof(RimStrength), typeof(double), typeof(HomeAuroraEffect),
        new UIPropertyMetadata(0.8, PixelShaderConstantCallback(10)));

    public static readonly DependencyProperty HeatProperty = DependencyProperty.Register(
        nameof(Heat), typeof(double), typeof(HomeAuroraEffect),
        new UIPropertyMetadata(0d, PixelShaderConstantCallback(11)));

    public double Heat
    {
        get => (double)GetValue(HeatProperty);
        set => SetValue(HeatProperty, value);
    }

    public double RimStrength
    {
        get => (double)GetValue(RimStrengthProperty);
        set => SetValue(RimStrengthProperty, value);
    }

    private static readonly DependencyProperty ViewportProperty = DependencyProperty.Register(
        "Viewport", typeof(Point), typeof(HomeAuroraEffect), new UIPropertyMetadata(new Point(1, 1), PixelShaderConstantCallback(5)));

    private static readonly DependencyProperty LogoProperty = Lens("Logo", 6);
    private static readonly DependencyProperty CreateProperty = Lens("Create", 7);
    private static readonly DependencyProperty ProvidersProperty = Lens("Providers", 8);
    private static readonly DependencyProperty AgentsProperty = Lens("Agents", 9);

    private static DependencyProperty Lens(string name, int register) =>
        DependencyProperty.Register(name, typeof(Point4D), typeof(HomeAuroraEffect),
            new UIPropertyMetadata(new Point4D(-1000, -1000, 1, 1), PixelShaderConstantCallback(register)));

    // Use layout units throughout, so the same kernel works at any display scale.
    internal void ArrangeLenses(Size size, Rect logo, Rect create, Rect providers, Rect agents)
    {
        var viewport = new Point(size.Width, size.Height);
        if ((Point)GetValue(ViewportProperty) != viewport) SetValue(ViewportProperty, viewport);
        Place(LogoProperty, logo);
        Place(CreateProperty, create);
        Place(ProvidersProperty, providers);
        Place(AgentsProperty, agents);
    }

    private void Place(DependencyProperty property, Rect rect)
    {
        var bounds = rect.IsEmpty ? new Point4D(-1000, -1000, 1, 1) :
            new Point4D(rect.X + rect.Width / 2, rect.Y + rect.Height / 2, rect.Width / 2, rect.Height / 2);
        if ((Point4D)GetValue(property) != bounds) SetValue(property, bounds);
    }

    public HomeAuroraEffect()
    {
        PixelShader = AuroraShader;
        UpdateShaderValue(PhaseProperty);
        UpdateShaderValue(HeatProperty);
        foreach (var stop in IdleStops) UpdateShaderValue(stop);
        foreach (var stop in RunningStops) UpdateShaderValue(stop);
        UpdateShaderValue(RimStrengthProperty);
        UpdateShaderValue(ViewportProperty);
        UpdateShaderValue(LogoProperty);
        UpdateShaderValue(CreateProperty);
        UpdateShaderValue(ProvidersProperty);
        UpdateShaderValue(AgentsProperty);
    }

    public double Phase
    {
        get => (double)GetValue(PhaseProperty);
        set => SetValue(PhaseProperty, value);
    }

    private static PixelShader LoadShader()
    {
        var shader = new PixelShader
        {
            UriSource = new Uri("pack://application:,,,/AgentWorkspace;component/Effects/HomeAurora.ps"),
            ShaderRenderMode = ShaderRenderMode.HardwareOnly
        };
        shader.Freeze();
        return shader;
    }
}
