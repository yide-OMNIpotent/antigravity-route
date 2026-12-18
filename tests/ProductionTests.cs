using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        static Task UiImport()
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new System.Threading.Thread(() =>
            {
                try
                {
                    using (var signal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset))
                    using (var window = new MainForm(signal, false))
                        Require(window.ImportSmoke(), "winforms_import");
                    done.SetResult(true);
                }
                catch (Exception e) { done.SetException(e); }
            }) { IsBackground = true };
            worker.SetApartmentState(System.Threading.ApartmentState.STA);
            worker.Start();
            return done.Task;
        }

        static void ImportAndDiagnostics()
        {
            var row = ProxyImport.Parse("provider.example:443:fixture_user:fixture:p@host:12");
            Require(row.Kind == null && row.Password == "fixture:p@host:12" && row.ExpectedCandidate == "", "raw_colons");
            var web = ProxyImport.Parse("https://fixture%5Fuser:fixture%253A%40secret@provider.example:443");
            Require(web.Kind == ProxyKind.Https && web.User == "fixture_user" && web.Password == "fixture%3A@secret", "uri_once");
            var socks = ProxyImport.Parse("socks5h://provided.example:1080");
            Require(socks.Kind == ProxyKind.Socks5 && socks.User == "", "authless");
            var user = ProxyImport.Parse("fixture_user:fixture_password@provider.example:443");
            Require(user.Kind == null && user.User == "fixture_user" && user.Password == "fixture_password", "userinfo");
            Require(ProxyImport.Parse("8.8.4.4:443").ExpectedCandidate == "8.8.4.4", "expected_candidate");
            foreach (var invalid in new[] { "a.example:10\nb.example:20", "provider.example:443:user:",
                "https://user:@provider.example:443", "socks4://provider.example:443", "https://user:sec%0Aret@provider.example:443",
                "https://user:sec%ZZret@provider.example:443", "provider.example:65536", "user:secret@[2001:db8::1]:443",
                "provider.example:443,other.example:80", "https://provider.example:443/path" })
            {
                bool denied = false;
                try { ProxyImport.Parse(invalid); }
                catch (RouteException e) { denied = e.Fault == Fault.Input && !e.ToString().Contains(invalid); }
                Require(denied, "invalid_redacted");
            }

            const string fakeSecret = "fixture_secret";
            var failure = Wire.Error(new IOException("raw " + fakeSecret,
                new SocketException(10054)), "provider_connect_reply", None, None) as RouteException;
            string line = Journal.RouteLine(Http, "aws", failure.Stage, failure.Fault.ToString(), 0, failure);
            Require(failure.Code == 10054 && failure.InnerException == null && line.Contains("Http direct aws") &&
                !line.Contains(fakeSecret) && !line.Contains(Http.Host) && !line.Contains(Http.User) && line.Contains(Http.Id), "diagnostic_redaction");
        }

        static async Task FrontProductionPath()
        {
            using (var rsa = RSA.Create())
            using (var service = new Fixture())
            {
                rsa.KeySize = 2048;
                var request = new CertificateRequest("CN=" + ExitMonitor.Sources[0], rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var dns = new SubjectAlternativeNameBuilder();
                foreach (string name in ExitMonitor.Sources) dns.AddDnsName(name);
                request.CertificateExtensions.Add(dns.Build());
                using (var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(15)))
                using (var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx), (string)null, X509KeyStorageFlags.UserKeySet))
                {
                    var facts = new FixtureEvidence();
                    var front = new FrontProxy(facts);
                    var frontConfig = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, Http.User, Http.Password, service.Port, Http.Expected.ToString());
                    var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(Http.User + ":" + Http.Password));
                    Func<Stream, string, string, Task<Stream>> pin = async (wire, host, stage) =>
                    {
                        var tls = new SslStream(wire, false, (sender, remote, chain, errors) => remote != null &&
                            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                            remote.GetCertHashString() == certificate.Thumbprint);
                        try { await tls.AuthenticateAsClientAsync(host, null, SslProtocols.None, false); return tls; }
                        catch { tls.Dispose(); throw; }
                    };
                    foreach (bool viaFront in new[] { false, true })
                    {
                        RouteConfig config = viaFront ? frontConfig : Http;
                        var production = viaFront ? new Upstream(config, front: front) : new Upstream(config, service.Dial);
                        var monitor = new ExitMonitor(config, production, pin);
                        var server = Task.Run(async () =>
                        {
                            foreach (string target in ExitMonitor.Sources)
                                await service.Serve(async stream =>
                                {
                                    if (viaFront)
                                    {
                                        string first = await Wire.Header(stream, 8192, None);
                                        Require(first.StartsWith("CONNECT provider.example:4128 HTTP/1.1\r\n", StringComparison.Ordinal) &&
                                            !first.Contains("Proxy-Authorization") && !first.Contains(auth), "first_connect_no_secret");
                                        await Wire.Write(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", None);
                                    }
                                    string second = await Wire.Header(stream, 8192, None);
                                    Require(second.StartsWith("CONNECT " + target + ":443 HTTP/1.1\r\n", StringComparison.Ordinal) &&
                                        second.Contains("Proxy-Authorization: Basic " + auth), "supplier_auth");
                                    await Wire.Write(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", None);
                                    using (var tls = new SslStream(stream))
                                    {
                                        await tls.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false);
                                        string get = await Wire.Header(tls, 8192, None);
                                        Require(get.Contains("\r\nHost: " + target + "\r\n"), "exit_host");
                                        await Wire.Write(tls, "HTTP/1.0 200 OK\r\nContent-Length: 8\r\n\r\n8.8.4.4\n", None);
                                    }
                                });
                        });
                        var result = await monitor.Check(None);
                        await server;
                        Require(result.Count == 2 && result.State == ExitState.Match, "two_source_match");
                    }
                    Require(facts.Inspections == 4 && facts.Peers == 2, "real_front_checks");
                }
            }
        }

        static async Task FrontStopsBeforeWriting()
        {
            using (var service = new Fixture())
            {
                var cfg = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, Http.User, Http.Password, service.Port, "");
                var facts = new FixtureEvidence();
                facts.OnPeer = () => facts.Owners = new[] { 202 };
                var upstream = new Upstream(cfg, front: new FrontProxy(facts));
                var server = service.Serve(async stream => Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "no_upstream_bytes"));
                await Expect(Fault.FrontOwner, () => upstream.OpenTunnelAsync("test.example", 443, None));
                await server;
            }
            foreach (bool partial in new[] { false, true })
            using (var service = new Fixture())
            {
                var cfg = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, Http.User, Http.Password, service.Port, "");
                var server = service.Serve(async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    if (partial) await Wire.Write(stream, "HTTP/1.1 ", None);
                });
                RouteException fault = null;
                try { using (await new Upstream(cfg, front: new FrontProxy(new FixtureEvidence())).OpenTunnelAsync("test.example", 443, None)) { } }
                catch (RouteException e) { fault = e; }
                await server;
                Require(fault != null && fault.Stage == "front_connect_reply" && fault.Code == 1 &&
                    fault.Progress == (partial ? ReplyProgress.Partial : ReplyProgress.Zero), "front_eof");
            }
            foreach (bool front407 in new[] { false, true })
            using (var service = new Fixture())
            {
                var cfg = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, Http.User, Http.Password, service.Port, "");
                var front = new FrontProxy(new FixtureEvidence());
                var server = service.Serve(async stream =>
                {
                    string first = await Wire.Header(stream, 8192, None);
                    Require(!first.Contains("Proxy-Authorization"), "front_clean");
                    if (!front407)
                    {
                        await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                        Require((await Wire.Header(stream, 8192, None)).Contains("Proxy-Authorization: Basic"), "supplier_auth");
                    }
                    await Wire.Write(stream, "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n", None);
                });
                var result = await new ExitMonitor(cfg, new Upstream(cfg, front: front)).Check(None);
                await server;
                Require(result.Count == 0 && result.Failures[0].Code == 407 && result.Failures[0].Progress == ReplyProgress.Complete &&
                    result.Failures[0].Stage == (front407 ? "front_connect_reply" : "provider_connect_reply") &&
                    result.Failures[1].Stage == "source_skipped", "separate_407_and_stop");
            }
        }
    }
}
