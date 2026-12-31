using System.Text;
using Avalonia.Input;

namespace Porthole.UI;

/// <summary>Turns key events into X11 keysyms, which is what VNC sends.</summary>
public sealed class Keyboard(Action<uint, bool> send)
{
    public const uint Control = 0xFFE3, Alt = 0xFFE9, Delete = 0xFFFF, Tab = 0xFF09, Escape = 0xFF1B, Super = 0xFFEB;
    private const uint AppleOption = 0xFFE7, AppleOptionRight = 0xFFE8; // Apple's server takes an ordinary Alt as Command

    // Remembers what each held key sent, so its release always matches even if Shift changed meanwhile.
    private readonly Dictionary<Key, uint> _held = [];

    /// <summary>Whether the other computer is a Mac too.</summary>
    public bool ToApple { get; set; }

    /// <summary>What Command is to the other computer: its own Command, or the Windows key.</summary>
    public uint Command => ToApple ? Alt : Super;

    private static readonly Dictionary<Key, uint> Special = new()
    {
        [Key.Back] = 0xFF08, [Key.Tab] = Tab, [Key.Return] = 0xFF0D, [Key.Escape] = Escape,
        [Key.Home] = 0xFF50, [Key.Left] = 0xFF51, [Key.Up] = 0xFF52, [Key.Right] = 0xFF53, [Key.Down] = 0xFF54,
        [Key.PageUp] = 0xFF55, [Key.PageDown] = 0xFF56, [Key.End] = 0xFF57,
        [Key.Insert] = 0xFF63, [Key.Delete] = Delete, [Key.Apps] = 0xFF67,
    };

    private uint? Modifier(Key key) => key switch
    {
        Key.LeftShift => 0xFFE1, Key.RightShift => 0xFFE2, Key.LeftCtrl => Control, Key.RightCtrl => 0xFFE4,
        Key.LeftAlt => ToApple ? AppleOption : Alt, Key.RightAlt => ToApple ? AppleOptionRight : 0xFFEA,
        Key.LWin => Command, Key.RWin => ToApple ? 0xFFEAu : 0xFFEC,
        _ => null,
    };

    public void Down(Key key, string? symbol, KeyModifiers mods)
    {
        if (_held.TryGetValue(key, out uint repeat))
        {
            send(repeat, true);
            return;
        }
        if (Modifier(key) is { } modifier) { Press(key, modifier); return; }
        // Caps Lock already shows up in the characters we send, so sending it too would undo it.
        if (key is Key.CapsLock or Key.NumLock) return;
        Match(mods);

        uint? keysym = Special.TryGetValue(key, out uint special) ? special
            : key is >= Key.F1 and <= Key.F24 ? 0xFFBE + (uint)(key - Key.F1)
            : Character(key, symbol, mods);
        if (keysym is not { } k) return;
        if (mods.HasFlag(KeyModifiers.Meta))
        {
            // macOS doesn't always report the release of a key pressed with Command, so don't wait for it.
            send(k, true);
            send(k, false);
        }
        else Press(key, k);
    }

    public void Up(Key key)
    {
        if (_held.Remove(key, out uint keysym)) send(keysym, false);
    }

    public void ReleaseAll()
    {
        foreach (var keysym in _held.Values) send(keysym, false);
        _held.Clear();
    }

    /// <summary>Makes the held modifiers match, for changes that happened while another app had the keyboard.</summary>
    public void Match(KeyModifiers mods)
    {
        void One(KeyModifiers flag, Key left, Key right)
        {
            bool held = _held.ContainsKey(left) || _held.ContainsKey(right);
            if (mods.HasFlag(flag) == held) return;
            if (held) { Up(left); Up(right); }
            else Press(left, Modifier(left)!.Value);
        }
        One(KeyModifiers.Shift, Key.LeftShift, Key.RightShift);
        One(KeyModifiers.Control, Key.LeftCtrl, Key.RightCtrl);
        One(KeyModifiers.Alt, Key.LeftAlt, Key.RightAlt);
        One(KeyModifiers.Meta, Key.LWin, Key.RWin);
    }

    private void Press(Key key, uint keysym)
    {
        _held[key] = keysym;
        send(keysym, true);
    }

    /// <summary>The character a key types. With Control or Command held, the plain one on the key, since those make shortcuts.</summary>
    private static uint? Character(Key key, string? symbol, KeyModifiers mods)
    {
        bool shortcut = (mods & (KeyModifiers.Control | KeyModifiers.Meta)) != 0, shift = mods.HasFlag(KeyModifiers.Shift);
        if (shortcut && key is >= Key.A and <= Key.Z) return (uint)(key - Key.A + (shift ? 'A' : 'a'));
        if (!string.IsNullOrEmpty(symbol) && !char.IsControl(symbol[0]) && Rune.TryGetRuneAt(symbol, 0, out var rune))
            return rune.Value < 0x100 ? (uint)rune.Value : 0x01000000u | (uint)rune.Value;
        if (key is >= Key.A and <= Key.Z) return (uint)(key - Key.A + (shift ? 'A' : 'a'));
        if (key is >= Key.D0 and <= Key.D9) return (uint)(key - Key.D0 + '0');
        if (key is >= Key.NumPad0 and <= Key.NumPad9) return (uint)(key - Key.NumPad0 + '0');
        return key switch
        {
            Key.Space => ' ', Key.OemMinus or Key.Subtract => '-', Key.OemPlus => '=', Key.Add => '+', Key.Multiply => '*', Key.Divide => '/',
            Key.OemOpenBrackets => '[', Key.OemCloseBrackets => ']', Key.OemPipe => '\\', Key.OemSemicolon => ';', Key.OemQuotes => '\'',
            Key.OemComma => ',', Key.OemPeriod or Key.Decimal => '.', Key.OemQuestion => '/', Key.OemTilde => '`',
            _ => (uint?)null,
        };
    }
}
