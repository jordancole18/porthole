using System.Windows;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>
/// Signs in for the terminal and file windows: uses the saved login, asks when there isn't one or it's
/// refused, and saves what worked. The Open methods are for other threads.
/// </summary>
public sealed class Login(ConnectionStore store, Connection connection, Window window)
{
    private string _user = connection.Username, _password = ConnectionStore.Unprotect(connection.EncryptedPassword);
    private bool _save, _usedPassword, _closed;
    private string? _problem;

    /// <summary>Call when the window closes, so nothing more is asked.</summary>
    public void Close() => _closed = true;

    /// <summary>Takes up details that were edited.</summary>
    public void Reload()
    {
        _user = connection.Username;
        _password = ConnectionStore.Unprotect(connection.EncryptedPassword);
        _problem = null;
    }

    public (SshTunnel, PseudoConsole) OpenTerminal(int columns, int rows) => Try(() =>
    {
        var tunnel = Tunnel();
        try { return (tunnel, tunnel.OpenTerminal(columns, rows)); }
        catch { tunnel.Dispose(); throw; }
    });

    public IRemoteFiles OpenFiles() => Try<IRemoteFiles>(() => connection.Type == ConnectionType.Ftp
        ? new Ftp(connection.Host, connection.Port, OnWindow(() => Get(true)) ?? throw new OperationCanceledException(), f => OnWindow(() => TrustFtp(f)))
        : new Sftp(Tunnel()));

    private T Try<T>(Func<T> open)
    {
        while (true)
        {
            _usedPassword = false;
            try
            {
                T result = open();
                OnWindow(() => { Saved(); return true; });
                return result;
            }
            catch (Exception e) when (e is SshAuthException or FtpAuthException)
            {
                if (_closed) throw new OperationCanceledException();
                if (!_usedPassword)
                    throw new RfbException($"{connection.Host} only accepts key files, and none of yours worked for \"{_user}\". Choose one under Edit details.");
                _problem = e.Message;
                _password = "";
            }
        }
    }

    private T OnWindow<T>(Func<T> ask) => window.Dispatcher.Invoke(ask);

    private SshTunnel Tunnel() => new(connection.Host, connection.Port, null, store.KnownHosts)
    {
        KeyFile = connection.KeyFile,
        GetLogin = needPassword => OnWindow(() => Get(needPassword)),
        TrustHost = (fingerprint, changed) => OnWindow(() => TrustSsh(fingerprint, changed)),
        AskOther = question => OnWindow(() => Other(question)),
    };

    private Credentials? Get(bool needPassword)
    {
        if (_closed) return null;
        if (_user.Length == 0 || needPassword && _password.Length == 0)
        {
            var dialog = new SignInWindow(connection.DisplayName, true, _user, problem: _problem,
                note: connection.Type == ConnectionType.Ftp || needPassword ? null : "Leave the password empty if you sign in with a key.") { Owner = window };
            if (dialog.ShowDialog() != true || dialog.Username.Length == 0) return null;
            (_user, _password, _save) = (dialog.Username, dialog.Password, dialog.Remember);
        }
        _usedPassword |= needPassword;
        return new Credentials(_user, _password);
    }

    private string? Other(string question)
    {
        if (_closed) return null;
        var dialog = new SignInWindow(connection.DisplayName, false, "", note: question.Trim().TrimEnd(':'), once: true) { Owner = window };
        return dialog.ShowDialog() == true ? dialog.Password : null;
    }

    private bool TrustSsh(string fingerprint, bool changed) => !_closed && (changed
        ? Ask.Confirm(window, "This computer's key has changed",
            "It may have been reinstalled, or someone could be intercepting the connection. Only continue if you know why it changed.",
            "Trust the new key", danger: true, fingerprint)
        : Ask.Confirm(window, "First time connecting with SSH",
            "Porthole hasn't used SSH with this computer before. If you want to be sure it's the right one, compare this fingerprint with the one it shows.",
            "Trust and connect", code: fingerprint));

    private bool TrustFtp(string? fingerprint)
    {
        if (_closed) return false;
        string wanted = fingerprint ?? "none";
        if (connection.Fingerprint == wanted) return true;
        bool ok = fingerprint == null
            ? Ask.Confirm(window, connection.Fingerprint.Length > 0 ? "This server has stopped encrypting" : "This server doesn't encrypt",
                "Your password and files could be read by others on the network. If the server also offers SFTP, use that instead.",
                "Connect anyway", danger: true)
            : Ask.Confirm(window, connection.Fingerprint.Length > 0 ? "This server's certificate has changed" : "Windows doesn't know this server's certificate",
                "That's normal for a server that made its own. If you want to be sure it's the right one, compare this fingerprint with the server's.",
                "Trust and connect", danger: connection.Fingerprint.Length > 0, code: fingerprint);
        if (ok) connection.Fingerprint = wanted;
        return ok;
    }

    private void Saved()
    {
        _problem = null;
        if (_closed) return;
        if (_save)
        {
            connection.Username = _user;
            connection.EncryptedPassword = ConnectionStore.Protect(_password);
        }
        connection.LastUsed = DateTime.Now;
        // Another way into a computer that's already saved is worth keeping too.
        if (_save || store.Contains(connection) || store.Items.Any(c => c.SameComputer(connection))) store.Upsert(connection);
        _save = false;
    }
}
