using System.IO;
using System.Text.Json;

namespace PostFree.Desktop;

/// <summary>Per-user app settings in %AppData%/PostFree/settings.json.</summary>
public sealed class AppSettings
{
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PostFree", "settings.json");

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public List<string> RecentWorkspaces { get; set; } = [];
    /// <summary>"System", "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new(); // unreadable settings: start fresh rather than crash
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    public void AddRecent(string root)
    {
        RecentWorkspaces.RemoveAll(r => string.Equals(r, root, StringComparison.OrdinalIgnoreCase));
        RecentWorkspaces.Insert(0, root);
        if (RecentWorkspaces.Count > 10) RecentWorkspaces.RemoveRange(10, RecentWorkspaces.Count - 10);
        Save();
    }
}
