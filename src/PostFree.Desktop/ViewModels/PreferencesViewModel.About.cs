using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>The About page, and which page the window opens on.</summary>
public sealed partial class PreferencesViewModel
{
    /// <summary>The page (its Tag) the window should show; the window sets it back to null once it does.</summary>
    [ObservableProperty] public partial string? Page { get; set; }

    public string Version { get; } = typeof(PreferencesViewModel).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>The license and third-party notices are embedded (the portable exe ships alone): written out and opened in the system's text viewer.</summary>
    [RelayCommand]
    async Task OpenLicenses()
    {
        var path = await Task.Run(() =>
        {
            var file = Path.Combine(Ui.AppDataPath, "PostFree licenses.txt");
            Directory.CreateDirectory(Ui.AppDataPath);
            using var output = File.Create(file);
            foreach (var name in (string[])["LICENSE", "THIRD-PARTY-NOTICES.txt"])
            {
                using var resource = typeof(PreferencesViewModel).Assembly.GetManifestResourceStream(name)!;
                resource.CopyTo(output);
                output.WriteByte((byte)'\n');
            }
            return file;
        });
        await Ui.OpenFileAsync(path);
    }
}
