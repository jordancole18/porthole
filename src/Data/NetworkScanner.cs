using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Porthole.Data;

public sealed record ScanResult(string Address, int Port, string HostName, string Protocol, ConnectionType Type = ConnectionType.Vnc)
{
    public string Title => HostName.Length > 0 ? HostName : Address;
    public string Subtitle => $"{Connection.FormatAddress(Address, Port, Connection.DefaultPort(Type))}  ·  {Protocol}";
}

/// <summary>Finds VNC, SSH and FTP servers by connecting to the usual ports and reading the greeting.</summary>
public static class NetworkScanner
{
    private const int MaxHosts = 4096;
    private static readonly int[] Ports = [5900, 22, 21, 5901, 5902, 5903];

    /// <summary>The local networks, as "192.168.1.0/24, ...". Large ones are narrowed to the /24 around this PC.</summary>
    public static string LocalRanges()
    {
        var ranges =
            from nic in NetworkInterface.GetAllNetworkInterfaces()
            where nic.OperationalStatus == OperationalStatus.Up
                && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
            let ip = nic.GetIPProperties()
            // A gateway marks a real network, as opposed to Hyper-V, WSL or VirtualBox adapters.
            where ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                && !g.Address.Equals(IPAddress.Any))
            from a in ip.UnicastAddresses
            where a.Address.AddressFamily == AddressFamily.InterNetwork
            let bits = a.PrefixLength < 22 ? 24 : a.PrefixLength
            select $"{FromUInt(ToUInt(a.Address) & Mask(bits))}/{bits}";
        return string.Join(", ", ranges.Distinct());
    }

    /// <summary>Parses comma-separated addresses, CIDR blocks and ranges such as 10.0.0.5-40.</summary>
    public static List<IPAddress> ParseRanges(string text)
    {
        var hosts = new HashSet<uint>();
        foreach (var part in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            uint first, last;
            if (part.Split('/') is [var net, var bitsText])
            {
                if (!int.TryParse(bitsText, out int bits) || bits is < 0 or > 32) throw Bad(part);
                uint start = ParseIp(net, part) & Mask(bits);
                first = start;
                last = start | ~Mask(bits);
                if (bits < 31) { first++; last--; } // skip the network and broadcast addresses
            }
            else if (part.Split('-') is [var from, var to])
            {
                first = ParseIp(from, part);
                last = byte.TryParse(to, out byte tail) ? first & 0xFFFFFF00 | tail : ParseIp(to, part);
                if (last < first) throw Bad(part);
            }
            else
            {
                first = last = ParseIp(part, part);
            }

            if ((ulong)last - first + 1 + (ulong)hosts.Count > MaxHosts)
                throw new FormatException($"That's too many addresses. Scan up to {MaxHosts} at a time, such as a /20.");
            for (ulong ip = first; ip <= last; ip++) hosts.Add((uint)ip);
        }
        if (hosts.Count == 0) throw new FormatException("Enter a network to scan, such as 192.168.1.0/24.");
        return hosts.Order().Select(FromUInt).ToList();
    }

    public static async Task ScanAsync(IReadOnlyList<IPAddress> hosts, IProgress<ScanResult> found,
        IProgress<double> progress, CancellationToken cancel)
    {
        // Main port first across every host, so the likeliest results show up early.
        var targets = Ports.SelectMany(port => hosts.Select(host => (host, port))).ToList();
        int done = 0;
        await Parallel.ForEachAsync(targets,
            new ParallelOptions { MaxDegreeOfParallelism = 400, CancellationToken = cancel },
            async (t, token) =>
            {
                if (await ProbeAsync(t.host, t.port, token) is var (protocol, type))
                    found.Report(new ScanResult(t.host.ToString(), t.port, await HostNameAsync(t.host, token), protocol, type));
                progress.Report((double)Interlocked.Increment(ref done) / targets.Count);
            });
    }

    private static async Task<(string, ConnectionType)?> ProbeAsync(IPAddress host, int port, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(2000); // a computer on Wi-Fi that was dozing can take over a second
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(host, port, timeout.Token);
            timeout.CancelAfter(3000);
            var banner = new byte[12];
            using var stream = new NetworkStream(socket);
            await stream.ReadExactlyAsync(banner.AsMemory(0, 4), timeout.Token);
            string start = Encoding.ASCII.GetString(banner, 0, 4);
            if (start == "SSH-") return ("SSH", ConnectionType.Ssh);
            if (port == 21 && start is "220 " or "220-") return ("FTP", ConnectionType.Ftp);
            if (start != "RFB ") return null;
            await stream.ReadExactlyAsync(banner.AsMemory(4), timeout.Token);
            var text = Encoding.ASCII.GetString(banner);
            return (text[4..11] switch
            {
                "003.889" => "macOS Screen Sharing",
                "004.001" or "005.000" => "RealVNC",
                _ => "VNC",
            }, ConnectionType.Vnc);
        }
        catch (Exception e) when (e is SocketException or IOException
            || e is OperationCanceledException && !cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<string> HostNameAsync(IPAddress host, CancellationToken cancel)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(host).WaitAsync(TimeSpan.FromSeconds(3), cancel);
            return entry.HostName == host.ToString() ? "" : entry.HostName;
        }
        catch (Exception e) when (e is SocketException or TimeoutException)
        {
            return "";
        }
    }

    private static FormatException Bad(string part) =>
        new($"\"{part}\" isn't a network I can scan. Try something like 192.168.1.0/24 or 192.168.1.10-50.");

    private static uint ParseIp(string text, string part) =>
        text.Count(c => c == '.') == 3 && IPAddress.TryParse(text, out var ip)
            && ip.AddressFamily == AddressFamily.InterNetwork ? ToUInt(ip) : throw Bad(part);

    private static uint Mask(int bits) => bits == 0 ? 0 : uint.MaxValue << (32 - bits);
    private static uint ToUInt(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());

    private static IPAddress FromUInt(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return new IPAddress(b);
    }
}
