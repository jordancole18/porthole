using System.IO;
using System.Text.Json;

namespace Porthole.Data;

/// <summary>App preferences, kept next to the saved connections.</summary>
public sealed class Settings
{
    private string _path = "";

    /// <summary>Scan the local network when Porthole opens.</summary>
    public bool AutoScan { get; set; } = true;

    /// <summary>"light", "dark", or "" to match the system.</summary>
    public string Theme { get; set; } = "";

    public static string DefaultFolder => Environment.GetEnvironmentVariable("PORTHOLE_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Porthole");

    public static Settings Load(string? folder = null)
    {
        string path = Path.Combine(folder ?? DefaultFolder, "settings.json");
        Settings? settings = null;
        try
        {
            if (File.Exists(path)) settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
        }
        catch (JsonException) { } // only preferences; start again from the defaults
        settings ??= new Settings();
        settings._path = path;
        return settings;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(this));
    }
}
