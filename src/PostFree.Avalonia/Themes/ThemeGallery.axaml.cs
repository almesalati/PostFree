using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Themes;

/// <summary>
/// Dev-only window (<c>--theme-gallery [folder]</c>): every style class in light and dark side by side, density switched live.
/// With a folder it saves gallery-compact.png and gallery-comfortable.png there and exits.
/// </summary>
public partial class ThemeGallery : Window
{
    public ThemeGallery() : this(null) { }

    public ThemeGallery(string? shotFolder)
    {
        InitializeComponent();
        Opened += async (_, _) =>
        {
            await Ui.YieldAsync();
            FocusFirstButton(LightSamples);
            if (shotFolder is null) return;
            foreach (var density in new[] { Density.Compact, Density.Comfortable })
            {
                Ui.SetDensity(density);
                await Task.Delay(300);
                FocusFirstButton(density == Density.Compact ? LightSamples : DarkSamples); // one focus per window
                await Task.Delay(100);
                Save(Path.Combine(shotFolder, $"gallery-{density.ToString().ToLowerInvariant()}.png"));
            }
            Close();
        };
    }

    static void FocusFirstButton(Control samples) => samples.GetVisualDescendants().OfType<Button>().FirstOrDefault()?.Focus(NavigationMethod.Tab);

    void Save(string path)
    {
        var scale = RenderScaling;
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)(Bounds.Width * scale), (int)(Bounds.Height * scale)), new Vector(96 * scale, 96 * scale));
        bitmap.Render(this);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
    }

    void OnCompact(object? sender, RoutedEventArgs e) => Ui.SetDensity(Density.Compact);

    void OnComfortable(object? sender, RoutedEventArgs e) => Ui.SetDensity(Density.Comfortable);
}
