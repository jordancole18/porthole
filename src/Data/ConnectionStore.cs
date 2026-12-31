using System.IO;
using System.Text.Json;

namespace Porthole.Data;

/// <summary>Saved connections, kept in connections.json in the app's own folder.</summary>
public sealed class ConnectionStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;

    public List<Connection> Items { get; private set; } = [];

    /// <summary>Set when an unreadable file was moved aside at startup.</summary>
    public string? LoadWarning { get; }

    public ConnectionStore(string? folder = null)
    {
        folder ??= Settings.DefaultFolder;
        _path = Path.Combine(folder, "connections.json");
        KnownHosts = Path.Combine(folder, "known_hosts");
        if (!File.Exists(_path)) return;
        try
        {
            Items = JsonSerializer.Deserialize<List<Connection>>(File.ReadAllText(_path)) ?? [];
            foreach (var c in Items.Where(c => c.HalfSize)) (c.HalfSize, c.PictureHeight) = (false, Resolution.Half);
        }
        catch (JsonException)
        {
            string backup = _path + ".damaged-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Move(_path, backup);
            LoadWarning = $"Your saved connections couldn't be read. The old file was kept as {backup}.";
        }
    }

    /// <summary>Where ssh keeps the keys of computers the user has trusted.</summary>
    public string KnownHosts { get; }

    public event Action? Changed;

    public bool Contains(Connection c) => Items.Any(x => x.Id == c.Id);

    public void Upsert(Connection c)
    {
        int i = Items.FindIndex(x => x.Id == c.Id);
        if (i >= 0) Items[i] = c;
        else Items.Add(c);
        Save();
    }

    public void Remove(Connection c)
    {
        Items.RemoveAll(x => x.Id == c.Id);
        Save();
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Write then swap, so a crash can't leave a half-written file.
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Items, Json));
        File.Move(temp, _path, overwrite: true);
        Changed?.Invoke();
    }

    public static string Protect(string password) => password.Length == 0 ? "" : Secrets.Protect(password);

    /// <summary>Returns "" if the password can't be decrypted, e.g. the file came from another computer.</summary>
    public static string Unprotect(string encrypted) => encrypted.Length == 0 ? "" : Secrets.Unprotect(encrypted);
}
