using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Input;

namespace Porthole.UI;

/// <summary>Turns WPF key events into X11 keysyms, which is what VNC sends.</summary>
public sealed class Keyboard(Action<uint, bool> send)
{
    public const uint Control = 0xFFE3, Alt = 0xFFE9, Delete = 0xFFFF, Tab = 0xFF09, Escape = 0xFF1B, Windows = 0xFFEB;
    private const uint AltGr = 0xFFEA;

    // Remembers what each held key sent, so its release always matches even if Shift changed meanwhile.
    private readonly Dictionary<Key, uint> _held = [];

    private static readonly Dictionary<Key, uint> Special = new()
    {
        [Key.Back] = 0xFF08, [Key.Tab] = Tab, [Key.Return] = 0xFF0D, [Key.Escape] = Escape,
        [Key.Pause] = 0xFF13, [Key.Scroll] = 0xFF14, [Key.PrintScreen] = 0xFF61,
        [Key.Home] = 0xFF50, [Key.Left] = 0xFF51, [Key.Up] = 0xFF52, [Key.Right] = 0xFF53, [Key.Down] = 0xFF54,
        [Key.PageUp] = 0xFF55, [Key.PageDown] = 0xFF56, [Key.End] = 0xFF57,
        [Key.Insert] = 0xFF63, [Key.Delete] = Delete, [Key.Apps] = 0xFF67,
        [Key.LeftShift] = 0xFFE1, [Key.RightShift] = 0xFFE2, [Key.LeftCtrl] = Control, [Key.RightCtrl] = 0xFFE4,
        [Key.LeftAlt] = Alt, [Key.RightAlt] = AltGr, [Key.LWin] = Windows, [Key.RWin] = 0xFFEC,
    };

    public static Key RealKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        Key.DeadCharProcessed => e.DeadCharProcessedKey,
        _ => e.Key,
    };

    public void Down(Key key)
    {
        if (_held.TryGetValue(key, out uint repeat))
        {
            send(repeat, true);
            return;
        }
        // Caps Lock already shows up in the characters we send, so sending it too would undo it.
        if (key is Key.CapsLock or Key.NumLock or Key.None) return;

        if (Special.TryGetValue(key, out uint keysym)) Press(key, keysym);
        else if (key is >= Key.F1 and <= Key.F24) Press(key, 0xFFBE + (uint)(key - Key.F1));
        else Character(key);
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

    private void Press(Key key, uint keysym)
    {
        _held[key] = keysym;
        send(keysym, true);
    }

    private void Character(Key key)
    {
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        // Windows reports AltGr as Ctrl+Alt. If it types a character here, send the plain character
        // without those modifiers, or the remote side would treat it as a shortcut.
        bool altGr = _held.ContainsKey(Key.RightAlt) && _held.ContainsKey(Key.LeftCtrl);
        if (altGr && Translate(vk, altGr: true) is { } composed)
        {
            send(AltGr, false);
            send(Control, false);
            Press(key, composed);
            send(Control, true);
            send(AltGr, true);
        }
        else if (Translate(vk, altGr: false) is { } plain)
        {
            Press(key, plain);
        }
    }

    /// <summary>The character a key types with the current Shift and Caps Lock, ignoring Ctrl and Alt.</summary>
    private static uint? Translate(int vk, bool altGr)
    {
        var state = new byte[256];
        if ((GetKeyState(0x10) & 0x8000) != 0) state[0x10] = 0x80;
        if ((GetKeyState(0x14) & 1) != 0) state[0x14] = 1;
        if ((GetKeyState(0x90) & 1) != 0) state[0x90] = 1;
        if (altGr) state[0x11] = state[0x12] = 0x80;

        var layout = GetKeyboardLayout(0);
        var text = new StringBuilder(8);
        // Flag 4: leave the system's dead-key state alone. Negative means a dead key, still in the buffer.
        int n = ToUnicodeEx((uint)vk, MapVirtualKeyEx((uint)vk, 0, layout), state, text, text.Capacity, 4, layout);
        if (n == 0 || text.Length == 0 || char.IsControl(text[0])) return null;

        int rune = char.IsHighSurrogate(text[0]) && text.Length > 1 ? char.ConvertToUtf32(text[0], text[1]) : text[0];
        return rune < 0x100 ? (uint)rune : 0x01000000u | (uint)rune;
    }

    [DllImport("user32.dll")] private static extern short GetKeyState(int vk);
    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint MapVirtualKeyEx(uint code, uint type, IntPtr layout);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder text, int size, uint flags, IntPtr layout);
}
