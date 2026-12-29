using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    enum ProxyKind { Https, Http, Socks5, Current }
    enum Fault { Input, Permission, Refused, Timeout, Io, Tls, Authentication, Target, Protocol, FrontOwner, FrontConnect, Insufficient, Mismatch, Family, Restricted, AppActive, Signature, Owner, Bypass, Update, Stale, Storage }

    enum ReplyProgress { None, Zero, Partial, Complete }

    sealed class HandshakeStep
    {
        readonly System.Diagnostics.Stopwatch total = System.Diagnostics.Stopwatch.StartNew();
        long begin;
        internal string Stage { get; private set; }
        internal ReplyProgress Progress { get; set; }
        internal HandshakeStep(string stage) { Enter(stage); }
        internal void Enter(string stage)
        { Stage = stage; Progress = ReplyProgress.None; begin = total.ElapsedMilliseconds; }

        internal Exception Describe(Exception exception, CancellationToken user, CancellationToken budget, string timeout)
        {
            var result = Wire.Error(exception, Stage, user, budget);
            var error = result as RouteException;
            if (error == null || error.Timed) return result;
            error.Progress = Progress;
            error.Elapsed = total.ElapsedMilliseconds;
            error.StageElapsed = error.Elapsed - begin;
            error.Timed = true;
            error.Deadline = error.Fault == Fault.Timeout ? (budget.IsCancellationRequested ? timeout : "socket") : "-";
            return error;
        }
    }

    sealed class RouteException : Exception
    {
        internal readonly Fault Fault;
        internal readonly int Code;
        internal readonly string Stage;
        internal string Evidence;
        internal bool IdentityChanged;
        internal int RetryAfterSeconds;
        internal ReplyProgress Progress;
        internal long Elapsed, StageElapsed;
        internal int Attempt = 1;
        internal bool Timed;
        internal string Deadline = "-";
        internal RouteException(Fault fault, string stage, int code = 0)
        { Fault = fault; Stage = stage; Code = code; }
    }

    sealed class RouteConfig
    {
        internal readonly ProxyKind Kind;
        internal readonly string Host, User, Password, Id;
        internal readonly int Port, Front;
        internal readonly IPAddress Expected;

        internal RouteConfig(ProxyKind kind, string host, int port, string user, string password, int front, string expected)
        {
            Kind = kind;
            Host = HostName(host);
            Port = port;
            Front = front;
            User = user ?? "";
            Password = password ?? "";
            Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            if (!String.IsNullOrWhiteSpace(expected))
            {
                IPAddress ip;
                if (!IPAddress.TryParse(expected.Trim(), out ip) || ip.AddressFamily != AddressFamily.InterNetwork || !AddressRules.Public(ip))
                    throw new RouteException(Fault.Input, "expected_ipv4");
                Expected = ip;
            }
            if (kind == ProxyKind.Current) return;
            if (port < 1 || port > 65535 || front < 0 || front > 65535 || host == null ||
                Host == null || Host == "localhost" || Host.EndsWith(".localhost", StringComparison.Ordinal) ||
                (String.IsNullOrEmpty(User) != String.IsNullOrEmpty(Password)) ||
                User.Any(Char.IsControl) || Password.Any(Char.IsControl) ||
                (kind != ProxyKind.Socks5 && User.Contains(":")) ||
                Encoding.UTF8.GetByteCount(User) > 255 || Encoding.UTF8.GetByteCount(Password) > 255)
                throw new RouteException(Fault.Input, "provider");
            IPAddress address;
            if (IPAddress.TryParse(Host, out address) && (!AddressRules.Public(address) || address.AddressFamily == AddressFamily.InterNetworkV6))
                throw new RouteException(Fault.Input, "provider");
            if (!Host.Contains(".")) throw new RouteException(Fault.Input, "provider");
        }

        internal string Identity { get { return Kind + "|" + Host + "|" + Port + "|" + Front; } }

        internal static string HostName(string input)
        {
            if (String.IsNullOrWhiteSpace(input)) return null;
            try
            {
                string host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(input.Trim()).ToLowerInvariant();
                return host.Length <= 253 && !host.EndsWith(".", StringComparison.Ordinal) &&
                    Uri.CheckHostName(host) != UriHostNameType.Unknown ? host : null;
            }
            catch (ArgumentException) { return null; }
        }
    }

    static class AddressRules
    {
        internal static bool Public(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            var b = ip.GetAddressBytes();
            if (b.Length == 16) return (b[0] & 0xe0) == 0x20 && !ip.IsIPv6Teredo;
            return b[0] > 0 && b[0] < 224 && b[0] != 10 && b[0] != 127 &&
                !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
                !(b[0] == 192 && (b[1] == 168 || (b[1] == 0 && (b[2] == 0 || b[2] == 2)))) &&
                !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) &&
                !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || (b[1] == 51 && b[2] == 100))) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }

        internal static bool Loopback(IPAddress ip)
        { return IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip); }
    }

    sealed class Tunnel : IDisposable
    {
        internal readonly TcpClient Client;
        internal readonly Stream Stream;
        internal Tunnel(TcpClient client, Stream stream) { Client = client; Stream = stream; }
        public void Dispose() { Client.Close(); Stream.Dispose(); }
    }

    sealed class Upstream
    {
        // Only a tunnel that carries no data yet is dialled again. The pauses add up to 12.7 s.
        const int Tries = 8, NoMoreTriesAfter = 20000;
        internal string ProviderHost { get { return config.Host; } }
        readonly RouteConfig config;
#if ROUTE_TEST
        readonly Func<TcpClient, string, int, Task> testDial;
        internal Action TestRetryWaiting;
        internal Func<int, Task> TestRetryPause;
#endif
        readonly FrontProxy front;
        readonly FrontSnapshot pinned;
        readonly Action<string, string> evidence;

        internal Upstream(RouteConfig config,
#if ROUTE_TEST
            Func<TcpClient, string, int, Task> testDial = null, FrontProxy front = null,
#endif
            Action<string, string> evidence = null, FrontSnapshot pinned = null)
        {
            this.config = config;
            this.evidence = evidence;
            this.pinned = pinned;
#if ROUTE_TEST
            this.testDial = testDial;
            this.front = front ?? FrontProxy.Live;
#else
            front = FrontProxy.Live;
#endif
        }

        internal async Task<Tunnel> OpenTunnelAsync(string target, int port, CancellationToken token, bool retry = false, Action ensure = null)
        {
            var spent = System.Diagnostics.Stopwatch.StartNew();
            int timeouts = 0;
            for (int attempt = 1; ; attempt++)
            {
                RouteException error;
                try { return await OpenOnceAsync(target, port, token, ensure).ConfigureAwait(false); }
                catch (RouteException e) { error = e; }
                error.Attempt = attempt;
                if (error.Fault == Fault.Timeout) timeouts++;
                if (!retry || !Transient(error) || attempt == Tries || timeouts == 2 || spent.ElapsedMilliseconds >= NoMoreTriesAfter)
                    throw error;
                if (ensure != null) ensure();
                NoteRetry(error);
#if ROUTE_TEST
                if (TestRetryWaiting != null) TestRetryWaiting();
#endif
                int pause = Math.Min(4000, 150 << (attempt - 1));
#if ROUTE_TEST
                if (TestRetryPause != null) await TestRetryPause(pause).ConfigureAwait(false);
                else
#endif
                await Task.Delay(pause, token).ConfigureAwait(false);
            }
        }

        // The line was cut or stayed silent. A refused login, a wrong certificate or an answer from the other side is not that.
        internal static bool Transient(RouteException error)
        { return error.Fault == Fault.Timeout || error.Fault == Fault.Io || error.Fault == Fault.Refused; }

        internal void NoteRetry(RouteException error)
        { if (evidence != null) evidence("line_retry", error.Fault + "/" + error.Stage); }

        async Task<Tunnel> OpenOnceAsync(string target, int port, CancellationToken token, Action ensure)
        {
            if (ensure != null) ensure();
            token.ThrowIfCancellationRequested();
            var client = new TcpClient(AddressFamily.InterNetwork);
            var step = new HandshakeStep("provider_tcp");
            bool established = false;
            Stream stream = null;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (timeout.Token.Register(client.Close))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    client.NoDelay = true;
                    if (config.Kind == ProxyKind.Current)
                    {
                        step.Enter("current_connect");
                        await Dial(client, target, port, timeout.Token, ensure).ConfigureAwait(false);
                    }
                    else if (config.Front != 0)
                    {
                        step.Enter("front_owner");
                        FrontSnapshot owner;
                        if (pinned == null) owner = front.Verify(config.Front);
                        else
                        {
                            owner = front.Inspect(config.Front);
                            if (!pinned.Same(owner)) throw new RouteException(Fault.FrontOwner, "front_peer_changed", owner.Code);
                        }
                        if (evidence != null) evidence("front_owner", owner.Summary);
                        step.Enter("front_tcp");
                        await Dial(client, "127.0.0.1", config.Front, timeout.Token, ensure).ConfigureAwait(false);
                        step.Enter("front_peer");
                        await front.VerifyConnected(client, owner, timeout.Token).ConfigureAwait(false);
                        if (evidence != null) evidence("front_peer", "verified");
                    }
                    else await Dial(client, config.Host, config.Port, timeout.Token, ensure).ConfigureAwait(false);

                    stream = client.GetStream();
                    if (config.Kind != ProxyKind.Current)
                    {
                        if (config.Front != 0)
                        {
                            await Wire.Connect(stream, config.Host, config.Port, "", "", "front_connect_reply", timeout.Token, step, ensure).ConfigureAwait(false);
                        }
                        if (config.Kind == ProxyKind.Https)
                        {
                            step.Enter("provider_tls");
                            if (ensure != null) ensure();
                            timeout.Token.ThrowIfCancellationRequested();
                            stream = await Wire.Tls(stream, config.Host, step.Stage).ConfigureAwait(false);
                        }

                        if (config.Kind == ProxyKind.Socks5)
                            await Wire.Socks(stream, target, port, config.User, config.Password, timeout.Token, step, ensure).ConfigureAwait(false);
                        else
                            await Wire.Connect(stream, target, port, config.User, config.Password, "provider_connect_reply", timeout.Token, step, ensure).ConfigureAwait(false);
                    }
                    if (ensure != null) ensure();
                    timeout.Token.ThrowIfCancellationRequested();
                    established = true;
                    return new Tunnel(client, stream);
                }
                catch (Exception e) { throw step.Describe(e, token, timeout.Token, "route_budget"); }
                finally
                {
                    if (!established)
                    {
                        client.Close();
                        if (stream != null)
                            try { stream.Dispose(); }
                            catch (IOException) { }
                    }
                }
            }
        }

        async Task Dial(TcpClient client, string host, int port, CancellationToken token, Action ensure)
        {
            if (ensure != null) ensure();
            token.ThrowIfCancellationRequested();
#if ROUTE_TEST
            if (testDial != null) { await testDial(client, host, port).ConfigureAwait(false); return; }
#endif
            var lookup = Dns.GetHostAddressesAsync(host);
            var cancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IPAddress[] addresses;
            using (token.Register(() => cancel.TrySetResult(true)))
            {
                if (await Task.WhenAny(lookup, cancel.Task).ConfigureAwait(false) != lookup)
                {
                    var ignored = lookup.ContinueWith(t => GC.KeepAlive(t.Exception), TaskContinuationOptions.OnlyOnFaulted);
                    GC.KeepAlive(ignored);
                    token.ThrowIfCancellationRequested();
                }
                addresses = await lookup.ConfigureAwait(false);
            }
            bool front = host == "127.0.0.1" && config.Front != 0;
            var allowed = addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork &&
                (front ? ip.Equals(IPAddress.Loopback) : AddressRules.Public(ip))).ToArray();
            if (allowed.Length == 0) throw new RouteException(Fault.Target, "dns_address");
            if (ensure != null) ensure();
            token.ThrowIfCancellationRequested();
            await client.ConnectAsync(allowed, port).ConfigureAwait(false);
        }
    }

    static class Wire
    {
        internal static Exception Error(Exception e, string stage, CancellationToken outer, CancellationToken deadline)
        {
            if (outer.IsCancellationRequested) return new OperationCanceledException(outer);
            if (deadline.IsCancellationRequested) return new RouteException(Fault.Timeout, stage);
            if (e is RouteException) return e;
            if (e is AuthenticationException)
                return new RouteException(Fault.Tls, stage);
            for (Exception current = e; current != null; current = current.InnerException)
            {
                var sock = current as SocketException;
                if (sock == null) continue;
                Fault fault = Fault.Io;
                if (sock.SocketErrorCode == SocketError.AccessDenied) fault = Fault.Permission;
                if (sock.SocketErrorCode == SocketError.ConnectionRefused) fault = Fault.Refused;
                if (sock.SocketErrorCode == SocketError.TimedOut) fault = Fault.Timeout;
                return new RouteException(fault, stage, sock.NativeErrorCode);
            }
            return new RouteException(Fault.Io, stage, e is EndOfStreamException ? 1 : 0);
        }

        internal static async Task<Stream> Tls(Stream stream, string name, string stage)
        {
            SslPolicyErrors policy = SslPolicyErrors.None;
            var ssl = new SslStream(stream, false, (sender, cert, chain, errors) =>
            {
                policy = errors;
                return errors == SslPolicyErrors.None;
            });
            try
            {
                await ssl.AuthenticateAsClientAsync(name, null, SslProtocols.None, true).ConfigureAwait(false);
                return ssl;
            }
            catch
            {
                ssl.Dispose();
                if (policy != SslPolicyErrors.None) throw new RouteException(Fault.Tls, stage, (int)policy);
                throw;
            }
        }

        internal static async Task<byte[]> Read(Stream stream, int count, CancellationToken token, HandshakeStep step = null, bool continuation = false)
        {
            byte[] result = new byte[count];
            if (step != null) step.Progress = continuation ? ReplyProgress.Partial : ReplyProgress.Zero;
            for (int offset = 0; offset < count;)
            {
                int read = await stream.ReadAsync(result, offset, count - offset, token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
                if (step != null) step.Progress = ReplyProgress.Partial;
            }
            if (step != null) step.Progress = ReplyProgress.Complete;
            return result;
        }

        internal static Task Write(Stream stream, byte[] bytes, CancellationToken token)
        { return stream.WriteAsync(bytes, 0, bytes.Length, token); }

        internal static Task Write(Stream stream, string ascii, CancellationToken token)
        { return Write(stream, Encoding.ASCII.GetBytes(ascii), token); }

        internal static async Task<string> Header(Stream stream, int limit, CancellationToken token, HandshakeStep step = null)
        {
            byte[] newline = { 13, 10, 13, 10 };
            var bytes = new byte[limit];
            if (step != null) step.Progress = ReplyProgress.Zero;
            for (int offset = 0, end = 0; offset < limit; offset++)
            {
                if (await stream.ReadAsync(bytes, offset, 1, token).ConfigureAwait(false) == 0)
                    throw new EndOfStreamException();
                if (step != null) step.Progress = ReplyProgress.Partial;
                byte value = bytes[offset];
                if (value == newline[end]) end++;
                else end = value == 13 ? 1 : 0;
                if (end == newline.Length)
                {
                    if (step != null) step.Progress = ReplyProgress.Complete;
                    return Encoding.ASCII.GetString(bytes, 0, offset + 1);
                }
            }
            throw new RouteException(Fault.Protocol, step == null ? "header_limit" : step.Stage);
        }

        internal static int Status(string header, string stage = "http_status")
        {
            string[] parts = header.Split('\n')[0].TrimEnd('\r').Split(' ');
            int status;
            if (parts.Length < 2 || (parts[0] != "HTTP/1.0" && parts[0] != "HTTP/1.1") ||
                parts[1].Length != 3 || !Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out status))
                throw new RouteException(Fault.Protocol, stage);
            return status;
        }

        internal static async Task Connect(Stream stream, string target, int port, string user, string password, string stage, CancellationToken token, HandshakeStep step = null, Action ensure = null)
        {
            if (step != null) step.Enter(stage);
            if (ensure != null) ensure();
            token.ThrowIfCancellationRequested();
            string authority = target + ":" + port;
            string auth = user == "" ? "" : "Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)) + "\r\n";
            await Write(stream, "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n" + auth + "\r\n", token).ConfigureAwait(false);
            int status = Status(await Header(stream, 16384, token, step).ConfigureAwait(false), stage);
            if (status == 407) throw new RouteException(Fault.Authentication, stage, status);
            if (status < 200 || status >= 300)
                throw new RouteException(stage.StartsWith("front_connect", StringComparison.Ordinal) ? Fault.FrontConnect : Fault.Target, stage, status);
        }

        internal static async Task Socks(Stream stream, string target, int port, string user, string password, CancellationToken token, HandshakeStep step, Action ensure = null)
        {
            step.Enter("socks_method_reply");
            byte method = user == "" ? (byte)0 : (byte)2;
            if (ensure != null) ensure();
            token.ThrowIfCancellationRequested();
            await Write(stream, new byte[] { 5, 1, method }, token).ConfigureAwait(false);
            byte[] reply = await Read(stream, 2, token, step).ConfigureAwait(false);
            if (reply[0] != 5) throw new RouteException(Fault.Protocol, step.Stage, reply[0]);
            if (reply[1] != method) throw new RouteException(Fault.Authentication, step.Stage, reply[1]);
            if (method == 2)
            {
                step.Enter("socks_auth_reply");
                var name = Encoding.UTF8.GetBytes(user);
                var secret = Encoding.UTF8.GetBytes(password);
                if (ensure != null) ensure();
                token.ThrowIfCancellationRequested();
                await Write(stream, new byte[] { 1, (byte)name.Length }.Concat(name).Concat(new byte[] { (byte)secret.Length }).Concat(secret).ToArray(), token).ConfigureAwait(false);
                reply = await Read(stream, 2, token, step).ConfigureAwait(false);
                if (reply[0] != 1) throw new RouteException(Fault.Protocol, step.Stage, reply[0]);
                if (reply[1] != 0) throw new RouteException(Fault.Authentication, step.Stage, reply[1]);
            }
            step.Enter("socks_connect_reply");
            byte[] host = Encoding.ASCII.GetBytes(target);
            if (ensure != null) ensure();
            token.ThrowIfCancellationRequested();
            await Write(stream, new byte[] { 5, 1, 0, 3, (byte)host.Length }.Concat(host).Concat(new byte[] { (byte)(port >> 8), (byte)port }).ToArray(), token).ConfigureAwait(false);
            reply = await Read(stream, 4, token, step).ConfigureAwait(false);
            if (reply[0] != 5 || reply[2] != 0) throw new RouteException(Fault.Protocol, step.Stage);
            if (reply[1] != 0) throw new RouteException(Fault.Target, step.Stage, reply[1]);
            int length = reply[3] == 1 ? 4 : reply[3] == 4 ? 16 : 0;
            if (reply[3] == 3) length = (await Read(stream, 1, token, step, true).ConfigureAwait(false))[0];
            if (length == 0) throw new RouteException(Fault.Protocol, step.Stage);
            await Read(stream, length + 2, token, step, true).ConfigureAwait(false);
        }
    }
}
