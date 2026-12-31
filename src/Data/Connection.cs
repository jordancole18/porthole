using System.Net;
using System.Net.Sockets;

namespace Porthole.Data;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ConnectionType>))]
public enum ConnectionType { Vnc, Ssh, Sftp, Ftp }

public sealed class Connection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ConnectionType Type { get; set; }
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 5900;
    public string Username { get; set; } = "";
    /// <summary>Password encrypted by Windows for this user account (DPAPI), or empty.</summary>
    public string EncryptedPassword { get; set; } = "";
    public bool ViewOnly { get; set; }
    public bool ShareClipboard { get; set; }
    /// <summary>Less data at lower picture quality.</summary>
    public bool ReducedColor { get; set; } = true;
    /// <summary>Height a Mac shrinks its picture to; 0 is full size. See <see cref="Resolution"/>.</summary>
    public int PictureHeight { get; set; }
    /// <summary>From before there was a choice of sizes; moved to PictureHeight when loaded.</summary>
    public bool HalfSize { get; set; }
    public bool FitToWindow { get; set; } = true;
    /// <summary>SHA-256 of the server certificate accepted earlier, or empty.</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>Type the saved password if a Mac's screen is locked when connecting.</summary>
    public bool AutoUnlock { get; set; } = true;
    /// <summary>The user has been told that unlocking needs SSH.</summary>
    public bool UnlockHintShown { get; set; }
    public DateTime? LastUsed { get; set; }
    /// <summary>Send everything through SSH.</summary>
    public bool Ssh { get; set; }
    public int SshPort { get; set; } = 22;
    /// <summary>SSH login, or empty when it's the same as the one above, as on a Mac.</summary>
    public string SshUsername { get; set; } = "";
    public string EncryptedSshPassword { get; set; } = "";

    /// <summary>Private key file for SSH and SFTP, or empty for the usual ones in .ssh.</summary>
    public string KeyFile { get; set; } = "";

    public static int DefaultPort(ConnectionType type) => type switch { ConnectionType.Vnc => 5900, ConnectionType.Ftp => 21, _ => 22 };

    public static string Describe(ConnectionType type) => type switch
    {
        ConnectionType.Vnc => "Screen",
        ConnectionType.Ssh => "Terminal",
        ConnectionType.Sftp => "Files over SFTP",
        _ => "Files over FTP",
    };

    [System.Text.Json.Serialization.JsonIgnore]
    public string Address => FormatAddress(Host, Port, DefaultPort(Type));

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => Name.Length > 0 ? Name : Address;

    public static string FormatAddress(string host, int port, int usual = 5900)
    {
        string h = host.Contains(':') ? $"[{host}]" : host;
        return port == usual ? h : $"{h}:{port}";
    }

    /// <summary>
    /// Accepts "host", "host:5901", "host::5901" and the VNC display form "host:1" (port 5901).
    /// </summary>
    public static bool TryParseAddress(string text, out string host, out int port, ConnectionType type = ConnectionType.Vnc)
    {
        text = text.Trim();
        host = text;
        port = DefaultPort(type);
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return false;

        string? portText = null;
        if (text.StartsWith('['))
        {
            int end = text.IndexOf(']');
            if (end < 0) return false;
            host = text[1..end];
            string rest = text[(end + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':') return false;
                portText = rest[1..];
            }
            if (!IPAddress.TryParse(host, out _)) return false;
        }
        else if (IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return true;
        }
        else if (text.IndexOf(':') is >= 0 and var colon)
        {
            host = text[..colon];
            portText = text[(colon + 1)..];
        }

        if (portText != null)
        {
            bool literal = portText.StartsWith(':');
            if (!int.TryParse(portText.TrimStart(':'), out port) || port < 0) return false;
            if (type == ConnectionType.Vnc && !literal && port < 100) port += 5900;
        }
        return host.Length > 0 && port is > 0 and <= 65535;
    }

    public bool SameComputer(Connection other) => Host.Equals(other.Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Another way to connect to the same computer, starting with the same login.</summary>
    public Connection Another(ConnectionType type)
    {
        var c = new Connection { Type = type, Name = Name, Host = Host, Port = DefaultPort(type), KeyFile = Type != ConnectionType.Vnc ? KeyFile : "" };
        if (Type == ConnectionType.Vnc && type is ConnectionType.Ssh or ConnectionType.Sftp && Type == ConnectionType.Vnc) c.Port = SshPort;
        else if (Type is ConnectionType.Ssh or ConnectionType.Sftp && type is ConnectionType.Ssh or ConnectionType.Sftp) c.Port = Port;
        if (type is ConnectionType.Ssh or ConnectionType.Sftp && SshUsername.Length > 0) (c.Username, c.EncryptedPassword) = (SshUsername, EncryptedSshPassword);
        else if (Username.Length > 0) (c.Username, c.EncryptedPassword) = (Username, EncryptedPassword);
        return c;
    }

    /// <summary>
    /// Reads what's typed to connect: an address, or a link such as "ssh://me@host:2222", which can
    /// bring its own type and username. "me@host" works too, except for VNC.
    /// </summary>
    public static Connection? Parse(string text, ConnectionType type)
    {
        text = text.Trim();
        if (text.IndexOf("://", StringComparison.Ordinal) is > 0 and var scheme)
        {
            if (!Enum.TryParse(text[..scheme], true, out type) || !Enum.IsDefined(type)) return null;
            text = text[(scheme + 3)..].TrimEnd('/');
        }
        string user = "";
        if (type != ConnectionType.Vnc && text.LastIndexOf('@') is > 0 and var at)
        {
            user = text[..at];
            text = text[(at + 1)..];
        }
        return TryParseAddress(text, out string host, out int port, type) && !host.StartsWith('-')
            ? new Connection { Type = type, Host = host, Port = port, Username = user } : null;
    }
}
