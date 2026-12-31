using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Porthole.Data;

namespace Porthole.UI;

/// <summary>Draws a terminal and turns the keyboard and mouse into what programs expect.</summary>
public sealed class TerminalView : Control
{
    private const double Pad = 8;
    private static readonly string[] Fonts = ["Menlo", "Cascadia Mono", "Consolas", "Courier New"];
    private static readonly Color Back = Color.FromRgb(0x12, 0x13, 0x14), Fore = Color.FromRgb(0xDE, 0xE0, 0xE3), Accent = Color.FromRgb(0xE8, 0xB0, 0x4A);
    private static readonly Color[] Palette = MakeColors();
    private static readonly Dictionary<uint, IImmutableBrush> Brushes = [];

    private readonly Dictionary<TerminalLine, (int Version, List<Action<DrawingContext>> Drawing)> _drawn = [];
    private readonly Typeface[] _faces = new Typeface[4];
    private readonly IGlyphTypeface?[] _glyphs = new IGlyphTypeface?[4];
    private double _size = 13, _cellW, _cellH, _baseline, _scale = 1;
    private double _wheel;
    private long? _top; // the line at the top while scrolled back, counting dropped ones; null follows the output
    private (long Line, int X)? _anchor, _end;
    private bool _selecting;

    public TerminalScreen Screen { get; private set; } = new(80, 24);
    /// <summary>Something typed or pasted.</summary>
    public event Action<string>? Typed;
    public event Action? SizeInCellsChanged;
    public event Action? Scrolled;

    public TerminalView()
    {
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        ClipToBounds = true;
        AutomationProperties.SetName(this, "Terminal");
        for (int i = 0; i < 4; i++)
        {
            var (style, weight) = ((i & 2) != 0 ? FontStyle.Italic : FontStyle.Normal, (i & 1) != 0 ? FontWeight.Bold : FontWeight.Normal);
            _faces[i] = new Typeface(new FontFamily(string.Join(",", Fonts)), style, weight);
            foreach (string name in Fonts)
                if (FontManager.Current.TryGetGlyphTypeface(new Typeface(name, style, weight), out var glyphs)
                    && glyphs.FamilyName.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                {
                    _glyphs[i] = glyphs;
                    break;
                }
        }
        MeasureCells();
        GotFocus += (_, _) => InvalidateVisual();
        LostFocus += (_, _) => InvalidateVisual();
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
        _scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        double Whole(double v) => Math.Max(1, Math.Round(v * _scale)) / _scale; // whole pixels, so lines and boxes join up
        if (_glyphs[0] is { } g)
        {
            double unit = _size / g.Metrics.DesignEmHeight;
            _cellW = Whole(g.GetGlyphAdvance(g.GetGlyph('M')) * unit);
            _cellH = Whole((g.Metrics.Descent - g.Metrics.Ascent + g.Metrics.LineGap) * unit);
            _baseline = Whole(-g.Metrics.Ascent * unit);
        }
        else (_cellW, _cellH, _baseline) = (Whole(_size * 0.6), Whole(_size * 1.2), Whole(_size * 0.95));
        _drawn.Clear();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        MeasureCells();
        if (TopLevel.GetTopLevel(this) is { } top) top.ScalingChanged += (_, _) => { MeasureCells(); Fit(); InvalidateVisual(); };
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Fit();
    }

    private void Fit()
    {
        int columns = (int)((Bounds.Width - 2 * Pad) / _cellW), rows = (int)((Bounds.Height - 2 * Pad) / _cellH);
        if (columns < 2 || rows < 1 || columns == Screen.Columns && rows == Screen.Rows) return;
        Screen.Resize(columns, rows);
        SizeInCellsChanged?.Invoke();
        Refresh();
    }

    public void Zoom(int steps)
    {
        _size = Math.Clamp(steps == 0 ? 13 : _size + steps, 8, 32);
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

    public override void Render(DrawingContext d)
    {
        d.FillRectangle(BrushFor(Back), new Rect(Bounds.Size));
        if (_drawn.Count > 1000) _drawn.Clear();
        int first = ScrollPosition;
        var selection = BrushFor(Color.FromArgb(0x70, 0x5A, 0x8F, 0xD6));
        for (int row = 0; row < Screen.Rows; row++)
        {
            var line = Screen.LineAt(first + row);
            if (!_drawn.TryGetValue(line, out var drawn) || drawn.Version != line.Version)
                _drawn[line] = drawn = (line.Version, Draw(line));
            using var _ = d.PushTransform(Matrix.CreateTranslation(Pad, Pad + row * _cellH));
            foreach (var act in drawn.Drawing) act(d);
            if (Selected(first + row + Screen.Dropped, line.Cells.Length) is var (from, to) && to > from)
                d.FillRectangle(selection, new Rect(from * _cellW, 0, (to - from) * _cellW, _cellH));
        }
        int cursor = Screen.History.Count + Screen.CursorY - first;
        if (!Screen.CursorVisible || cursor < 0 || cursor >= Screen.Rows) return;
        var box = new Rect(Pad + Screen.CursorX * _cellW, Pad + cursor * _cellH, _cellW, _cellH);
        if (IsFocused)
        {
            d.FillRectangle(BrushFor(Accent), box);
            var cell = Screen.LineAt(first + cursor).Cells[Screen.CursorX];
            if (cell.Rune > ' ') TextOf(cell.Rune, 0, BrushFor(Back), box.X, box.Y)?.Invoke(d);
        }
        else d.DrawRectangle(new Pen(BrushFor(Accent)), box.Deflate(0.5));
    }

    private List<Action<DrawingContext>> Draw(TerminalLine line)
    {
        var drawing = new List<Action<DrawingContext>>();
        var cells = line.Cells;
        for (int start = 0; start < cells.Length;)
        {
            int end = start + 1;
            bool Same(Cell a, Cell b) => a.Fore == b.Fore && a.Back == b.Back && a.Style == b.Style;
            while (end < cells.Length && Same(cells[end], cells[start])) end++;
            DrawRun(drawing, cells, start, end);
            start = end;
        }
        return drawing;
    }

    private void DrawRun(List<Action<DrawingContext>> drawing, Cell[] cells, int start, int end)
    {
        var look = cells[start];
        bool Has(CellStyle s) => (look.Style & s) != 0;
        Color fore = look.Fore < 0 ? Fore : ColorOf(look.Fore < 8 && Has(CellStyle.Bold) ? look.Fore + 8 : look.Fore), back = look.Back < 0 ? Back : ColorOf(look.Back);
        if (Has(CellStyle.Inverse)) (fore, back) = (back, fore);
        if (Has(CellStyle.Dim)) fore = Color.FromRgb((byte)((fore.R + back.R) / 2), (byte)((fore.G + back.G) / 2), (byte)((fore.B + back.B) / 2));
        double x = start * _cellW, width = (end - start) * _cellW;
        void Fill(Color c, Rect r) { var b = BrushFor(c); drawing.Add(d => d.FillRectangle(b, r)); }
        if (back != Back) Fill(back, new Rect(x, 0, width, _cellH));
        if (Has(CellStyle.Underline)) Fill(fore, new Rect(x, _baseline + 2 / _scale, width, 1 / _scale));
        if (Has(CellStyle.Strike)) Fill(fore, new Rect(x, _baseline * 0.7, width, 1 / _scale));
        if (Has(CellStyle.Hidden)) return;

        var brush = BrushFor(fore);
        int face = (Has(CellStyle.Bold) ? 1 : 0) | (Has(CellStyle.Italic) ? 2 : 0), from = start;
        var font = _glyphs[face];
        var glyphs = new List<GlyphInfo>();
        var text = new StringBuilder();
        void Flush()
        {
            if (glyphs.Count > 0)
            {
                var run = new GlyphRun(font!, _size, text.ToString().AsMemory(), glyphs.ToArray(), new Point(from * _cellW, _baseline));
                drawing.Add(d => d.DrawGlyphRun(brush, run));
            }
            glyphs.Clear();
            text.Clear();
        }
        for (int i = start; i < end; i++)
        {
            int rune = cells[i].Rune;
            if (rune is 0 or ' ')
            {
                if (glyphs.Count == 0) continue;
                rune = ' ';
            }
            if (rune > 0 && Rune.IsValid(rune) && font != null && font.TryGetGlyph((uint)rune, out ushort glyph) && glyph != 0)
            {
                if (glyphs.Count == 0) from = i;
                glyphs.Add(new GlyphInfo(glyph, text.Length, _cellW));
                text.Append(new Rune(rune).ToString());
                continue;
            }
            Flush();
            if (rune > 0 && TextOf(rune, face, brush, i * _cellW, 0) is { } act) drawing.Add(act);
        }
        Flush();
    }

    /// <summary>One character, borrowed from another font if need be.</summary>
    private Action<DrawingContext>? TextOf(int rune, int face, IBrush brush, double x, double y)
    {
        if (rune is ' ' || !Rune.IsValid(rune)) return null;
        var text = new FormattedText(new Rune(rune).ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _faces[face], _size, brush);
        var at = new Point(x, y + _baseline - text.Baseline);
        return d => d.DrawText(text, at);
    }

    private static IImmutableBrush BrushFor(Color c)
    {
        uint key = c.ToUInt32();
        if (Brushes.TryGetValue(key, out var brush)) return brush;
        if (Brushes.Count > 5000) Brushes.Clear();
        return Brushes[key] = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(c);
    }

    private static Color ColorOf(int c) => c >= 0x1000000 ? Color.FromRgb((byte)(c >> 16), (byte)(c >> 8), (byte)c) : Palette[c & 255];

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
    public static string? CodeFor(Key key, KeyModifiers mods)
    {
        bool shift = mods.HasFlag(KeyModifiers.Shift), ctrl = mods.HasFlag(KeyModifiers.Control), alt = mods.HasFlag(KeyModifiers.Alt);
        // Option with the arrows moves by word, as in the Mac's own Terminal.
        if (alt && !ctrl && !shift && key is Key.Left or Key.Right && alt && !ctrl && !shift) return key == Key.Left ? "\x1b" + "b" : "\x1b" + "f";
        int m = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        string Letter(char c) => m == 1 ? $"\x1b[{c}" : $"\x1b[1;{m}{c}";
        string Number(int n) => m == 1 ? $"\x1b[{n}~" : $"\x1b[{n};{m}~";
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
            Key.Tab => shift ? "\x1b[Z" : ctrl ? null : "\t",
            Key.Space when ctrl => "\0",
            >= Key.A and <= Key.Z when ctrl => ((char)(key - Key.A + 1)).ToString(),
            Key.OemOpenBrackets when ctrl => "\x1b", Key.OemPipe when ctrl => "\x1c", Key.OemCloseBrackets when ctrl => "\x1d", Key.OemMinus when ctrl => "\x1f",
            _ => null,
        };
        return text != null && alt ? "\x1b" + text : text;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            switch (e.Key)
            {
                case Key.C: _ = Copy(); break;
                case Key.V: _ = Paste(); break;
                case Key.A: SelectAll(); break;
                case Key.OemPlus or Key.Add: Zoom(1); break;
                case Key.OemMinus or Key.Subtract: Zoom(-1); break;
                case Key.D0 or Key.NumPad0: Zoom(0); break;
                default: e.Handled = false; break; // the Mac's own, such as Command-Q
            }
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Shift && e.Key is Key.PageUp or Key.PageDown && !Screen.Alternate && e.KeyModifiers == KeyModifiers.Shift)
        {
            ScrollPosition += e.Key == Key.PageUp ? -Screen.Rows : Screen.Rows;
            return;
        }
        if (CodeFor(e.Key, e.KeyModifiers) is { } code) Type(code);
        else e.Handled = false; // becomes text
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (string.IsNullOrEmpty(e.Text) || e.Text[0] < ' ' || e.Text[0] is '\x7f' or >= '\uF700' and <= '\uF8FF') return;
        Type(e.Text);
        e.Handled = true;
    }

    private void Type(string text)
    {
        ClearSelection();
        ScrollPosition = Screen.History.Count;
        Typed?.Invoke(text);
    }

    public async Task Paste()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && await clipboard.TryGetTextAsync() is { } text) await PasteText(text);
    }

    public async Task PasteText(string text)
    {
        // Codes hidden in copied text could do more than type, so only keep what a person could see.
        text = new string(text.Replace("\r\n", "\r").Replace('\n', '\r').Where(c => c is '\r' or '\t' || !char.IsControl(c)).ToArray());
        if (text.Length == 0) return;
        if (Screen.BracketedPaste) text = "\x1b[200~" + text + "\x1b[201~";
        else if (text.TrimEnd('\r').Contains('\r') && TopLevel.GetTopLevel(this) is Window window
            && !await Ask.Confirm(window, "Paste several lines?", "Each line may run as a command as soon as it's pasted.", "Paste")) return;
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

    public async Task Copy()
    {
        string text = SelectedText();
        if (text.Length == 0 || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        ClearSelection();
    }

    public void SelectAll()
    {
        _anchor = (Screen.Dropped, 0);
        _end = (Screen.Dropped + Screen.LineCount - 1, Screen.Columns);
        InvalidateVisual();
    }

    private (long, int) At(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        int row = Math.Clamp((int)Math.Floor((p.Y - Pad) / _cellH), 0, Screen.Rows - 1);
        return (ScrollPosition + row + Screen.Dropped, Math.Clamp((int)Math.Round((p.X - Pad) / _cellW), 0, Screen.Columns));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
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
        else _selecting = true;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_selecting) return;
        double y = e.GetPosition(this).Y;
        if (y < 0) ScrollPosition--;
        if (y > Bounds.Height) ScrollPosition++;
        _end = At(e);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _selecting = false;
        if (!HasSelection) ClearSelection();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        _wheel += e.Delta.Y * 3; // trackpads send fractions of a line
        int lines = (int)_wheel;
        if (lines == 0) return;
        _wheel -= lines;
        // Editors and pagers have no history to scroll, but do understand arrow keys.
        if (Screen.Alternate) Typed?.Invoke(string.Concat(Enumerable.Repeat(lines > 0 ? "\x1b[A" : "\x1b[B", Math.Min(50, Math.Abs(lines)))));
        else ScrollPosition -= lines;
    }
}
