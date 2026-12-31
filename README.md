# Porthole

A small remote desktop viewer (VNC), SSH terminal and SFTP/FTP client for Windows and Mac. Free, no accounts, no packages to install.

- Save connections and sign in automatically, with passwords encrypted for your Windows or Mac account
- One entry per computer, with a button for each way to connect: Screen, Terminal, Files, FTP
- Scan your network for VNC, SSH and FTP servers when it opens, and save one with a click on its star
- Fit to window, actual size and full screen
- Encrypt the whole session with SSH
- Copy files both ways by dragging them
- Optional clipboard sharing, view-only mode, Ctrl+Alt+Del and other key combos

![The home window, with a button for each way to connect](docs/home.png)

![A terminal with the computer's files on the left](docs/terminal.png)

## Get it

**Windows** (64-bit Windows 10 1809 or later, or 11): download `Porthole-Setup.exe` from the
[latest release](https://github.com/jordancole18/porthole/releases/latest) and open it. It needs no administrator rights.
`Porthole-portable.exe` is the same app without installing. Windows may warn that the publisher is unknown, because the
app isn't signed.

**Mac** (macOS 12 or later): download the disk image from the
[latest release](https://github.com/jordancole18/porthole/releases/latest), open it, and drag Porthole into Applications.
Take `Porthole-Mac-Apple-silicon.dmg` for a Mac with an M-series chip, or `Porthole-Mac-Intel.dmg` for an older one
(Apple menu > About This Mac says which). The app isn't signed with an Apple developer account, so the first time macOS says it can't
check it. Choose **Done**, then go to System Settings > Privacy & Security, scroll down and click **Open Anyway**. When macOS
asks whether Porthole may find devices on your network, allow it and click **Scan** again; without it, it can't scan or connect.

It follows the system's light or dark setting unless you choose one in the settings at the top right of the home window.

## Ways to connect

| Type | Uses | What you get |
|---|---|---|
| Screen | VNC, port 5900 | See and control the screen |
| Terminal | SSH, port 22 | A command line, with the computer's files on the left |
| Files | SFTP, port 22 | Copy, rename and delete files |
| FTP | FTP, port 21 | The same, for servers that only offer FTP |

Pick a type under the address box, or paste a link such as `ssh://jamie@server:2222`. **⋯ > Add** gives a saved computer
another way to connect, starting with the login it already has. A Mac needs **Remote Login** for Terminal and Files.

**Terminal:** Ctrl+C copies if text is selected and otherwise interrupts; Ctrl+V pastes; Ctrl and the mouse wheel changes
the text size; Shift+Page Up looks back. **Files** in the toolbar hides the file list. Programs don't get mouse clicks.
A key with a passphrase works if you choose it under Edit.

**FTP** is encrypted whenever the server offers it. If it doesn't, Porthole warns you before sending your password.

## Connecting to a screen

Type an address and press Enter: `mypc`, `192.168.1.20`, `mypc:5901`, or the VNC display form `mypc:1`
(same as port 5901). The port is 5900 if you leave it out.

Supported logins: none, VNC password, Mac account (Apple Remote Desktop), and certificate-based encryption
(VeNCrypt X509, used by newer Raspberry Pi and some Linux servers).

**RealVNC Server** uses its own login method by default. In its options, set Authentication to "VNC password"
and Encryption to "Prefer off" so other viewers can connect.

**Security:** most VNC servers don't encrypt the session. The toolbar says "Not encrypted" when that's the case.
Use those only on a network you trust, through a VPN, or with SSH encryption turned on.

## Encrypt with SSH

Click **Not encrypted** in the session toolbar and turn on **Encrypt with SSH**, or turn on **Encrypt with SSH** when editing a saved connection. The other computer
needs an SSH server: on a Mac, turn on **Remote Login** in System Settings > General > Sharing.

- Porthole runs the OpenSSH client that comes with Windows and macOS, and opens no ports on your computer.
- The first time, it shows the computer's key fingerprint and asks whether to trust it. If the key changes later, it warns
  you. To check a Mac's fingerprint, run `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` on it.
- SSH uses the same login as the screen unless you set another. SSH keys in your `.ssh` folder work if they have no passphrase.
- If SSH can't connect, Porthole says so. It never falls back to an unencrypted connection.

## Files

Files are always copied over SSH, so this needs Remote Login too, even when the session isn't encrypted.

- **To send:** drop files or folders on the remote screen. They land on its desktop.
- **To fetch:** click **Files**, then drag files out to a folder (Windows only), or use **Save to Downloads**.
- Nothing is ever replaced; a copy with the same name gets a number.
- macOS keeps Desktop, Documents and Downloads closed to SSH until you turn on **Allow full disk access for remote users**
  (the ⓘ next to Remote Login). Until then, dropped files go in a `Porthole` folder in your Mac home folder.

## If it feels slow

**Picture** in the toolbar has the settings below. The toolbar also shows updates per second, data rate, and either "live" (a Mac is streaming changes) or how long the
server took to answer.

- **Faster** (on by default) uses 16-bit colour, which is less than half the data. A Mac reconnects when you change it.
- **Resolution** (Macs only) has the Mac shrink its picture before sending it. The choices fit the Mac's own screen, and
  always include exactly half, which scales most cleanly. It doesn't change the Mac's own display.

A Mac streams faster once its scaling has been changed and changed back, so Porthole does that by itself a few
seconds after connecting. The picture may pause for a moment.

## Signing in

Porthole asks once, then signs in by itself. A login that stops working is asked for again. That only covers screen
sharing; a locked Mac still wants its password.

**Unlock a locked Mac** (on by default, under Edit) types the saved password for you when you connect. It needs Remote
Login on the Mac, and the Mac's SSH key to have been accepted once by turning on **Encrypt with SSH**. Porthole asks the Mac
whether that account's screen is locked and types only if it is, once per connection. The Mac's own display is then
unlocked too, for anyone near it. **Keys > Type my password** does the same by hand.

## Copy and paste with a Mac

Turn on **Clipboard** in the session toolbar. On a Windows PC, the left Alt key is the Mac's Command key, so Alt+C copies on the
Mac and Alt+V pastes there.

## On a Mac

The Mac app does the same as the Windows one, with these differences:

- **Keys:** connected to another Mac, Command and Option are themselves. Connected to anything else, Command is the Windows
  key. Shortcuts that macOS keeps, such as Command+Tab, are under **Keys**.
- **Terminal:** Command+C and Command+V copy and paste, and Command with + or - changes the text size. Ctrl+C always interrupts.
- **Files:** drop files in to send them. To fetch, use **Save to Downloads**, or right-click and choose **Save to**; dragging
  them out isn't possible yet.
- **Full screen:** move the mouse to the top for the toolbar.
- Passwords are encrypted with a key in your Keychain. macOS may ask about it after an update.

## Limits

On Windows:


- The Windows key and Alt+Tab act on this PC; use **Keys** to send them to the remote one. F11 is also kept.

On both:

- No sound. The clipboard carries text only, and with servers other than Macs, only
  Western European characters.
- The scan checks IPv4 ports 5900 to 5903, 22 and 21. Servers on other ports can be added by hand.

## Build and test

Needs the .NET 8 SDK. The Windows app is in `src`, and the Mac app in `mac`, which shares everything but the windows.

    dotnet run --project tests            protocol, scanner and storage tests
    dotnet run --project tests -- window  input test on a real window
    dotnet run --project tests -- ssh     the SSH tunnel, using Windows' ssh.exe
    dotnet run --project tests -- terminal    what the terminal shows, and one over ssh.exe
    dotnet run --project tests -- ftp     FTP, and changing files over FTP and SFTP
    dotnet run --project tests -- ways    home, terminal and file windows
    dotnet run --project tests -- files   file copying (needs Git for Windows)
    dotnet run --project tests -c Release -- bench   decoder speed
    dotnet run --project tests -- serve   pretend desktop on 127.0.0.1:5900, password "secret"
    dotnet run --project tests -- tour FOLDER   save a picture of every screen
    dotnet run --project mac/uitests -- FOLDER   use the Mac app's windows and save pictures of them (works on Windows too)
    dotnet run --project mac/tests        the protocol tests on a Mac; also takes ssh, terminal and ftp
    packaging/mac/build.sh arm64 1.1.0 Porthole.dmg   the Mac disk image, on a Mac
    dotnet publish src -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o dist

To publish a release, push a tag: `git tag v1.1.0`, then `git push origin v1.1.0`. GitHub runs the tests, builds both apps and
publishes them.

Saved connections are in `%APPDATA%\Porthole\connections.json`, or `~/Library/Application Support/Porthole/connections.json` on a Mac. Set `PORTHOLE_DATA` to use another folder.

## Credits

Apple's push and scaling messages follow the notes in [remotex](https://github.com/andrewtheguy/remotex).
