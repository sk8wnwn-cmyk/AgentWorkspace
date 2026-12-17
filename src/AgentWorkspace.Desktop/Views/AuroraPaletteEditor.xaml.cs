using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class AuroraPaletteEditor : UserControl
{
    private SettingsPageViewModel? _settings;
    private bool _running, _updating;
    private int _index;
    private double _saturation, _value;
    private Ellipse? _selected;
    private string[] Palette(bool running) => running ? _settings!.RunningColors : _settings!.IdleColors;
    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static string Format(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    public AuroraPaletteEditor() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsPageViewModel settings) return;
        _settings = settings;
        settings.PaletteReset += RefreshRows;
        RefreshRows();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_settings is null) return;
        _settings.PaletteReset -= RefreshRows;
        _settings = null;
    }

    private void RefreshRows()
    {
        if (_settings is null) return;
        Picker.Visibility = _settings.PreviewRunning.HasValue ? Visibility.Visible : Visibility.Collapsed;
        _selected = null;
        BuildRow(IdleRow, false);
        BuildRow(RunningRow, true);
    }

    private void BuildRow(WrapPanel row, bool running)
    {
        row.Children.Clear();
        var colors = Palette(running);
        string label = running ? "运行色" : "待机色";
        for (int i = 0; i < colors.Length; i++)
        {
            int index = i;
            var dot = new Ellipse { Width = 22, Height = 22, Fill = new SolidColorBrush(Parse(colors[i])) };
            var button = MakeButton($"{label} {i + 1}", dot);
            if (_settings!.PreviewRunning == running && i == _index)
            {
                _selected = dot;
                button.BorderThickness = new Thickness(1);
                button.SetResourceReference(BorderBrushProperty, "Text");
            }
            button.Click += (_, _) => SelectColor(running, index, Palette(running));
            row.Children.Add(button);
        }
        if (colors.Length >= AuroraPalette.Limit) return;
        var add = MakeButton($"添加{label}", "＋");
        add.Click += (_, _) =>
        {
            var current = Palette(running);
            var defaults = running ? AuroraPalette.DefaultRunning() : AuroraPalette.DefaultIdle();
            string next = defaults.FirstOrDefault(c => !current.Contains(c)) ?? current[^1];
            SelectColor(running, current.Length, [.. current, next]);
        };
        row.Children.Add(add);
    }

    private static Button MakeButton(string label, object content)
    {
        var button = new Button
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Width = 36, Height = 36, MinHeight = 0, MinWidth = 0, Padding = new Thickness(0),
            Margin = new Thickness(0, 2, 6, 2), Content = content, ToolTip = label
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private void SelectColor(bool running, int index, string[] colors)
    {
        _index = index;
        _running = running;
        _settings!.PreviewPalette(running, colors);
        RefreshRows();
        Remove.IsEnabled = colors.Length > 1;
        PreviewTitle.Text = $"预览{(running ? "运行色" : "待机色")} · {index + 1}";
        SetColor(Parse(colors[index]), true);
        Picker.BringIntoView();
        Field.Focus();
    }

    private void Finish(object sender, RoutedEventArgs e)
    {
        _settings!.PreviewPalette(null);
        RefreshRows();
    }

    private void RemoveColor(object sender, RoutedEventArgs e)
    {
        var colors = Palette(_running);
        if (colors.Length <= 1) return;
        SelectColor(_running, Math.Min(_index, colors.Length - 2), colors.Where((_, i) => i != _index).ToArray());
    }

    private void ResetIdle(object sender, RoutedEventArgs e) => SelectColor(false, 0, AuroraPalette.DefaultIdle());
    private void ResetRunning(object sender, RoutedEventArgs e) => SelectColor(true, 0, AuroraPalette.DefaultRunning());

    private void SetColor(Color color, bool updateHex)
    {
        double r = color.R, g = color.G, b = color.B;
        double max = Math.Max(r, Math.Max(g, b)), delta = max - Math.Min(r, Math.Min(g, b));
        _value = max / 255;
        _saturation = max == 0 ? 0 : delta / max;
        _updating = true;
        if (delta > 0)
        {
            double sector = max == r ? (g - b) / delta : max == g ? 2 + (b - r) / delta : 4 + (r - g) / delta;
            Hue.Value = (sector + 6) % 6 * 60;
        }
        _updating = false;
        Paint(color, updateHex);
    }

    private Color ToRgb(double saturation, double value)
    {
        byte Channel(int offset)
        {
            double x = (offset + Hue.Value / 60) % 6;
            return (byte)Math.Round(255 * value * (1 - saturation * Math.Clamp(Math.Min(x, 4 - x), 0, 1)));
        }
        return Color.FromRgb(Channel(5), Channel(3), Channel(1));
    }

    private void Paint(Color color, bool updateHex)
    {
        Field.Background = new SolidColorBrush(ToRgb(1, 1));
        PositionMarker();
        var brush = new SolidColorBrush(color);
        Sample.Background = brush;
        if (_selected is not null) _selected.Fill = brush;
        if (updateHex) WriteHex(Format(color));
    }

    private void Commit(Color color, bool updateHex)
    {
        if (_settings?.PreviewRunning is null) return;
        var colors = (string[])Palette(_running).Clone();
        colors[_index] = Format(color);
        _settings.PreviewPalette(_running, colors);
        if (updateHex) Paint(color, true);
        else SetColor(color, false);
    }

    private void WriteHex(string text)
    {
        _updating = true;
        Hex.Text = text;
        HexHint.Visibility = Visibility.Hidden;
        _updating = false;
    }

    private void HexChanged(object sender, TextChangedEventArgs e)
    {
        if (_updating || _settings?.PreviewRunning is null) return;
        string value = Hex.Text.StartsWith('#') ? Hex.Text : "#" + Hex.Text;
        bool valid = AuroraPalette.IsColor(value);
        HexHint.Visibility = valid ? Visibility.Hidden : Visibility.Visible;
        if (valid) Commit(Parse(value), false);
    }

    private void NormalizeHex(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_settings?.PreviewRunning is not null) WriteHex(Palette(_running)[_index]);
    }

    private void PositionMarker(object? sender = null, SizeChangedEventArgs? e = null)
    {
        Marker.X = _saturation * Field.ActualWidth - 7;
        Marker.Y = (1 - _value) * Field.ActualHeight - 7;
    }

    private void ChangeHue(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_updating && _settings is not null) Commit(ToRgb(_saturation, _value), true);
    }

    private void StartPicking(object sender, MouseButtonEventArgs e)
    {
        Field.Focus();
        Field.CaptureMouse();
        Pick(sender, e);
    }

    private void StopPicking(object sender, MouseButtonEventArgs e) => Field.ReleaseMouseCapture();

    private void Pick(object sender, MouseEventArgs e)
    {
        if (!Field.IsMouseCaptured || Field.ActualWidth <= 0 || Field.ActualHeight <= 0) return;
        var point = e.GetPosition(Field);
        _saturation = Math.Clamp(point.X / Field.ActualWidth, 0, 1);
        _value = Math.Clamp(1 - point.Y / Field.ActualHeight, 0, 1);
        Commit(ToRgb(_saturation, _value), true);
    }

    private void Adjust(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left: _saturation = Math.Max(0, _saturation - .01); break;
            case Key.Right: _saturation = Math.Min(1, _saturation + .01); break;
            case Key.Up: _value = Math.Min(1, _value + .01); break;
            case Key.Down: _value = Math.Max(0, _value - .01); break;
            default: return;
        }
        Commit(ToRgb(_saturation, _value), true);
        e.Handled = true;
    }
}
