using System.IO;
using System.Windows;
using System.Windows.Controls;
using Porthole.Rfb;

namespace Porthole.UI;

/// <summary>Runs file copies one after another and shows how they're going.</summary>
public partial class TransferBar : UserControl
{
    public sealed class Job(CancellationToken cancel)
    {
        internal long Total, Done;
        internal string Name = "";
        public CancellationToken Cancel => cancel;
        public void Expect(long bytes) => Interlocked.Exchange(ref Total, bytes);
        public void Progress(string name, long bytes)
        {
            Name = name;
            Interlocked.Add(ref Done, bytes);
            cancel.ThrowIfCancellationRequested();
        }
    }

    private readonly SemaphoreSlim _turn = new(1);
    private CancellationTokenSource _cancel = new();
    private int _queued;

    public TransferBar() => InitializeComponent();

    public bool Busy => _queued > 0;

    /// <summary>Runs the work on another thread. It returns the message to show at the end.</summary>
    public async Task Run(string starting, Func<Job, string> work, string failed = "The copy didn't finish. ")
    {
        _queued++;
        await _turn.WaitAsync();
        var cancel = _cancel = new CancellationTokenSource();
        var job = new Job(cancel.Token);
        Visibility = Progress.Visibility = Visibility.Visible;
        Stop.Content = "Cancel";
        Message.Text = starting;
        Progress.IsIndeterminate = true;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            long total = Interlocked.Read(ref job.Total), done = Interlocked.Read(ref job.Done);
            if (job.Name.Length == 0 || cancel.IsCancellationRequested) return;
            Progress.IsIndeterminate = false;
            Progress.Value = total > 0 ? Math.Min(1, (double)done / total) : 1;
            Message.Text = $"Copying {job.Name}  ·  {Size(done)} of {Size(Math.Max(done, total))}";
        };
        timer.Start();
        string result;
        try { result = await Task.Run(() => work(job)); }
        catch (OperationCanceledException) { result = "Cancelled."; }
        catch (Exception e) when (e is SshAuthException or FtpAuthException) { result = e.Message; }
        catch (Exception e) when (e is IOException or RfbException or System.Net.Sockets.SocketException or UnauthorizedAccessException or ObjectDisposedException)
        {
            result = failed + e.Message;
        }
        timer.Stop();
        Show(result);
        _queued--;
        _turn.Release();
    }

    public void Show(string message)
    {
        Message.Text = message;
        Progress.IsIndeterminate = false;
        Progress.Visibility = Visibility.Collapsed;
        Stop.Content = "Close";
        Visibility = Visibility.Visible;
    }

    public void CancelAll() => _cancel.Cancel();

    /// <summary>For a window's Closing event: checks before stopping a copy.</summary>
    public bool OkToClose(Window window)
    {
        if (!Busy) return true;
        if (!Ask.Confirm(window, "Stop copying?", "Files are still being copied. Closing now stops them.", "Stop and close", danger: true)) return false;
        CancelAll();
        return true;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!Busy) { Visibility = Visibility.Collapsed; return; }
        Message.Text = "Cancelling…";
        CancelAll();
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1000 => $"{bytes} bytes",
        < 1000_000 => $"{bytes / 1e3:0} KB",
        < 1000_000_000 => $"{bytes / 1e6:0.0} MB",
        _ => $"{bytes / 1e9:0.00} GB",
    };
}
