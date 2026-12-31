using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Porthole.Rfb;

/// <summary>
/// Asks a Mac, over SSH, whether the screen of the account we signed in with is locked. One
/// connection stays open so an answer takes milliseconds, which keeps the gap small between
/// checking and typing.
/// </summary>
public sealed class MacLock : IDisposable
{
    // "sh -c" because the account's own shell could be anything. Nothing here comes from outside.
    public const string Command = "exec /bin/sh -c 'while read -r q; do id -un; /usr/sbin/ioreg -n Root -d1 -w0; echo \"==$q\"; done'";

    private readonly SshTunnel _tunnel;
    private readonly StreamReader _reader;
    private readonly Stream _stream;
    private int _asked;

    /// <summary>Whether it was locked when we connected.</summary>
    public bool LockedAtStart { get; }

    /// <param name="tunnel">One made with <see cref="Command"/>.</param>
    public MacLock(SshTunnel tunnel)
    {
        _tunnel = tunnel;
        try
        {
            _stream = tunnel.Open("0\n"u8.ToArray());
            _stream.ReadTimeout = 10000;
            _reader = new StreamReader(_stream, Encoding.UTF8);
            LockedAtStart = Read();
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
    }

    public bool IsLocked()
    {
        _stream.Write(Encoding.ASCII.GetBytes($"{++_asked}\n"));
        return Read();
    }

    private bool Read()
    {
        var text = new StringBuilder();
        while (true)
        {
            string line = _reader.ReadLine() ?? throw new IOException("The Mac stopped answering.");
            if (line == $"=={_asked}") return Parse(text.ToString());
            if (text.Length < 1 << 20) text.Append(line).Append('\n');
        }
    }

    /// <summary>
    /// True only if this user's session is the one on the screen and is marked locked. Anything
    /// unexpected counts as not locked, because the answer decides whether a password gets typed.
    /// </summary>
    public static bool Parse(string output)
    {
        int end = output.IndexOf('\n');
        if (end <= 0) return false;
        string user = output[..end].Trim();
        var line = Regex.Match(output, "\"IOConsoleUsers\"\\s*=\\s*(.*)");
        if (user.Length == 0 || !line.Success) return false;
        foreach (Match session in Regex.Matches(line.Groups[1].Value, @"\{[^{}]*\}"))
        {
            bool Has(string key, string value) => Regex.IsMatch(session.Value, $"\"{key}\"\\s*=\\s*{Regex.Escape(value)}\\s*[,}}]");
            if (Has("kCGSSessionUserNameKey", $"\"{user}\"") && Has("kCGSSessionOnConsoleKey", "Yes") && Has("CGSSessionScreenIsLocked", "Yes"))
                return true;
        }
        return false;
    }

    public void Dispose() => _tunnel.Dispose();
}
