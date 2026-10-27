using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

public sealed class FontTests
{
    static GlyphTypeface Resolve(FontFamily family, FontWeight weight = FontWeight.Normal)
    {
        Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(family, FontStyle.Normal, weight), out var face));
        return face;
    }

    [Fact]
    public Task Chain_falls_back_from_a_missing_font_to_the_bundled_JetBrains_Mono() => Sta.Run(() =>
    {
        // Default: the bundled NL family (no ligatures); ligatures on: the ligature family.
        Assert.Equal(Fonts.MonoNL, Resolve(Fonts.Family("", ligatures: false)).FamilyName);
        Assert.Equal(Fonts.Mono, Resolve(Fonts.Family("", ligatures: true)).FamilyName);
        // A font from another machine's settings: silently the bundled one.
        Assert.Equal(Fonts.MonoNL, Resolve(Fonts.Family("No Such Font 7f3a", ligatures: false)).FamilyName);
        // The bundled names pick the bundled files; the weights the UI uses are real faces, not simulated.
        var semi = Resolve(Fonts.Family(Fonts.Mono, ligatures: false), FontWeight.SemiBold);
        Assert.Equal(("JetBrains Mono SemiBold", FontWeight.SemiBold, FontSimulations.None), (semi.FamilyName, semi.Weight, semi.FontSimulations));
        // Chain order: chosen → bundled → OS UI font.
        Assert.StartsWith("Fira Code, avares://PostFree.Avalonia/Assets/Fonts/JetBrainsMonoNL#JetBrains Mono NL", Fonts.Chain(" Fira Code ", false), StringComparison.Ordinal);
        if (OperatingSystem.IsWindows())
        {
            Assert.EndsWith(", Segoe UI", Fonts.Chain("", false), StringComparison.Ordinal);
            Assert.Equal("Consolas", Resolve(Fonts.Family("Consolas", ligatures: false)).FamilyName);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void Filter_matches_any_part_of_the_name_and_monospace_only()
    {
        List<FontEntry> all = [.. Fonts.Head, new("Arial", "Arial", false), new("Consolas", "Consolas", true), new("Fira Code", "Fira Code", true)];

        Assert.Equal(["Default (JetBrains Mono)", "JetBrains Mono", "JetBrains Mono NL", "Consolas", "Fira Code"],
            Fonts.Filter(all, "", monospaceOnly: true).Select(f => f.Name));
        Assert.Equal(["Arial"], Fonts.Filter(all, " ari ", monospaceOnly: false).Select(f => f.Name));
        Assert.Empty(Fonts.Filter(all, "ari", monospaceOnly: true));
        Assert.Equal(["Fira Code"], Fonts.Filter(all, "CODE", monospaceOnly: true).Select(f => f.Name));

        Assert.True(Fonts.IsAvailable("", all));
        Assert.True(Fonts.IsAvailable("consolas", all));
        Assert.False(Fonts.IsAvailable("Cascadia Code", all));
    }

    [Fact]
    public Task Installed_fonts_are_listed_once_after_the_bundled_ones() => Sta.Run(async () =>
    {
        var all = await Fonts.All;
        Assert.Same(all, await Fonts.All);
        Assert.Equal(Fonts.Head, all.Take(Fonts.Head.Count));
        Assert.Single(all, f => f.Value == Fonts.Mono);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(all, f => f is { Name: "Consolas", IsMonospace: true });
            Assert.Contains(all, f => f is { Name: "Segoe UI", IsMonospace: false });
        }
    });

    [Fact]
    public Task Preferences_set_the_font_resources_live_and_round_trip() => Sta.Run(async () =>
    {
        var settings = new AppSettings();
        Assert.False(settings.Preferences.FontLigatures);
        var vm = new PreferencesViewModel(new MainViewModel(settings, new ServerSession(settings)), settings, () => Task.CompletedTask);
        var resources = Application.Current!.Resources;

        vm.InterfaceFont = "No Such Font 7f3a";
        vm.EditorFont = Fonts.Mono;
        vm.FontLigatures = true;
        Assert.Equal(Fonts.Family("No Such Font 7f3a", true), resources["ContentControlThemeFontFamily"]);
        Assert.Equal(Fonts.Family(Fonts.Mono, true), resources["MonoFont"]);

        var json = PreferencesViewModel.Serialize(settings.Preferences);
        var other = new AppSettings();
        var otherVm = new PreferencesViewModel(new MainViewModel(other, new ServerSession(other)), other, () => Task.CompletedTask);
        Assert.True(otherVm.Import(json));
        Assert.Equal(("No Such Font 7f3a", Fonts.Mono, true), (otherVm.InterfaceFont, otherVm.EditorFont, otherVm.FontLigatures));

        // Reset: back to Default, the bundled NL family.
        vm.InterfaceFont = "";
        vm.EditorFont = "";
        vm.FontLigatures = false;
        Assert.Equal(Fonts.Family("", false), resources["ContentControlThemeFontFamily"]);
        Assert.Equal(Fonts.Family("", false), resources["MonoFont"]);
        await Sta.Idle();
    });

    [Fact]
    public Task Picker_filters_picks_and_flags_a_missing_font() => Sta.Run(async () =>
    {
        var picker = new FontPicker { Value = "No Such Font 7f3a", MonospaceOnly = true };
        var window = new Window { Content = picker, Width = 400, Height = 600 };
        window.Show();
        await Fonts.All;
        await Sta.Idle();
        Assert.True(picker.FindControl<TextBlock>("Missing")!.IsVisible);

        var toggle = picker.FindControl<Button>("Toggle")!;
        toggle.Flyout!.ShowAt(toggle);
        await Sta.Idle();
        var list = picker.FindControl<ListBox>("List")!;
        Assert.All(list.ItemsSource!.Cast<FontEntry>(), f => Assert.True(f.IsMonospace));
        picker.FindControl<TextBox>("SearchBox")!.Text = "nl";
        await Sta.Idle();
        Assert.Equal(Fonts.MonoNL, Assert.IsType<FontEntry>(list.SelectedItem).Value);

        list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Assert.Equal(Fonts.MonoNL, picker.Value);
        Assert.False(picker.FindControl<TextBlock>("Missing")!.IsVisible);
        window.Close();
    });
}
