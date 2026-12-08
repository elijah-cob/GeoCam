using System.IO;
using System.Text.Json;

namespace GeoCam.Services;

/// <summary>Per-user preferences, stored in %LOCALAPPDATA%\GeoCam\settings.json.</summary>
public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GeoCam", "settings.json");

    /// <summary>Chosen photo resolution ("WxH") per camera device id.</summary>
    public Dictionary<string, string> PhotoResolutions { get; set; } = new();

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch
        {
            // Corrupt or unreadable settings shouldn't stop the camera; fall back to defaults.
        }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Not being able to remember a preference is not worth interrupting the user for.
        }
    }
}
