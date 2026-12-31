using System.Globalization;
using System.Text;

namespace Porthole.Data;

/// <summary>Colours are -1 for the default, 0-255 from the palette, or 0x1000000 plus RGB.</summary>
public struct Cell
{
    public int Rune; // 0 is blank; -1 is the right half of the wide character before it
    public int Fore, Back;
    public CellStyle Style;
    public static readonly Cell Blank = new() { Fore = -1, Back = -1 };
}

[Flags]
public enum CellStyle : byte { Bold = 1, Dim = 2, Italic = 4, Underline = 8, Inverse = 16, Hidden = 32, Strike = 64 }

public sealed class TerminalLine(int width, Cell fill)
{
    public Cell[] Cells = NewCells(width, fill);
    /// <summary>The text carries on in the next line because it didn't fit.</summary>
    public bool Wrapped;
    /// <summary>Goes up with every change, so the view knows what to redraw.</summary>
    public int Version;

    private static Cell[] NewCells(int width, Cell fill)
    {
        var cells = new Cell[width];
        Array.Fill(cells, fill);
        return cells;
    }

    public void Resize(int width)
    {
        int old = Cells.Length;
        if (old == width) return;
        Array.Resize(ref Cells, width);
        if (width > old) Array.Fill(Cells, Cell.Blank, old, width - old);
        Version++;
    }

    public string Text(int from = 0, int to = int.MaxValue)
    {
        var text = new StringBuilder();
        for (int i = Math.Max(0, from); i < Math.Min(to, Cells.Length); i++)
            if (Cells[i].Rune >= 0) text.Append(Cells[i].Rune == 0 ? " " : new Rune(Cells[i].Rune).ToString());
        return text.ToString();
    }
}

/// <summary>What a terminal shows: takes the bytes a program prints and keeps the resulting text and colours.</summary>
public sealed class TerminalScreen
{
    private const int MaxHistory = 10000;
    private readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _args = new();
    private enum State { Text, Escape, Csi, Osc, OscEscape, Ignore, IgnoreEscape, Charset }
    private State _state;
    private char _highSurrogate;
    private List<TerminalLine> _lines = [], _other = [];
    private Cell _pen = Cell.Blank;
    private bool _wrapNext, _autoWrap = true, _lineDrawing, _insert, _origin;
    private int _top, _bottom, _savedX, _savedY, _lastRune;
    private Cell _savedPen = Cell.Blank;
    private bool[] _tabs = [];

    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public int CursorX { get; private set; }
    public int CursorY { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    /// <summary>A full-screen program, such as an editor, is showing its own page.</summary>
    public bool Alternate { get; private set; }
    public bool BracketedPaste { get; private set; }
    public string Title { get; private set; } = "";
    public List<TerminalLine> History { get; } = [];
    /// <summary>How many lines have been dropped from the start of the history.</summary>
    public long Dropped { get; private set; }

    /// <summary>Something to send back, because the program asked.</summary>
    public event Action<string>? Reply;
    public event Action? Bell;

    public TerminalScreen(int columns, int rows)
    {
        (Columns, Rows) = (columns, rows);
        Reset();
    }

    /// <summary>A line by position, counting the history first.</summary>
    public TerminalLine LineAt(int index) => index < History.Count ? History[index] : _lines[index - History.Count];
    public int LineCount => History.Count + Rows;
    private TerminalLine Current => _lines[CursorY];
    private Cell Empty => Cell.Blank with { Back = _pen.Back };

    private void Reset()
    {
        _lines = NewPage();
        _other = NewPage();
        _pen = _savedPen = Cell.Blank;
        CursorX = CursorY = _savedX = _savedY = _top = 0;
        _bottom = Rows - 1;
        _wrapNext = _lineDrawing = _insert = _origin = Alternate = BracketedPaste = false;
        CursorVisible = _autoWrap = true;
        ResetTabs();
    }

    private List<TerminalLine> NewPage() => Enumerable.Range(0, Rows).Select(_ => new TerminalLine(Columns, Cell.Blank)).ToList();
    private void ResetTabs() => _tabs = Enumerable.Range(0, Columns).Select(i => i % 8 == 0).ToArray();

    public void Resize(int columns, int rows)
    {
        if (columns < 2 || rows < 1 || columns == Columns && rows == Rows) return;
        Columns = columns;
        foreach (var l in _lines.Concat(_other)) l.Resize(columns);
        // Losing rows: take blank ones off the bottom first, then move the top ones into the history.
        while (_lines.Count > rows)
        {
            if (CursorY < _lines.Count - 1 && _lines[^1].Text().Trim().Length == 0) _lines.RemoveAt(_lines.Count - 1);
            else
            {
                if (!Alternate) Remember(_lines[0]);
                _lines.RemoveAt(0);
                CursorY = Math.Max(0, CursorY - 1);
            }
        }
        while (_lines.Count < rows) _lines.Add(new TerminalLine(columns, Cell.Blank));
        while (_other.Count > rows) _other.RemoveAt(_other.Count - 1);
        while (_other.Count < rows) _other.Add(new TerminalLine(columns, Cell.Blank));
        Rows = rows;
        _top = 0;
        _bottom = rows - 1;
        CursorX = Math.Min(CursorX, columns - 1);
        CursorY = Math.Min(CursorY, rows - 1);
        _wrapNext = false;
        ResetTabs();
    }

    private void Remember(TerminalLine line)
    {
        History.Add(line);
        if (History.Count <= MaxHistory) return;
        History.RemoveRange(0, 1000);
        Dropped += 1000;
    }

    public void Feed(byte[] data)
    {
        var chars = new char[_utf8.GetCharCount(data, 0, data.Length)];
        int n = _utf8.GetChars(data, 0, data.Length, chars, 0);
        for (int i = 0; i < n; i++) Take(chars[i]);
    }

    private void Take(char c)
    {
        if (c is '\x18' or '\x1a') { _state = State.Text; return; }
        switch (_state)
        {
            case State.Text:
                if (c == '\x1b') _state = State.Escape;
                else if (c < ' ' || c == '\x7f') Control(c);
                else if (char.IsHighSurrogate(c)) _highSurrogate = c;
                else if (char.IsLowSurrogate(c))
                {
                    if (_highSurrogate != 0) Put(char.ConvertToUtf32(_highSurrogate, c));
                    _highSurrogate = '\0';
                }
                else Put(_lineDrawing && c is >= '`' and <= '~' ? "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·"[c - '`'] : c);
                break;
            case State.Escape:
                _args.Clear();
                _state = State.Text;
                switch (c)
                {
                    case '[': _state = State.Csi; break;
                    case ']': _state = State.Osc; break;
                    case 'P' or 'X' or '^' or '_': _state = State.Ignore; break;
                    case '(' or ')' or '*' or '+' or '#' or '%' or ' ': _args.Append(c); _state = State.Charset; break;
                    case '7': SaveCursor(); break;
                    case '8': RestoreCursor(); break;
                    case 'D': LineFeed(); break;
                    case 'E': CursorX = 0; LineFeed(); break;
                    case 'M': ReverseLineFeed(); break;
                    case 'H': _tabs[CursorX] = true; break;
                    case 'c': Reset(); break;
                }
                break;
            case State.Charset:
                if (_args[0] == '(') _lineDrawing = c == '0';
                _state = State.Text;
                break;
            case State.Csi:
                if (c == '\x1b') { _state = State.Escape; break; }
                if (c < ' ') { Control(c); break; }
                if (c is >= '@' and <= '~') { _state = State.Text; Csi(c); break; }
                if (_args.Length < 256) _args.Append(c);
                break;
            case State.Osc:
                if (c == '\x07') { Osc(); _state = State.Text; }
                else if (c == '\x1b') _state = State.OscEscape;
                else if (_args.Length < 4096) _args.Append(c);
                break;
            case State.OscEscape:
                Osc();
                _state = State.Text;
                if (c != '\\') { _state = State.Escape; Take(c); }
                break;
            case State.Ignore:
                if (c == '\x1b') _state = State.IgnoreEscape;
                break;
            case State.IgnoreEscape:
                _state = c == '\\' ? State.Text : State.Ignore;
                break;
        }
    }

    private void Osc()
    {
        string text = _args.ToString();
        if (text.StartsWith("0;") || text.StartsWith("2;")) Title = new string(text[2..].Where(c => !char.IsControl(c)).Take(200).ToArray());
    }

    private void Control(char c)
    {
        switch (c)
        {
            case '\a': Bell?.Invoke(); break;
            case '\b': if (CursorX > 0) CursorX--; _wrapNext = false; break;
            case '\t':
                do CursorX = Math.Min(CursorX + 1, Columns - 1); while (CursorX < Columns - 1 && !_tabs[CursorX]);
                _wrapNext = false;
                break;
            case '\n' or '\v' or '\f': LineFeed(); break;
            case '\r': CursorX = 0; _wrapNext = false; break;
        }
    }

    private void Put(int rune)
    {
        int width = WidthOf(rune);
        if (width == 0) { Combine(rune); return; }
        _lastRune = rune;
        if (_wrapNext || CursorX + width > Columns)
        {
            if (_autoWrap)
            {
                Current.Wrapped = true;
                CursorX = 0;
                LineFeed();
            }
            else CursorX = Columns - width;
        }
        _wrapNext = false;
        var line = Current;
        if (_insert) Shift(line, CursorX, width);
        Break(line, CursorX);
        Break(line, CursorX + width);
        line.Cells[CursorX] = _pen with { Rune = rune };
        if (width == 2) line.Cells[CursorX + 1] = _pen with { Rune = -1 };
        line.Version++;
        CursorX += width;
        if (CursorX < Columns) return;
        CursorX = Columns - 1;
        _wrapNext = true;
    }

    /// <summary>Clears a wide character that's about to be cut in half at this position.</summary>
    private static void Break(TerminalLine line, int x)
    {
        if (x <= 0 || x >= line.Cells.Length || line.Cells[x].Rune != -1) return;
        line.Cells[x].Rune = 0;
        line.Cells[x - 1].Rune = 0;
    }

    /// <summary>Joins an accent to the letter before it. Macs send file names this way.</summary>
    private void Combine(int rune)
    {
        int x = _wrapNext ? CursorX : CursorX - 1;
        if (x > 0 && Current.Cells[x].Rune == -1) x--;
        if (x < 0 || Current.Cells[x].Rune <= 0) return;
        string joined = (new Rune(Current.Cells[x].Rune).ToString() + new Rune(rune)).Normalize();
        if (Rune.TryGetRuneAt(joined, 0, out var one) && one.Utf16SequenceLength == joined.Length)
        {
            Current.Cells[x].Rune = one.Value;
            Current.Version++;
        }
    }

    private static int WidthOf(int r)
    {
        if (r < 0x300) return 1;
        if (r is >= 0x200B and <= 0x200F or 0x2060 or 0xFEFF or >= 0xFE00 and <= 0xFE0F) return 0;
        if (r is >= 0xD800 and <= 0xDFFF) return 1;
        var category = Rune.GetUnicodeCategory(new Rune(r));
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark) return 0;
        return r is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3
            or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE6F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6
            or >= 0x1F300 and <= 0x1F64F or >= 0x1F680 and <= 0x1F6FF or >= 0x1F900 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD
            or 0x231A or 0x231B or 0x23E9 or 0x23EA or 0x23EB or 0x23EC or 0x23F0 or 0x23F3 or 0x25FD or 0x25FE or 0x2614 or 0x2615
            or 0x26A1 or 0x2705 or 0x274C or 0x274E or 0x2753 or 0x2754 or 0x2755 or 0x2757 or 0x2795 or 0x2796 or 0x2797 or 0x2B50 or 0x2B55 ? 2 : 1;
    }

    // ---- Moving lines ----------------------------------------------------------------------

    private void LineFeed()
    {
        _wrapNext = false;
        if (CursorY == _bottom) ScrollUp(_top, _bottom, 1);
        else if (CursorY < Rows - 1) CursorY++;
    }

    private void ReverseLineFeed()
    {
        _wrapNext = false;
        if (CursorY == _top) ScrollDown(_top, _bottom, 1);
        else if (CursorY > 0) CursorY--;
    }

    private void ScrollUp(int top, int bottom, int count)
    {
        for (int i = Math.Min(count, bottom - top + 1); i > 0; i--)
        {
            if (top == 0 && !Alternate) Remember(_lines[0]);
            _lines.RemoveAt(top);
            _lines.Insert(bottom, new TerminalLine(Columns, Empty));
        }
    }

    private void ScrollDown(int top, int bottom, int count)
    {
        for (int i = Math.Min(count, bottom - top + 1); i > 0; i--)
        {
            _lines.RemoveAt(bottom);
            _lines.Insert(top, new TerminalLine(Columns, Empty));
        }
    }

    private void Shift(TerminalLine line, int x, int count)
    {
        count = Math.Min(count, Columns - x);
        Array.Copy(line.Cells, x, line.Cells, x + count, Columns - x - count);
        Array.Fill(line.Cells, Empty, x, count);
        if (line.Cells[^1] is { Rune: > 0 } last && WidthOf(last.Rune) == 2) line.Cells[^1].Rune = 0;
        line.Version++;
    }

    private void Erase(TerminalLine line, int from, int to)
    {
        to = Math.Min(to, Columns);
        if (from >= to) return;
        Break(line, from);
        Break(line, to);
        Array.Fill(line.Cells, Empty, from, to - from);
        if (to == Columns) line.Wrapped = false;
        line.Version++;
    }

    private void SaveCursor() => (_savedX, _savedY, _savedPen) = (CursorX, CursorY, _pen);

    private void RestoreCursor()
    {
        (CursorX, CursorY, _pen) = (Math.Min(_savedX, Columns - 1), Math.Min(_savedY, Rows - 1), _savedPen);
        _wrapNext = false;
    }

    // ---- Commands --------------------------------------------------------------------------

    private void Csi(char command)
    {
        string text = _args.ToString();
        char prefix = text.Length > 0 && text[0] is '?' or '>' or '=' or '<' ? text[0] : '\0';
        if (text.Length > 0 && text[^1] is >= ' ' and <= '/') return; // cursor shapes and other extras
        // Colons separate the parts of one setting, as in 38:2::r:g:b; the ones that matter are read the same way.
        int[] p = (prefix != 0 ? text[1..] : text).Replace("::", ":").Split(';', ':')
            .Select(s => int.TryParse(s, out int v) ? Math.Min(v, 65535) : 0).ToArray();
        int Arg(int i, int missing = 1) => i < p.Length && p[i] > 0 ? p[i] : missing;

        if (prefix == '?')
        {
            if (command is 'h' or 'l') foreach (int mode in p) PrivateMode(mode, command == 'h');
            return;
        }
        if (prefix != 0)
        {
            if (prefix == '>' && command == 'c') Reply?.Invoke("\x1b[>0;10;1c");
            return;
        }
        var line = Current;
        int x = CursorX, y = CursorY;
        bool moved = true;
        switch (command)
        {
            case 'A': y = Math.Max(y >= _top ? _top : 0, y - Arg(0)); break;
            case 'B' or 'e': y = Math.Min(y <= _bottom ? _bottom : Rows - 1, y + Arg(0)); break;
            case 'C' or 'a': x += Arg(0); break;
            case 'D': x -= Arg(0); break;
            case 'E': (x, y) = (0, y + Arg(0)); break;
            case 'F': (x, y) = (0, y - Arg(0)); break;
            case 'G' or '`': x = Arg(0) - 1; break;
            case 'd': y = Arg(0) - 1 + (_origin ? _top : 0); break;
            case 'H' or 'f': (x, y) = (Arg(1) - 1, Arg(0) - 1 + (_origin ? _top : 0)); break;
            default: moved = false; break;
        }
        if (moved)
        {
            (CursorX, CursorY) = (Math.Clamp(x, 0, Columns - 1), Math.Clamp(y, 0, Rows - 1));
            _wrapNext = false;
            return;
        }
        switch (command)
        {
            case 'J':
                switch (p[0])
                {
                    case 0:
                        Erase(line, x, Columns);
                        for (int i = y + 1; i < Rows; i++) Erase(_lines[i], 0, Columns);
                        break;
                    case 1:
                        Erase(line, 0, x + 1);
                        for (int i = 0; i < y; i++) Erase(_lines[i], 0, Columns);
                        break;
                    case 2: foreach (var l in _lines) Erase(l, 0, Columns); break;
                    case 3: Dropped += History.Count; History.Clear(); break;
                }
                break;
            case 'K': Erase(line, p[0] == 0 ? x : 0, p[0] == 1 ? x + 1 : Columns); break;
            case 'X': Erase(line, x, x + Arg(0)); break;
            case '@': Break(line, x); Shift(line, x, Arg(0)); break;
            case 'P':
                int gone = Math.Min(Arg(0), Columns - x);
                Break(line, x);
                Break(line, x + gone);
                Array.Copy(line.Cells, x + gone, line.Cells, x, Columns - x - gone);
                Array.Fill(line.Cells, Empty, Columns - gone, gone);
                line.Version++;
                break;
            case 'L': if (y >= _top && y <= _bottom) ScrollDown(y, _bottom, Arg(0)); break;
            case 'M':
                for (int i = Math.Min(Arg(0), _bottom - y + 1); i > 0 && y >= _top; i--)
                {
                    _lines.RemoveAt(y);
                    _lines.Insert(_bottom, new TerminalLine(Columns, Empty));
                }
                break;
            case 'S': ScrollUp(_top, _bottom, Arg(0)); break;
            case 'T': ScrollDown(_top, _bottom, Arg(0)); break;
            case 'b': for (int i = Math.Min(Arg(0), Columns * Rows); i > 0 && _lastRune > 0; i--) Put(_lastRune); break;
            case 'g': if (p[0] == 3) Array.Clear(_tabs); else _tabs[x] = false; break;
            case 'h': if (p[0] == 4) _insert = true; break;
            case 'l': if (p[0] == 4) _insert = false; break;
            case 'm': Pen(p); break;
            case 'n':
                if (p[0] == 5) Reply?.Invoke("\x1b[0n");
                if (p[0] == 6) Reply?.Invoke($"\x1b[{y + 1};{x + 1}R");
                break;
            case 'c': Reply?.Invoke("\x1b[?62;22c"); break;
            case 'r':
                int top = Arg(0) - 1, bottom = Math.Min(Arg(1, Rows), Rows) - 1;
                if (top >= bottom) break;
                (_top, _bottom, CursorX, CursorY, _wrapNext) = (top, bottom, 0, _origin ? top : 0, false);
                break;
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
        }
    }

    private void PrivateMode(int mode, bool on)
    {
        switch (mode)
        {
            case 6: _origin = on; (CursorX, CursorY) = (0, on ? _top : 0); break;
            case 7: _autoWrap = on; break;
            case 25: CursorVisible = on; break;
            case 47 or 1047 or 1049:
                if (on == Alternate) break;
                if (on) SaveCursor();
                (_lines, _other) = (_other, _lines);
                Alternate = on;
                if (on) foreach (var l in _lines) Erase(l, 0, Columns);
                else RestoreCursor();
                (_top, _bottom) = (0, Rows - 1);
                break;
            case 2004: BracketedPaste = on; break;
        }
    }

    private void Pen(int[] p)
    {
        for (int i = 0; i < p.Length; i++)
        {
            switch (p[i])
            {
                case 0: _pen = Cell.Blank; break;
                case 1: _pen.Style |= CellStyle.Bold; break;
                case 2: _pen.Style |= CellStyle.Dim; break;
                case 3: _pen.Style |= CellStyle.Italic; break;
                case 4: _pen.Style |= CellStyle.Underline; break;
                case 7: _pen.Style |= CellStyle.Inverse; break;
                case 8: _pen.Style |= CellStyle.Hidden; break;
                case 9: _pen.Style |= CellStyle.Strike; break;
                case 21: _pen.Style |= CellStyle.Underline; break;
                case 22: _pen.Style &= ~(CellStyle.Bold | CellStyle.Dim); break;
                case 23: _pen.Style &= ~CellStyle.Italic; break;
                case 24: _pen.Style &= ~CellStyle.Underline; break;
                case 27: _pen.Style &= ~CellStyle.Inverse; break;
                case 28: _pen.Style &= ~CellStyle.Hidden; break;
                case 29: _pen.Style &= ~CellStyle.Strike; break;
                case >= 30 and <= 37: _pen.Fore = p[i] - 30; break;
                case >= 40 and <= 47: _pen.Back = p[i] - 40; break;
                case >= 90 and <= 97: _pen.Fore = p[i] - 90 + 8; break;
                case >= 100 and <= 107: _pen.Back = p[i] - 100 + 8; break;
                case 39: _pen.Fore = -1; break;
                case 49: _pen.Back = -1; break;
                case 38 or 48 or 58:
                    int target = p[i], color = -1;
                    if (i + 2 < p.Length && p[i + 1] == 5) { color = p[i + 2] & 255; i += 2; }
                    else if (i + 4 < p.Length && p[i + 1] == 2)
                    {
                        color = 0x1000000 | (p[i + 2] & 255) << 16 | (p[i + 3] & 255) << 8 | p[i + 4] & 255;
                        i += 4;
                    }
                    else return;
                    if (target == 38) _pen.Fore = color;
                    if (target == 48) _pen.Back = color;
                    break;
            }
        }
    }
}
