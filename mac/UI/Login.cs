using Avalonia.Controls;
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
        ? new Ftp(connection.Host, connection.Port, Ui.Call(() => Get(true)) ?? throw new OperationCanceledException(), f => Ui.Call(() => TrustFtp(f)))
        : new Sftp(Tunnel()));

    private T Try<T>(Func<T> open)
    {
        while (true)
        {
            _usedPassword = false;
            try
            {
                T result = open();
                Ui.Call(() => { Saved(); return Task.FromResult(true); });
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

    private SshTunnel Tunnel() => new(connection.Host, connection.Port, null, store.KnownHosts)
    {
        KeyFile = connection.KeyFile,
        GetLogin = needPassword => Ui.Call(() => Get(needPassword)),
        TrustHost = (fingerprint, changed) => Ui.Call(async () => !_closed && await TrustSsh(window, fingerprint, changed)),
        AskOther = question => Ui.Call(() => Other(question)),
    };

    private async Task<Credentials?> Get(bool needPassword)
    {
        if (_closed) return null;
        if (_user.Length == 0 || needPassword && _password.Length == 0)
        {
            var dialog = new SignInWindow(connection.DisplayName, true, _user, problem: _problem,
                note: connection.Type == ConnectionType.Ftp || needPassword ? null : "Leave the password empty if you sign in with a key.");
            if (!await dialog.ShowDialog<bool>(window) || dialog.Username.Length == 0) return null;
            (_user, _password, _save) = (dialog.Username, dialog.Password, dialog.Remember);
        }
        _usedPassword |= needPassword;
        return new Credentials(_user, _password);
    }

    private async Task<string?> Other(string question)
    {
        if (_closed) return null;
        var dialog = new SignInWindow(connection.DisplayName, false, "", note: question.Trim().TrimEnd(':'), once: true);
        return await dialog.ShowDialog<bool>(window) ? dialog.Password : null;
    }

    public static Task<bool> TrustSsh(Window window, string fingerprint, bool changed) => changed
        ? Ask.Confirm(window, "This computer's key has changed",
            "It may have been reinstalled, or someone could be intercepting the connection. Only continue if you know why it changed.",
            "Trust the new key", danger: true, fingerprint)
        : Ask.Confirm(window, "First time connecting with SSH",
            "Porthole hasn't used SSH with this computer before. If you want to be sure it's the right one, compare this fingerprint with the one it shows.",
            "Trust and connect", code: fingerprint);

    private async Task<bool> TrustFtp(string? fingerprint)
    {
        if (_closed) return false;
        string wanted = fingerprint ?? "none";
        if (connection.Fingerprint == wanted) return true;
        bool ok = fingerprint == null
            ? await Ask.Confirm(window, connection.Fingerprint.Length > 0 ? "This server has stopped encrypting" : "This server doesn't encrypt",
                "Your password and files could be read by others on the network. If the server also offers SFTP, use that instead.",
                "Connect anyway", danger: true)
            : await Ask.Confirm(window, connection.Fingerprint.Length > 0 ? "This server's certificate has changed" : "This Mac doesn't know the server's certificate",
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
            try { connection.EncryptedPassword = ConnectionStore.Protect(_password); }
            catch (IOException) { } // the Keychain said no, so it'll be asked for next time
        }
        connection.LastUsed = DateTime.Now;
        // Another way into a computer that's already saved is worth keeping too.
        if (_save || store.Contains(connection) || store.Items.Any(c => c.SameComputer(connection))) store.Upsert(connection);
        _save = false;
    }
}
