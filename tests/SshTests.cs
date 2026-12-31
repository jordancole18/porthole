using System.Diagnostics;
using System.IO;
using Porthole.Rfb;

namespace Porthole.Tests;

/// <summary>"ssh": the tunnel, run through Windows' real ssh.exe.</summary>
public static class SshTests
{
    public static int Run()
    {
        // The space and the percent sign check the quoting of the known_hosts path.
        string folder = Directory.CreateTempSubdirectory("porthole ssh %h ").FullName;
        string known = Path.Combine(folder, "known_hosts");
        int trustAsked = 0, changedAsked = 0;
        bool trust = true;
        try
        {
            using var vnc = new TestServer { Security = [2], OnRequest = (s, n) => { s.Send(s.RawRect(0, 0, 200, 150)); return n < 200; } };
            using var ssh = new TestSshServer();

            string First(string password, int? vncPort = null, string user = "mac", int? sshPort = null)
            {
                var clock = Stopwatch.StartNew();
                string result;
                using (var tunnel = new SshTunnel("127.0.0.1", sshPort ?? ssh.Port, vncPort ?? vnc.Port, known)
                {
                    GetLogin = _ => new Credentials(user, password),
                    TrustHost = (f, changed) =>
                    {
                        if (!f.StartsWith("SHA256:")) throw new Exception("fingerprint: " + f);
                        if (changed) changedAsked++; else trustAsked++;
                        return trust;
                    },
                })
                {
                    try
                    {
                        using var stream = tunnel.Open();
                        var b = new byte[12];
                        stream.ReadExactly(b);
                        result = System.Text.Encoding.ASCII.GetString(b).Trim();
                    }
                    catch (OperationCanceledException) { result = "cancelled"; }
                    catch (Exception e) { result = e.GetType().Name + ": " + e.Message; }
                }
                Console.WriteLine($"      {clock.ElapsedMilliseconds,5} ms  {result}");
                return result;
            }

            trust = false;
            Check(First("secret") == "cancelled" && trustAsked == 1 && ssh.Attempts == 0, "declining the key stops before the password is sent");
            trust = true;
            Check(First("secret") == "RFB 003.008" && trustAsked == 2, "first connection asks about the key");
            Check(First("secret") == "RFB 003.008" && trustAsked == 2, "the second doesn't");
            int before = ssh.Attempts;
            Check(First("wrong").StartsWith("SshAuthException") && ssh.Attempts == before + 1, "a wrong password is tried once");
            Check(First("pä$s \"w^%PATH%'").StartsWith("SshAuthException"), "odd wrong password");
            ssh.Password = "pä$s \"w^%PATH%'";
            Check(First("pä$s \"w^%PATH%'") == "RFB 003.008", "odd characters in the password survive");
            ssh.Password = "secret";
            Check(First("secret", vncPort: 1).Contains("SSH works"), "no VNC server behind it");
            ssh.AllowForwarding = false;
            Check(First("secret").Contains("SSH works"), "forwarding refused");
            ssh.AllowForwarding = true;
            Check(First("secret", sshPort: 1).Contains("isn't accepting SSH"), "no SSH server");
            ssh.NewKey();
            trust = false;
            before = ssh.Attempts;
            Check(First("secret") == "cancelled" && changedAsked == 1 && ssh.Attempts == before, "a changed key warns and stops");
            trust = true;
            Check(First("secret") == "RFB 003.008" && changedAsked == 2, "accepting the changed key connects");
            Check(First("secret") == "RFB 003.008" && changedAsked == 2 && trustAsked == 2, "and is remembered");

            // A whole session, checking picture data and speed.
            using var client = new RfbClient("127.0.0.1", vnc.Port)
            {
                GetCredentials = _ => new Credentials("", "secret"),
                TrustServer = _ => true,
                Tunnel = () => new SshTunnel("127.0.0.1", ssh.Port, vnc.Port, known)
                    { GetLogin = _ => new Credentials("mac", "secret"), TrustHost = (_, _) => true },
            };
            int updates = 0;
            client.Updated += _ => updates++;
            Exception? ended = null;
            var thread = new Thread(() => { try { client.Run(); } catch (Exception e) { ended = e; } });
            var time = Stopwatch.StartNew();
            thread.Start();
            while (updates < 100 && time.ElapsedMilliseconds < 15000 && thread.IsAlive) Thread.Sleep(5);
            Check(updates >= 100, $"a session through the tunnel: {updates} updates, {ended}, {vnc.Error}, {ssh.Error}");
            client.Dispose();
            Check(thread.Join(3000), "closing ends the session");
            Check(ssh.Error == null, "server: " + ssh.Error);
            Console.WriteLine("ok    SSH tunnel");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("FAIL  SSH tunnel\n      " + e); return 1; }
        finally { Directory.Delete(folder, true); }
    }

    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }
}
