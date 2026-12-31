using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Porthole.Data;

namespace Porthole.UI;

/// <summary>Draws a terminal and turns the keyboard and mouse into what programs expect.</summary>
public sealed class TerminalView : FrameworkElement
{
    private const double Pad = 8;
    private static readonly Color Back = Color.FromRgb(0x12, 0x13, 0x14), Fore = Color.FromRgb(0xDE, 0xE0, 0xE3);
    private static readonly Color[] Colors = MakeColors();
    private static readonly Dictionary<int, Brush> Brushes = [];
    private static readonly Brush SelectionBrush = Frozen(Color.FromArgb(0x70, 0x5A, 0x8F, 0xD6));

    private readonly Dictionary<TerminalLine, (int Version, DrawingGroup Drawing)> _drawn = [];
    private readonly Typeface[] _faces = new Typeface[4];
    private readonly GlyphTypeface?[] _glyphs = new GlyphTypeface?[4];
    private double _size = 14, _cellW, _cellH, _baseline;
    private float _dpi = 1;
    private long? _top; // the line at the top while scrolled back, counting dropped ones; null follows the output
    private (long Line, int X)? _anchor, _end;

    public TerminalScreen Screen { get; private set; } = new(80, 24);
    /// <summary>Something typed or pasted.</summary>
    public event Action<string>? Typed;
    public event Action? SizeInCellsChanged;
    public event Action? Scrolled;

    public TerminalView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.IBeam;
        ClipToBounds = true;
        InputMethod.SetIsInputMethodEnabled(this, true);
        System.Windows.Automation.AutomationProperties.SetName(this, "Terminal");
        var family = new FontFamily("Cascadia Mono, Consolas, Courier New");
        for (int i = 0; i < 4; i++)
        {
            _faces[i] = new Typeface(family, (i & 2) != 0 ? FontStyles.Italic : FontStyles.Normal, (i & 1) != 0 ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            // A list of fonts has no glyphs of its own, so find the first one that's installed.
            foreach (string name in new[] { "Cascadia Mono", "Consolas", "Courier New" })
                if (new Typeface(new FontFamily(name), _faces[i].Style, _faces[i].Weight, FontStretches.Normal).TryGetGlyphTypeface(out var glyphs)
                    && glyphs.FamilyNames.Values.Any(n => n.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
                {
                    _glyphs[i] = glyphs;
                    break;
                }
        }
        MeasureCells();
        GotKeyboardFocus += (_, _) => InvalidateVisual();
        LostKeyboardFocus += (_, _) => InvalidateVisual();
    }

    public void Restart()
    {
        Screen = new TerminalScreen(Screen.Columns, Screen.Rows);
        _drawn.Clear();
        _top = null;
        _anchor = _end = null;
        Refresh();
    }

    /// <summary>Call after the screen has changed.</summary>
    public void Refresh()
    {
        if (_top < Screen.Dropped) _top = Screen.Dropped;
        InvalidateVisual();
        Scrolled?.Invoke();
    }

    // ---- Size and scrolling ----------------------------------------------------------------

    private void MeasureCells()
    {
        _dpi = (float)VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double Whole(double v) => Math.Max(1, Math.Round(v * _dpi)) / _dpi; // whole pixels, so lines and boxes join up
        var glyphs = _glyphs[0];
        _cellW = Whole((glyphs?.AdvanceWidths[glyphs.CharacterToGlyphMap['M']] ?? 0.6) * _size);
        _cellH = Whole((glyphs?.Height ?? 1.2) * _size);
        _baseline = Whole((glyphs?.Baseline ?? 0.95) * _size);
        _drawn.Clear();
    }

    protected override void OnDpiChanged(DpiScale old, DpiScale now) { MeasureCells(); Fit(); }
    protected override void OnRenderSizeChanged(SizeChangedInfo info) => Fit();

    private void Fit()
    {
        int columns = (int)((ActualWidth - 2 * Pad) / _cellW), rows = (int)((ActualHeight - 2 * Pad) / _cellH);
        if (columns < 2 || rows < 1 || columns == Screen.Columns && rows == Screen.Rows) return;
        Screen.Resize(columns, rows);
        SizeInCellsChanged?.Invoke();
        Refresh();
    }

    public void Zoom(int steps)
    {
        _size = Math.Clamp(steps == 0 ? 14 : _size + steps, 8, 32);
        MeasureCells();
        Fit();
        Refresh();
    }

    public int ScrollMaximum => Screen.History.Count;
    public int ScrollPosition
    {
        get => _top is { } t ? (int)(t - Screen.Dropped) : Screen.History.Count;
        set
        {
            value = Math.Clamp(value, 0, Screen.History.Count);
            if (value == ScrollPosition) return;
            _top = value == Screen.History.Count ? null : value + Screen.Dropped;
            InvalidateVisual();
            Scrolled?.Invoke();
        }
    }

    // ---- Drawing ---------------------------------------------------------------------------

    protected override void OnRender(DrawingContext d)
    {
        d.DrawRectangle(BrushFor(Back), null, new Rect(RenderSize));
        if (_drawn.Count > 1000) _drawn.Clear();
        int first = ScrollPosition;
        for (int row = 0; row < Screen.Rows; row++)
        {
            var line = Screen.LineAt(first + row);
            if (!_drawn.TryGetValue(line, out var drawn) || drawn.Version != line.Version)
                _drawn[line] = drawn = (line.Version, Draw(line));
            d.PushTransform(new TranslateTransform(Pad, Pad + row * _cellH));
            d.DrawDrawing(drawn.Drawing);
            if (Selected(first + row + Screen.Dropped, line.Cells.Length) is var (from, to) && to > from)
                d.DrawRectangle(SelectionBrush, null, new Rect(from * _cellW, 0, (to - from) * _cellW, _cellH));
            d.Pop();
        }
        int cursor = Screen.History.Count + Screen.CursorY - first;
        if (!Screen.CursorVisible || cursor < 0 || cursor >= Screen.Rows) return;
        var box = new Rect(Pad + Screen.CursorX * _cellW, Pad + cursor * _cellH, _cellW, _cellH);
        var accent = Color.FromRgb(0xE8, 0xB0, 0x4A);
        if (IsKeyboardFocused)
        {
            d.DrawRectangle(BrushFor(accent), null, box);
            var cell = Screen.LineAt(first + cursor).Cells[Screen.CursorX];
            if (cell.Rune > 0) DrawRune(d, cell.Rune, box.X, box.Y, 0, BrushFor(Back));
        }
        else
        {
            box.Inflate(-0.5, -0.5);
            d.DrawRectangle(null, new Pen(BrushFor(accent), 1), box);
        }
    }

    private DrawingGroup Draw(TerminalLine line)
    {
        var group = new DrawingGroup();
        using (var d = group.Open())
        {
            var cells = line.Cells;
            for (int start = 0; start < cells.Length;)
            {
                int end = start + 1;
                bool Same(Cell a, Cell b) => a.Fore == b.Fore && a.Back == b.Back && a.Style == b.Style;
                while (end < cells.Length && Same(cells[end], cells[start])) end++;
                DrawRun(d, cells, start, end);
                start = end;
            }
        }
        group.Freeze();
        return group;
    }

    private void DrawRun(DrawingContext d, Cell[] cells, int start, int end)
    {
        var look = cells[start];
        bool Has(CellStyle s) => (look.Style & s) != 0;
        Color fore = look.Fore < 0 ? Fore : ColorOf(look.Fore < 8 && Has(CellStyle.Bold) ? look.Fore + 8 : look.Fore), back = look.Back < 0 ? Back : ColorOf(look.Back);
        if (Has(CellStyle.Inverse)) (fore, back) = (back, fore);
        if (Has(CellStyle.Dim)) fore = Color.FromRgb((byte)((fore.R + back.R) / 2), (byte)((fore.G + back.G) / 2), (byte)((fore.B + back.B) / 2));
        double x = start * _cellW, width = (end - start) * _cellW;
        if (back != Back) d.DrawRectangle(BrushFor(back), null, new Rect(x, 0, width, _cellH));
        var brush = BrushFor(fore);
        if (Has(CellStyle.Underline)) d.DrawRectangle(brush, null, new Rect(x, _baseline + 2 / _dpi, width, 1 / _dpi));
        if (Has(CellStyle.Strike)) d.DrawRectangle(brush, null, new Rect(x, _baseline * 0.7, width, 1 / _dpi));
        if (Has(CellStyle.Hidden)) return;

        int face = (Has(CellStyle.Bold) ? 1 : 0) | (Has(CellStyle.Italic) ? 2 : 0);
        var font = _glyphs[face];
        var indices = new List<ushort>();
        int from = start;
        void Flush()
        {
            if (indices.Count > 0 && indices.Count > 0 && font != null)
                d.DrawGlyphRun(brush, new GlyphRun(font, 0, false, _size, _dpi, indices.ToArray(), new Point(from * _cellW, _baseline),
                    Enumerable.Repeat(_cellW, indices.Count).ToArray(), null, null, null, null, null, null));
            indices.Clear();
        }
        for (int i = start; i < end; i++)
        {
            int rune = cells[i].Rune;
            if (rune is 0 or ' ') { if (indices.Count > 0 && font != null) indices.Add(font.CharacterToGlyphMap[' ']); continue; }
            if (rune > 0 && font != null && font.CharacterToGlyphMap.TryGetValue(rune, out ushort glyph))
            {
                if (indices.Count == 0) from = i;
                indices.Add(glyph);
                continue;
            }
            Flush();
            if (rune > 0) DrawRune(d, rune, i * _cellW, 0, face, brush);
        }
        Flush();
    }

    /// <summary>One character, borrowed from another font if need be.</summary>
    private void DrawRune(DrawingContext d, int rune, double x, double y, int face, Brush brush)
    {
        if (rune is ' ' || !Rune.IsValid(rune)) return;
        var text = new FormattedText(new Rune(rune).ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _faces[face], _size, brush, _dpi);
        d.DrawText(text, new Point(x, y + _baseline - text.Baseline));
    }

    private static Brush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }

    private static Brush BrushFor(Color c)
    {
        int key = c.R << 16 | c.G << 8 | c.B;
        if (Brushes.TryGetValue(key, out var brush)) return brush;
        if (Brushes.Count > 5000) Brushes.Clear();
        return Brushes[key] = Frozen(c);
    }

    private static Color ColorOf(int c) => c >= 0x1000000 ? Color.FromRgb((byte)(c >> 16), (byte)(c >> 8), (byte)c) : Colors[c & 255];

    private static Color[] MakeColors()
    {
        var all = new Color[256];
        uint[] basic = [0x2B2E32, 0xE06C66, 0x6CBF8B, 0xD9A441, 0x6A9FE0, 0xC08AD8, 0x56B6C2, 0xC9CDD2,
                        0x757C85, 0xF58F88, 0x8FDDAA, 0xF3C871, 0x92BDF5, 0xDCAEF0, 0x7FD6E0, 0xFFFFFF];
        for (int i = 0; i < 16; i++) all[i] = Color.FromRgb((byte)(basic[i] >> 16), (byte)(basic[i] >> 8), (byte)basic[i]);
        byte Level(int v) => (byte)(v == 0 ? 0 : 55 + v * 40);
        for (int i = 0; i < 216; i++) all[16 + i] = Color.FromRgb(Level(i / 36), Level(i / 6 % 6), Level(i % 6));
        for (int i = 0; i < 24; i++) all[232 + i] = Color.FromRgb((byte)(8 + i * 10), (byte)(8 + i * 10), (byte)(8 + i * 10));
        return all;
    }

    // ---- Keyboard --------------------------------------------------------------------------

    /// <summary>The codes for keys that don't produce text, or null.</summary>
    public static string? CodeFor(Key key, ModifierKeys mods)
    {
        int m = 1 + ((mods & ModifierKeys.Shift) != 0 ? 1 : 0) + ((mods & ModifierKeys.Alt) != 0 ? 2 : 0) + ((mods & ModifierKeys.Control) != 0 ? 4 : 0);
        string Letter(char c) => m == 1 ? $"\x1b[{c}" : $"\x1b[1;{m}{c}";
        string Number(int n) => m == 1 ? $"\x1b[{n}~" : $"\x1b[{n};{m}~";
        bool ctrl = (mods & ModifierKeys.Control) != 0, alt = (mods & ModifierKeys.Alt) != 0;
        string? code = key switch
        {
            Key.Up => Letter('A'), Key.Down => Letter('B'), Key.Right => Letter('C'), Key.Left => Letter('D'),
            Key.Home => Letter('H'), Key.End => Letter('F'),
            Key.Insert => Number(2), Key.Delete => Number(3), Key.PageUp => Number(5), Key.PageDown => Number(6),
            Key.F1 => m == 1 ? "\x1bOP" : Letter('P'), Key.F2 => m == 1 ? "\x1bOQ" : Letter('Q'),
            Key.F3 => m == 1 ? "\x1bOR" : Letter('R'), Key.F4 => m == 1 ? "\x1bOS" : Letter('S'),
            Key.F5 => Number(15), Key.F6 => Number(17), Key.F7 => Number(18), Key.F8 => Number(19),
            Key.F9 => Number(20), Key.F10 => Number(21), Key.F11 => Number(23), Key.F12 => Number(24),
            _ => null,
        };
        if (code != null) return code;
        string? text = key switch
        {
            Key.Enter => "\r", Key.Escape => "\x1b",
            Key.Back => ctrl ? "\x17" : "\x7f",
            Key.Tab => (mods & ModifierKeys.Shift) != 0 ? "\x1b[Z" : ctrl ? null : "\t",
            Key.Space when ctrl => "\0",
            >= Key.A and <= Key.Z when ctrl => ((char)(key - Key.A + 1)).ToString(),
            >= Key.A and <= Key.Z when alt => ((char)(key - Key.A + ((mods & ModifierKeys.Shift) != 0 ? 'A' : 'a'))).ToString(),
            >= Key.D0 and <= Key.D9 when alt && !ctrl => ((char)(key - Key.D0 + '0')).ToString(),
            Key.OemOpenBrackets when ctrl => "\x1b", Key.OemPipe when ctrl => "\x1c", Key.OemCloseBrackets when ctrl => "\x1d", Key.OemMinus when ctrl => "\x1f",
            Key.OemPeriod when alt => ".",
            _ => null,
        };
        return text != null && alt ? "\x1b" + text : text;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = System.Windows.Input.Keyboard.Modifiers;
        // AltGr counts as Ctrl+Alt and makes text, such as @ on some keyboards.
        if (mods.HasFlag(ModifierKeys.Control | ModifierKeys.Alt) && System.Windows.Input.Keyboard.IsKeyDown(Key.RightAlt)) return;
        if (key == Key.F4 && mods == ModifierKeys.Alt || key == Key.Space && mods == ModifierKeys.Alt) return; // Windows' own
        bool ctrl = mods == ModifierKeys.Control, ctrlShift = mods == (ModifierKeys.Control | ModifierKeys.Shift);
        e.Handled = true;
        if (ctrlShift && key == Key.C || ctrl && key is Key.C or Key.Insert && HasSelection) { Copy(); return; }
        if (ctrlShift && key == Key.V || ctrl && key == Key.V || mods == ModifierKeys.Shift && key == Key.Insert) { Paste(); return; }
        if (ctrl && key is Key.OemPlus or Key.Add && ctrl) { Zoom(1); return; }
        if (ctrl && key == Key.Subtract || ctrl && key == Key.OemMinus) { Zoom(-1); return; }
        if (ctrl && key is Key.D0 or Key.NumPad0 && ctrl) { Zoom(0); return; }
        if (mods == ModifierKeys.Shift && key is Key.PageUp or Key.PageDown && mods == ModifierKeys.Shift && !Screen.Alternate)
        {
            ScrollPosition += key == Key.PageUp ? -Screen.Rows : Screen.Rows;
            return;
        }
        if (CodeFor(key, mods) is { } code) Type(code);
        else e.Handled = false; // becomes text
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        if (e.Text.Length == 0 || e.Text[0] < ' ') return;
        Type(e.Text);
        e.Handled = true;
    }

    private void Type(string text)
    {
        ClearSelection();
        ScrollPosition = Screen.History.Count;
        Typed?.Invoke(text);
    }

    public void Paste()
    {
        string text;
        try { text = Clipboard.GetText(); }
        catch (System.Runtime.InteropServices.COMException) { return; } // another program has the clipboard open
        PasteText(text);
    }

    public void PasteText(string text)
    {
        // Codes hidden in copied text could do more than type, so only keep what a person could see.
        text = new string(text.Replace("\r\n", "\r").Replace('\n', '\r').Where(c => c is '\r' or '\t' || !char.IsControl(c)).ToArray());
        if (text.Length == 0) return;
        if (Screen.BracketedPaste) text = "\x1b[200~" + text + "\x1b[201~";
        else if (text.TrimEnd('\r').Contains('\r') && Window.GetWindow(this) is { } window
            && !Ask.Confirm(window, "Paste several lines?", "Each line may run as a command as soon as it's pasted.", "Paste")) return;
        Type(text);
    }

    // ---- Selecting -------------------------------------------------------------------------

    public bool HasSelection => _anchor != null && _end != null && _anchor != _end;

    private void ClearSelection()
    {
        if (_anchor == null) return;
        _anchor = _end = null;
        InvalidateVisual();
    }

    private (int, int) Selected(long line, int length)
    {
        if (_anchor is not { } a || _end is not { } b) return (0, 0);
        if (b.CompareTo(a) < 0) (a, b) = (b, a);
        if (line < a.Line || line > b.Line) return (0, 0);
        return (line == a.Line ? a.X : 0, line == b.Line ? Math.Min(b.X, length) : length);
    }

    public string SelectedText()
    {
        if (!HasSelection) return "";
        long first = Math.Max(Screen.Dropped, Math.Min(_anchor!.Value.Line, _end!.Value.Line)), last = Math.Max(_anchor.Value.Line, _end.Value.Line);
        var text = new StringBuilder();
        for (long i = first; i <= last && i - Screen.Dropped < Screen.LineCount; i++)
        {
            var line = Screen.LineAt((int)(i - Screen.Dropped));
            var (from, to) = Selected(i, line.Cells.Length);
            string part = line.Text(from, to);
            if (i == last) text.Append(line.Wrapped ? part : part.TrimEnd());
            else if (line.Wrapped) text.Append(part);
            else text.AppendLine(part.TrimEnd());
        }
        return text.ToString();
    }

    public void Copy()
    {
        string text = SelectedText();
        if (text.Length == 0) return;
        try { Clipboard.SetDataObject(text, true); }
        catch (System.Runtime.InteropServices.COMException) { return; }
        ClearSelection();
    }

    public void SelectAll()
    {
        _anchor = (Screen.Dropped, 0);
        _end = (Screen.Dropped + Screen.LineCount - 1, Screen.Columns);
        InvalidateVisual();
    }

    private (long, int) At(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        int row = Math.Clamp((int)Math.Floor((p.Y - Pad) / _cellH), 0, Screen.Rows - 1);
        return (ScrollPosition + row + Screen.Dropped, Math.Clamp((int)Math.Round((p.X - Pad) / _cellW), 0, Screen.Columns));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        _anchor = _end = At(e);
        if (e.ClickCount == 2)
        {
            var (line, x) = At(e);
            var cells = Screen.LineAt((int)(line - Screen.Dropped)).Cells;
            x = Math.Clamp((int)((e.GetPosition(this).X - Pad) / _cellW), 0, cells.Length - 1);
            bool Word(int i) => cells[i].Rune is not (0 or ' ' or '"' or '\'' or '(' or ')' or '|' or '<' or '>' or ';' or ',');
            int from = x, to = x;
            if (Word(x))
            {
                while (from > 0 && Word(from - 1)) from--;
                while (to < cells.Length && Word(to)) to++;
            }
            (_anchor, _end) = ((line, from), (line, to));
        }
        else CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        double y = e.GetPosition(this).Y;
        if (y < 0) ScrollPosition--;
        if (y > ActualHeight) ScrollPosition++;
        _end = At(e);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        ReleaseMouseCapture();
        if (!HasSelection) ClearSelection();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control) { Zoom(Math.Sign(e.Delta)); return; }
        int lines = Math.Max(1, Math.Abs(e.Delta) / 40);
        // Editors and pagers have no history to scroll, but do understand arrow keys.
        if (Screen.Alternate) Typed?.Invoke(string.Concat(Enumerable.Repeat(e.Delta > 0 ? "\x1b[A" : "\x1b[B", lines)));
        else ScrollPosition -= Math.Sign(e.Delta) * lines;
    }
}
