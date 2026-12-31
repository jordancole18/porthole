using System.Diagnostics;
using System.IO;
using System.Text;
using Porthole.Data;
using Porthole.Rfb;

namespace Porthole.Tests;

/// <summary>"terminal": what the terminal shows, and a real one through Windows' ssh.exe.</summary>
public static class TerminalTests
{
    public static int Run()
    {
        try
        {
            Screen();
            Console.WriteLine("ok    Terminal screen");
            Ssh();
            Console.WriteLine("ok    Terminal over SSH");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("FAIL  Terminal\n      " + e); return 1; }
    }

    public static string Shown(TerminalScreen s) =>
        string.Join("|", Enumerable.Range(s.History.Count, s.Rows).Select(i => s.LineAt(i).Text().TrimEnd())).TrimEnd('|');

    private static void Screen()
    {
        TerminalScreen Feed(string text, int columns = 10, int rows = 4)
        {
            var s = new TerminalScreen(columns, rows);
            foreach (byte b in Encoding.UTF8.GetBytes(text)) s.Feed([b]); // one at a time, so every split is covered
            return s;
        }
        void Is(string wanted, string text) => Equal(wanted, Shown(Feed(text)), text);

        Is("hello|world", "hello\r\nworld");
        Is("0123456789|ab", "0123456789ab");
        Is("0123456789", "0123456789\r");
        Is("0123456789|x", "0123456789\r\nx");
        Is("aXc", "abc\x1b[1;2HX");
        Is("ab", "abcdef\x1b[1;3H\x1b[K");
        Is("   def", "abcdef\x1b[1;3H\x1b[1K");
        Is("abef", "abcdef\x1b[1;3H\x1b[2P");
        Is("ab  cdef", "abcdef\x1b[1;3H\x1b[2@");
        Is("a|c|d", "a\r\nb\r\nc\r\nd\x1b[2;1H\x1b[M");
        Is("a||b|c", "a\r\nb\r\nc\r\nd\x1b[2;1H\x1b[L");
        Is("a|c||d", "a\r\nb\r\nc\r\nd\x1b[2;3r\x1b[3;1H\n");
        Is("a||b|d", "a\r\nb\r\nc\r\nd\x1b[2;3r\x1b[2;1H\x1bM");
        Is("a       b", "a\tb");
        Is("日本x", "日本x");
        Is(" X本", "日本\x1b[1;2HX");
        Is("123456789|日", "123456789日");
        Is("é", "e\u0301");
        Is("😀!", "😀!");
        Is("┌─┐q", "\x1b(0lqk\x1b(Bq");
        Is("-----", "-\x1b[4b");
        Is("ok", "\x1b]0;title\x07\x1bPjunk\x1b\\\x1b[>4;1m\x1b[ qok");
        Is("main", "main\x1b[?1049h\x1b[Hother\x1b[?1049l");
        Equal("title", Feed("\x1b]0;title\x1b\\").Title, "title");

        var c = Feed("\x1b[1;31mr\x1b[38;5;200mp\x1b[48;2;1;2;3mt\x1b[38:2::4:5:6mc\x1b[0md").LineAt(0).Cells;
        Equal((1, CellStyle.Bold), (c[0].Fore, c[0].Style), "red");
        Equal(200, c[1].Fore, "palette");
        Equal(0x1010203, c[2].Back, "true colour");
        Equal(0x1040506, c[3].Fore, "with colons");
        Equal((-1, -1, (CellStyle)0), (c[4].Fore, c[4].Back, c[4].Style), "reset");

        var s = Feed("1\r\n2\r\n3\r\n4\r\n5\r\n6");
        Equal((2, "1", "3|4|5|6"), (s.History.Count, s.History[0].Text().Trim(), Shown(s)), "history");
        s.Resize(6, 2);
        Equal((4, "5|6", 1), (s.History.Count, Shown(s), s.CursorY), "smaller");
        s.Resize(20, 5);
        Equal(("5|6", 1), (Shown(s), s.CursorY), "bigger");
        string reply = "";
        s.Reply += r => reply += r;
        s.Feed("\x1b[6n\x1b[c"u8.ToArray());
        Equal("\x1b[2;2R\x1b[?62;22c", reply, "answers");

        // Nonsense mustn't break it.
        var random = new Random(5);
        var junk = new TerminalScreen(17, 5);
        string alphabet = "\x1b\x1b\x1b[[[]?;;0123456789ABCDHJKLMPSTXbdfghlmnrsu@\r\n\t\b日e\u0301";
        for (int i = 0; i < 300_000; i++)
        {
            junk.Feed(Encoding.UTF8.GetBytes(alphabet[random.Next(alphabet.Length)].ToString()));
            if (i % 1000 == 0) junk.Resize(random.Next(2, 40), random.Next(1, 12));
        }
        var clock = Stopwatch.StartNew();
        var fast = new TerminalScreen(120, 40);
        var block = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 1000).Select(i => $"\x1b[32m{i}\x1b[0m the quick brown fox jumps over the lazy dog\r\n")));
        for (int i = 0; i < 100; i++) fast.Feed(block);
        Console.WriteLine($"      100,000 lines in {clock.ElapsedMilliseconds} ms");
        Equal(true, fast.History.Count <= 10000, "history is limited");
    }

    private static void Ssh()
    {
        string folder = Directory.CreateTempSubdirectory("porthole term ").FullName;
        try
        {
            string typed = "";
            using var ssh = new TestSshServer();
            ssh.OnShell = text =>
            {
                typed += text;
                return text == "" ? "\x1b[32mwelcome\x1b[0m\r\n$ " : text.Contains('\x04') ? null : text.Replace("\r", "\r\n$ ");
            };
            SshTunnel Tunnel(string password) => new("127.0.0.1", ssh.Port, null, Path.Combine(folder, "known_hosts"))
            {
                GetLogin = _ => new Credentials("mac", password), TrustHost = (_, _) => true,
            };
            var screen = new TerminalScreen(80, 24);
            int? exit = null;
            using (var tunnel = Tunnel("secret"))
            {
                var clock = Stopwatch.StartNew();
                using var console = tunnel.OpenTerminal(80, 24);
                Console.WriteLine($"      terminal open in {clock.ElapsedMilliseconds} ms");
                console.Attach(b => { lock (screen) screen.Feed(b); }, code => exit = code);
                Until(() => Text(screen).Contains("$"), () => Text(screen));
                lock (screen) Equal("welcome", screen.LineAt(0).Text().Trim(), "greeting");
                lock (screen) Equal(true, screen.LineAt(0).Cells[0].Fore == 2, "in green");
                Equal("80x24", ssh.Size, "size");
                console.Write("ls é\r"u8.ToArray());
                Until(() => Text(screen).Contains("$ ls é|$"), () => Text(screen));
                console.Write("\x1b[A"u8.ToArray());
                Until(() => typed.EndsWith("\x1b[A"), () => typed);
                console.Resize(100, 30);
                Until(() => ssh.Size == "100x30", () => ssh.Size);
                console.Write([4]);
                Until(() => exit != null, () => "no exit");
                Equal(0, exit, "exit code");
            }
            try
            {
                using var tunnel = Tunnel("wrong");
                tunnel.OpenTerminal(80, 24).Dispose();
                throw new Exception("a wrong password got in");
            }
            catch (SshAuthException) { }
            ssh.NewKey();
            using (var tunnel = Tunnel("secret")) tunnel.OpenTerminal(80, 24).Dispose(); // a changed key, accepted
#if WINDOWS
            foreach (var arg in new[] { "a b", "a\"b", "c:\\x y\\", "\\\\\"", "" })
                if (PseudoConsole.Quote(arg).Length < 2) throw new Exception("quoting");
#endif
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }

        static string Text(TerminalScreen s) { lock (s) return Shown(s); }
    }

    private static void Until(Func<bool> done, Func<string> state)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > 8000) throw new Exception("Timed out: " + state().Replace("\x1b", "^["));
            Thread.Sleep(10);
        }
    }

    private static void Equal<T>(T wanted, T got, string what)
    {
        if (!Equals(wanted, got)) throw new Exception($"{what.Replace("\x1b", "^[")}: expected {wanted}, got {got}");
    }
}
