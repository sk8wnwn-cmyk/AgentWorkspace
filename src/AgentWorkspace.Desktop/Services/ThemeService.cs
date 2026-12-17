using System.Windows;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Media.Animation;
using AgentWorkspace.Desktop.Views;
using Microsoft.Win32;

namespace AgentWorkspace.Desktop.Services;

public static class ThemeService
{
    private static readonly Uri FontBase = new("pack://application:,,,/AgentWorkspace;component/Assets/Fonts/");
    private static string _currentFontKey = "HarmonyOS";
    private static string _currentPaletteKey = "";
    private static string _currentAccentKey = "";
    private static int _fontTransitionToken;
    private static UIElement? _fontFade;
    private static readonly List<(SolidColorBrush Source, Color Baseline, double Floor)> GlassStops = [];
    private static SolidColorBrush? _homeFace;
    private static Color _faceTint, _faceBase;
    private static int _transparency = Domain.AppSettings.DefaultGlassTransparency;

    // Application resource dictionaries freeze unbound brushes. Keep an independent
    // color source for each stop so slider changes don't rebuild or mutate frozen resources.
    private static SolidColorBrush BindColor(DependencyObject target, DependencyProperty property, Color color)
    {
        var source = new SolidColorBrush(color);
        BindingOperations.SetBinding(target, property, new Binding(nameof(SolidColorBrush.Color))
        {
            Source = source, Mode = BindingMode.OneWay
        });
        return source;
    }

    public static void PreviewGlass(int value)
    {
        _transparency = Math.Clamp(value, 0, 100);
        if (SystemParameters.HighContrast) return;
        // Reuse the shared brushes. Never change the opacity of their text or icons.
        const double midpoint = Domain.AppSettings.DefaultGlassTransparency;
        if (_homeFace is not null)
        {
            var blend = Math.Min(1, _transparency / midpoint);
            var alpha = _transparency <= midpoint ? 255 + (_faceTint.A - 255) * blend :
                _faceTint.A * (100 - _transparency) / (100 - midpoint);
            byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * blend);
            _homeFace.Color = Color.FromArgb((byte)Math.Round(alpha), Mix(_faceBase.R, _faceTint.R),
                Mix(_faceBase.G, _faceTint.G), Mix(_faceBase.B, _faceTint.B));
        }
        foreach (var (stop, baseline, floor) in GlassStops)
        {
            double alpha = _transparency < midpoint
                ? 255 - (255 - baseline.A) * _transparency / midpoint
                : baseline.A * (1 - (1 - floor) * (_transparency - midpoint) / (100 - midpoint));
            stop.Color = Color.FromArgb((byte)Math.Round(alpha), baseline.R, baseline.G, baseline.B);
        }
    }

    private sealed record PaletteSpec(bool IsDark, string Surface, string Chrome, string Canvas, string InputSurface,
        string CodeHeader, string Text, string SecondaryText, string Divider, string HoverSurface,
        string FacetTop, string FacetBottom, string InnerHighlight);

    private sealed record AccentSpec(string Accent, string Fill, string Hover, string Press, string Foreground,
        string Selected, string UserBubble, string HomeGlow);

    public static string ResolveTheme(string? key) =>
        key is "Dark" or "Alabaster" or "WarmDark" or "System" ? key : "Light";

    public static string ResolveAccent(string? key) =>
        key is "Iris" or "Emerald" or "Amber" or "Graphite" ? key : "Cobalt";

    public static string ResolveIconPack(string? key) => key is "Fluent" or "Heroicons" or "Tabler" ? key : "Lucide";

    public static void ApplyIconPack(string? key)
    {
        var dictionaries = System.Windows.Application.Current.Resources.MergedDictionaries;
        var pack = dictionaries.First(d => d.Source?.OriginalString.Contains("Styles/IconPacks/", StringComparison.Ordinal) == true);
        var filename = ResolveIconPack(key) + ".xaml";
        if (pack.Source.OriginalString.EndsWith("/" + filename, StringComparison.Ordinal)) return;
        var replacement = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Styles/IconPacks/{filename}") };
        dictionaries[dictionaries.IndexOf(pack)] = replacement;
    }

    public static void Apply(string? theme, bool animate = false, bool reduceMotion = false, string? accentTone = null, int? transparency = null)
    {
        var application = System.Windows.Application.Current;
        if (application is null) return;

        if (transparency.HasValue) _transparency = Math.Clamp(transparency.Value, 0, 100);
        var normalizedTheme = ResolveTheme(theme);
        var effectivePalette = normalizedTheme == "System" ? (IsSystemDarkMode() ? "Dark" : "Light") : normalizedTheme;
        var resolvedAccent = accentTone is null && _currentAccentKey.Length > 0 ? _currentAccentKey : ResolveAccent(accentTone);
        var palette = GetPalette(effectivePalette);

#pragma warning disable WPF0001 // WPF exposes the runtime Fluent theme switch as experimental in .NET 10.
        var fluentTheme = palette.IsDark ? ThemeMode.Dark : ThemeMode.Light;
        bool fluentChanged = application.ThemeMode != fluentTheme;
        bool visualChanged = fluentChanged || _currentPaletteKey != effectivePalette || _currentAccentKey != resolvedAccent;
        bool transition = visualChanged && animate && !reduceMotion && SystemParameters.ClientAreaAnimation &&
            !SystemParameters.HighContrast && application.MainWindow is ShellWindow { IsVisible: true };
        if (fluentChanged) application.ThemeMode = fluentTheme;
        _currentPaletteKey = effectivePalette;
        _currentAccentKey = resolvedAccent;
        ApplyPalette(application.Resources, palette, GetAccent(resolvedAccent, palette.IsDark), transition);
#pragma warning restore WPF0001
    }

    private static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception) { return false; }
    }

    private static PaletteSpec GetPalette(string key) => key switch
    {
        "Alabaster" => new(false, "#FCFBF8", "#EFECE5", "#F7F5F0", "#FDFCF9", "#ECE8DF",
            "#1B1917", "#5E5850", "#E0DBD1", "#E7E2D8", "#D2CCC0", "#E3DFD6", "#CCFFFFFF"),
        "Dark" => new(true, "#1D2029", "#111318", "#16181F", "#20242E", "#13161C",
            "#F2F4F8", "#9FA8B8", "#2B303C", "#262B36", "#3A4152", "#262B36", "#16FFFFFF"),
        "WarmDark" => new(true, "#1F1E1B", "#121110", "#171614", "#24221F", "#141312",
            "#F3F0EA", "#ACA59B", "#302D29", "#2A2824", "#423E38", "#2B2925", "#14FFF8EB"),
        _ => new(false, "#FFFFFF", "#F3F5F8", "#F8F9FC", "#FFFFFF", "#EDF1F7",
            "#191D26", "#596375", "#E3E7ED", "#E9EDF3", "#D8DFEA", "#E4E8EF", "#B3FFFFFF")
    };

    private static AccentSpec GetAccent(string key, bool dark) => (key, dark) switch
    {
        ("Iris", false) => new("#5B43D6", "#634CE2", "#533CC8", "#4631B0", "#FFFFFF", "#ECE9FE", "#EAE6FE", "#18634CE2"),
        ("Iris", true) => new("#B2A2FF", "#6D55EB", "#7E68F2", "#5B43D6", "#FFFFFF", "#2B254A", "#302854", "#208B5CF6"),
        ("Emerald", false) => new("#136C48", "#167E54", "#116B47", "#0D593B", "#FFFFFF", "#E2F5EC", "#DFF3EA", "#16167E54"),
        ("Emerald", true) => new("#6EE7B7", "#158055", "#1B9665", "#116946", "#FFFFFF", "#19382C", "#1C4032", "#1E10B981"),
        ("Amber", false) => new("#9A5206", "#C26A0A", "#A85B07", "#8F4D05", "#FFFFFF", "#FBF0DF", "#FAEDD8", "#18D97706"),
        ("Amber", true) => new("#FBBF6B", "#B8620A", "#CC6F10", "#9A5108", "#FFFFFF", "#3B2B18", "#42301A", "#1EF59E0B"),
        ("Graphite", false) => new("#272B33", "#22262E", "#343A46", "#16191F", "#FFFFFF", "#E6E9EF", "#E8ECF2", "#1222262E"),
        ("Graphite", true) => new("#E2E6EE", "#3A404D", "#485060", "#2E333E", "#F8FAFC", "#2A2F3A", "#2D3340", "#1894A3B8"),
        (_, true) => new("#78B5FF", "#2563EB", "#3B76F6", "#1D4ED8", "#FFFFFF", "#1E3454", "#1F3B61", "#203B82F6"),
        _ => new("#305EA8", "#3569C4", "#295BB2", "#224C97", "#FFFFFF", "#E3EBF8", "#EDF3FC", "#180068E0")
    };

    private static void ApplyPalette(ResourceDictionary resources, PaletteSpec palette, AccentSpec accent, bool animate)
    {
        SolidColorBrush Solid(string key, string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            if (animate && resources[key] is SolidColorBrush old && old.Color != brush.Color)
            {
                var change = new ColorAnimation(old.Color, brush.Color, TimeSpan.FromMilliseconds(165))
                {
                    FillBehavior = FillBehavior.Stop,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
                };
                brush.BeginAnimation(SolidColorBrush.ColorProperty, change);
            }
            else brush.Freeze();
            return brush;
        }

        resources["Surface"] = Solid("Surface", palette.Surface);
        resources["Chrome"] = Solid("Chrome", palette.Chrome);
        resources["Canvas"] = Solid("Canvas", palette.Canvas);
        resources["InputSurface"] = Solid("InputSurface", palette.InputSurface);
        resources["CodeHeaderSurface"] = Solid("CodeHeaderSurface", palette.CodeHeader);
        resources["Text"] = Solid("Text", palette.Text);
        resources["SecondaryText"] = Solid("SecondaryText", palette.SecondaryText);
        resources["Divider"] = Solid("Divider", palette.Divider);
        resources["HoverSurface"] = Solid("HoverSurface", palette.HoverSurface);
        resources["FacetInnerHighlight"] = Solid("FacetInnerHighlight", palette.InnerHighlight);

        resources["Accent"] = Solid("Accent", accent.Accent);
        resources["AccentFill"] = Solid("AccentFill", accent.Fill);
        resources["AccentHover"] = Solid("AccentHover", accent.Hover);
        resources["AccentPress"] = Solid("AccentPress", accent.Press);
        resources["AccentForeground"] = Solid("AccentForeground", accent.Foreground);
        resources["Selected"] = Solid("Selected", accent.Selected);
        resources["UserBubble"] = Solid("UserBubble", accent.UserBubble);
        resources["HomeGlow"] = Solid("HomeGlow", accent.HomeGlow);
        resources["HomeAuraCore"] = GaussianAura((Color)ColorConverter.ConvertFromString(accent.Fill), palette.IsDark ? 0.30 : 0.23);
        resources["HomeAuraSecondary"] = GaussianAura((Color)ColorConverter.ConvertFromString(palette.IsDark ? "#8B5CF6" : "#7C3AED"), palette.IsDark ? 0.22 : 0.16);
        resources["HomeAuraAccent"] = GaussianAura((Color)ColorConverter.ConvertFromString(palette.IsDark ? "#22D3EE" : "#06B6D4"), palette.IsDark ? 0.20 : 0.15);

        resources["HomeLogoImage"] = HomeLogoArtwork.Get(palette.IsDark, SystemParameters.HighContrast);

        resources["HomeAuroraAccent"] = (Color)ColorConverter.ConvertFromString(palette.IsDark ? accent.Accent : accent.Fill);
        resources["HomeAuroraCool"] = (Color)ColorConverter.ConvertFromString(palette.IsDark ? "#4D9AAB" : "#59ABBD");
        resources["HomeAuroraViolet"] = (Color)ColorConverter.ConvertFromString(palette.IsDark ? "#9677C2" : "#A184D1");

        resources["HomeAuroraRose"] = (Color)ColorConverter.ConvertFromString(palette.IsDark ? "#C57291" : "#D1879E");
        resources["HomeAuraRose"] = GaussianAura((Color)resources["HomeAuroraRose"], 0.20);
        resources["GlassIcon"] = Solid("GlassIcon", palette.IsDark ? "#1AFFFFFF" : "#18849BC7");
        resources["GlassHover"] = Solid("GlassHover", palette.IsDark ? "#14FFFFFF" : "#14506D96");

        ApplyGlass(resources, palette, accent);
        var facet = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(palette.FacetTop),
            (Color)ColorConverter.ConvertFromString(palette.FacetBottom),
            new Point(0, 0), new Point(0, 1));
        facet.Freeze();
        resources["FacetBorder"] = facet;

        resources["DangerText"] = Solid("DangerText", palette.IsDark ? "#FFAEB6" : "#9A2834");
        resources["WarningText"] = Solid("WarningText", palette.IsDark ? "#FFD486" : "#784E00");
        resources["SuccessText"] = Solid("SuccessText", palette.IsDark ? "#9EE2BA" : "#17643A");
    }

    private static void ApplyGlass(ResourceDictionary resources, PaletteSpec palette, AccentSpec accent)
    {
        static Color Parse(string value) => (Color)ColorConverter.ConvertFromString(value);
        static LinearGradientBrush Layer(Color a, Color b, Color c)
        {
            var brush = new LinearGradientBrush(new GradientStopCollection
            {
                new(a, 0), new(b, 0.52), new(c, 1)
            }, new Point(0.12, 0), new Point(0.88, 1));
            brush.Freeze();
            return brush;
        }
        GlassStops.Clear();
        bool dark = palette.IsDark;
        LinearGradientBrush Surface(Color top, Color middle, Color bottom, double floor = 0)
        {
            // Thin highlight near the incident edge and a softer reflected lower edge.
            var stops = new GradientStopCollection
            {
                new(top, 0), new(middle, .42), new(middle, .64), new(bottom, 1)
            };
            foreach (var stop in stops)
            {
                var baseline = stop.Color;
                GlassStops.Add((BindColor(stop, GradientStop.ColorProperty, baseline), baseline, floor));
            }
            return new LinearGradientBrush(stops, new Point(.24, 0), new Point(.76, 1));
        }

        var selected = Tint(accent.Selected, 178);
        var caption = new SolidColorBrush(Parse(dark ? "#D8DDE9" : "#454F61"));
        caption.Freeze();
        resources["GlassCaption"] = caption;
        resources["GlassRimStrength"] = dark ? 0.26 : 0.53;
        resources["GlassEdge"] = dark
            ? Layer(Parse("#3AFFFFFF"), Parse("#10C9D9FE"), Parse("#23FFF7FB"))
            : Layer(Parse("#84FFFFFF"), Parse("#1B7C8EB0"), Parse("#4DFFFFFF"));
        // Transparent controls reveal the shared background. Floating text needs more cover.
        static SolidColorBrush ParseBrush(string value)
        {
            var brush = new SolidColorBrush(Parse(value));
            brush.Freeze();
            return brush;
        }
        static Color Tint(string source, byte alpha)
        {
            var tint = Parse(source);
            tint.A = alpha;
            return tint;
        }
        var rim = new LinearGradientBrush(new GradientStopCollection
        {
            new(Parse(dark ? "#6DFFFFFF" : "#B8FFFFFF"), 0),
            new(Parse(dark ? "#2BDDE8FA" : "#537D90A7"), .22),
            new(Parse(dark ? "#14C5D8E9" : "#237087A5"), .54),
            new(Parse(dark ? "#24C8D6EA" : "#388497B2"), .78),
            new(Parse(dark ? "#4BF2E9DC" : "#95FFFFFF"), 1)
        }, new Point(.08, 0), new Point(.92, 1));
        rim.Freeze();
        resources["GlassStroke"] = rim;
        _faceTint = HomeLogoArtwork.Face(dark);
        _faceBase = Parse(palette.Surface);
        var face = new SolidColorBrush();
        _homeFace = BindColor(face, SolidColorBrush.ColorProperty, _faceTint);
        resources["GlassFace"] = face;
        resources["GlassFocus"] = ParseBrush(dark ? "#A5D5E4F4" : "#9663758C");
        resources["GlassPress"] = ParseBrush(dark ? "#2DE2EDFF" : "#22506684");
        resources["GlassField"] = dark
            ? Surface(Parse("#40232C3A"), Parse("#7014161E"), Parse("#46252F40"))
            : Surface(Parse("#9BFFFFFF"), Parse("#62F7FAFF"), Parse("#8CFFFFFF"));
        resources["GlassPanel"] = Surface(Tint(palette.Surface, 110), Tint(palette.Canvas, 60), Tint(palette.Surface, 95));
        resources["GlassPrimary"] = Surface(Tint(accent.Selected, 185), Tint(accent.Selected, 133), Tint(accent.Selected, 215), .50);
        resources["GlassPopup"] = Surface(Tint(palette.Surface, 249), Tint(palette.Canvas, 241), Tint(palette.Chrome, 249), .90);
        resources["GlassRail"] = dark
            ? Surface(Parse("#83232731"), Parse("#551C2027"), Parse("#75212630"))
            : Surface(Parse("#8AFFFFFF"), Parse("#45FAFCFF"), Parse("#72FFFFFF"));
        resources["GlassNav"] = dark
            ? Surface(Parse("#19616A78"), Parse("#0B495260"), Parse("#134F5662"))
            : Surface(Parse("#39FFFFFF"), Parse("#12F9FBFF"), Parse("#169DAFCA"));
        resources["GlassSelected"] = Surface(selected, Tint(accent.Selected, 118), selected, .66);
        resources["GlassComposer"] = Surface(Tint(palette.InputSurface, 177), Tint(palette.Canvas, 112), Tint(palette.InputSurface, 164));
        PreviewGlass(_transparency);
        if (SystemParameters.HighContrast)
        {
            foreach (var key in new[] { "GlassFace", "GlassPanel", "GlassRail", "GlassComposer", "GlassField", "GlassPrimary", "GlassPopup", "GlassNav" })
                resources[key] = SystemColors.WindowBrush;
            resources["GlassSelected"] = SystemColors.HighlightBrush;
            resources["GlassStroke"] = resources["GlassFocus"] = resources["GlassCaption"] = resources["GlassEdge"] = SystemColors.WindowTextBrush;
        }
    }

    private static RadialGradientBrush GaussianAura(Color color, double peakAlpha)
    {
        byte AlphaAt(double factor) => (byte)Math.Clamp(Math.Round(255.0 * peakAlpha * factor), 0, 255);
        Color StopColor(double factor) => Color.FromArgb(AlphaAt(factor), color.R, color.G, color.B);
        var brush = new RadialGradientBrush(new GradientStopCollection
        {
            new(StopColor(1.00), 0.00),
            new(StopColor(0.86), 0.22),
            new(StopColor(0.54), 0.44),
            new(StopColor(0.25), 0.66),
            new(StopColor(0.07), 0.84),
            new(StopColor(0.00), 1.00)
        })
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            ColorInterpolationMode = ColorInterpolationMode.ScRgbLinearInterpolation
        };
        brush.Freeze();
        return brush;
    }

    public static FontFamily ResolveFont(string? fontKey) => fontKey switch
    {
        "MiSans" => new FontFamily(FontBase, "./#MiSans, Microsoft YaHei UI, Segoe UI"),
        "System" => new FontFamily("Microsoft YaHei UI, Segoe UI"),
        _ => new FontFamily(FontBase, "./#HarmonyOS Sans SC, Microsoft YaHei UI, Segoe UI")
    };

    public static void ApplyFont(string? fontKey, bool animate = false, bool reduceMotion = false)
    {
        var normalized = fontKey is "MiSans" or "System" ? fontKey : "HarmonyOS";
        var font = ResolveFont(normalized);
        var app = System.Windows.Application.Current;
        if (app is null) return;

        var changed = !string.Equals(_currentFontKey, normalized, StringComparison.Ordinal);
        _currentFontKey = normalized;

        var token = ++_fontTransitionToken;
        _fontFade?.BeginAnimation(UIElement.OpacityProperty, null);
        _fontFade = null;
        if (!animate || !changed || reduceMotion || !SystemParameters.ClientAreaAnimation || app.MainWindow?.Content is not UIElement root)
        {
            app.Resources["BodyFont"] = font;
            return;
        }

        _fontFade = root;
        var fadeOut = new DoubleAnimation(root.Opacity, 0.45, TimeSpan.FromMilliseconds(95))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (token != _fontTransitionToken) return;
            app.Resources["BodyFont"] = font;
            var fadeIn = new DoubleAnimation(0.45, 1.0, TimeSpan.FromMilliseconds(170))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            fadeIn.Completed += (_, _) => { if (token == _fontTransitionToken) _fontFade = null; };
            root.BeginAnimation(UIElement.OpacityProperty, fadeIn);
        };
        root.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }
}
