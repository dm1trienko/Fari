using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Fari;

public static class Theme
{
    private static readonly List<(SolidColorBrush Brush, Color Light, Color Dark)> Colors = [];
    private static IBrush Pair(string light, string dark)
    {
        var brush = new SolidColorBrush(Color.Parse(light));
        Colors.Add((brush, brush.Color, Color.Parse(dark)));
        return brush;
    }
    public static bool Dark { get; private set; }
    public static IBrush Base { get; } = Pair("#F6F6F3","#181A1B");
    public static IBrush Surface { get; } = Pair("#FFFFFC","#252729");
    public static IBrush Raised { get; } = Pair("#EAEAE7","#383B3D");
    public static IBrush Ink { get; } = Pair("#1B1F1E","#F3F4F2");
    public static IBrush Secondary { get; } = Pair("#505955","#B2B6B4");
    public static IBrush Muted { get; } = Pair("#68716D","#969E9A");
    public static IBrush Accent { get; } = Pair("#096256","#A3E3D1");
    public static IBrush OnAccent { get; } = Pair("#FFFFFF","#0F2420");
    public static IBrush Selection { get; } = Pair("#DBEAE4","#2C3D39");
    public static IBrush Border { get; } = Pair("#DCDFDB","#3C4041");
    public static IBrush Error { get; } = Pair("#942B24","#FF9C90");
    public static IBrush Hover { get; } = Pair("#1511201C","#15FFFFFF");
    public static IBrush IdleWave { get; } = Pair("#81ABA3","#52736D");
    public static IBrush Highlight { get; } = Pair("#EDF4F1","#202C29");
    public static event Action? Changed;

    public static void SetDark(bool dark)
    {
        if (Dark == dark) return;
        Dark = dark;
        foreach (var color in Colors) color.Brush.Color = dark ? color.Dark : color.Light;
        Changed?.Invoke();
    }

    public static void Initialize(Application app)
    {
        var fluent = new FluentTheme();
        fluent.Palettes[ThemeVariant.Light] = new ColorPaletteResources { Accent = Color.Parse("#096256") };
        fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#78CBB5") };
        app.Styles.Add(fluent);
        app.Resources["ControlCornerRadius"] = new CornerRadius(8);
        app.Resources["OverlayCornerRadius"] = new CornerRadius(15);
        app.ActualThemeVariantChanged += (_,_) => SetDark(app.ActualThemeVariant == ThemeVariant.Dark);
        SetDark(app.ActualThemeVariant == ThemeVariant.Dark);
    }
}
