using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PostFree.Plugins.Sample;

/// <summary>The plugin's one setting, kept in its DataFolder: private to the plugin, kept across updates and uninstalls, never part of a workspace.</summary>
public sealed partial class SampleSettings : ObservableObject
{
    readonly string _file;

    [ObservableProperty] public partial string Greeting { get; set; }

    SampleSettings(string file, string greeting) => (_file, Greeting) = (file, greeting);

    public static async Task<SampleSettings> LoadAsync(string dataFolder, CancellationToken cancellationToken)
    {
        var file = Path.Combine(dataFolder, "greeting.txt");
        var greeting = File.Exists(file) ? await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false) : "Hello from the sample plugin";
        return new(file, greeting);
    }

    public Task SaveAsync() => File.WriteAllTextAsync(_file, Greeting);
}
