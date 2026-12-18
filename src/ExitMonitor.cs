using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    enum ExitState { Confirm, Match, Mismatch, Insufficient, Family }
    sealed class ExitResult
    {
        internal readonly ExitState State;
        internal readonly IPAddress[] Samples;
        internal readonly RouteException[] Failures;
        internal readonly DateTime Time;
        internal readonly long Monotonic;
        internal int Count { get { return Samples.Count(ip => ip != null); } }

        internal ExitResult(IPAddress expected, IPAddress[] samples, RouteException[] failures, RouteClock clock = null)
        {
            clock = clock ?? RouteClock.Live;
            Time = clock.Utc; Monotonic = clock.Now;
            Samples = samples;
            Failures = failures;
            if (samples.Any(ip => ip != null && ip.AddressFamily != AddressFamily.InterNetwork) ||
                failures.Any(e => e != null && e.Fault == Fault.Family)) State = ExitState.Family;
            else if ((expected != null && samples.Any(ip => ip != null && !ip.Equals(expected))) ||
                     (Count == 2 && !samples[0].Equals(samples[1]))) State = ExitState.Mismatch;
            else if (Count < 2) State = ExitState.Insufficient;
            else State = expected == null ? ExitState.Confirm : ExitState.Match;
        }

        internal bool HardFailure
        {
            get { return State == ExitState.Mismatch || State == ExitState.Family || Failures.Any(e => e != null &&
                (e.Fault == Fault.Authentication || e.Fault == Fault.Tls || e.Fault == Fault.FrontOwner)); }
        }

        internal static string Mask(IPAddress ip)
        {
            if (ip == null) return "—";
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 ? b[0] + "." + b[1] + ".*.*" : "IPv6";
        }
    }

    sealed class ExitMonitor
    {
        internal static readonly string[] Sources = { "api.ipify.org", "checkip.amazonaws.com" };
        readonly RouteConfig config;
        readonly Upstream upstream;
#if ROUTE_TEST
        readonly Func<Stream, string, string, Task<Stream>> tlsClient;
        internal ExitMonitor(RouteConfig config, Upstream upstream, Func<Stream, string, string, Task<Stream>> tlsClient = null)
        { this.config = config; this.upstream = upstream; this.tlsClient = tlsClient ?? Wire.Tls; }
#else
        internal ExitMonitor(RouteConfig config, Upstream upstream)
        { this.config = config; this.upstream = upstream; }
#endif

        internal async Task<ExitResult> Check(CancellationToken token, Action<int> progress = null)
        {
            var samples = new IPAddress[Sources.Length];
            var failures = new RouteException[Sources.Length];
            for (int i = 0; i < Sources.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (progress != null) progress(i);
                try { samples[i] = await Probe(Sources[i], token).ConfigureAwait(false); }
                catch (RouteException e)
                {
                    failures[i] = e;
                    if (e.Fault == Fault.Authentication || e.Fault == Fault.Tls || e.Fault == Fault.FrontOwner)
                    {
                        for (int j = i + 1; j < Sources.Length; j++) failures[j] = new RouteException(Fault.Insufficient, "source_skipped");
                        break;
                    }
                }
                if (config.Expected != null && samples[i] != null && !samples[i].Equals(config.Expected))
                {
                    for (int j = i + 1; j < Sources.Length; j++) failures[j] = new RouteException(Fault.Insufficient, "source_skipped");
                    break;
                }
            }
            return new ExitResult(config.Expected, samples, failures);
        }

        async Task<IPAddress> Probe(string host, CancellationToken token)
        {
            var step = new HandshakeStep("exit_connect");
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    using (var tunnel = await upstream.OpenTunnelAsync(host, 443, deadline.Token).ConfigureAwait(false))
                    using (deadline.Token.Register(tunnel.Client.Close))
                    {
                        step.Enter("exit_tls");
#if ROUTE_TEST
                        using (var tls = await tlsClient(tunnel.Stream, host, step.Stage).ConfigureAwait(false))
#else
                        using (var tls = await Wire.Tls(tunnel.Stream, host, step.Stage).ConfigureAwait(false))
#endif
                        {
                            step.Enter("exit_http");
                            await Wire.Write(tls, "GET / HTTP/1.0\r\nHost: " + host + "\r\nConnection: close\r\n\r\n", deadline.Token).ConfigureAwait(false);
                            string header = await Wire.Header(tls, 8192, deadline.Token, step).ConfigureAwait(false);
                            int status = Wire.Status(header, step.Stage);
                            if (status != 200) throw new RouteException(Fault.Target, step.Stage, status)
                                { RetryAfterSeconds = status == 429 || status == 503 ? RetryAfter(header) : 0 };
                            string body = await Response(tls, header, deadline.Token).ConfigureAwait(false);
                            step.Enter("exit_address");
                            return ParseAddress(body);
                        }
                    }
                }
                catch (Exception e) { throw step.Describe(e, token, deadline.Token, "probe_budget"); }
            }
        }

        static int RetryAfter(string header)
        {
            const string name = "Retry-After:";
            string line = header.Split('\n').FirstOrDefault(s => s.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (line == null) return 0;
            string value = line.Substring(name.Length).Trim();
            int seconds;
            if (Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                return Math.Max(0, Math.Min(3600, seconds));
            DateTimeOffset date;
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date)) return 0;
            return (int)Math.Max(0, Math.Min(3600, Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds)));
        }

        internal static IPAddress ParseAddress(string body)
        {
            string value = body.Trim();
            IPAddress ip;
            if (!IPAddress.TryParse(value, out ip))
                throw new RouteException(Fault.Protocol, "exit_address");
            if (ip.AddressFamily != AddressFamily.InterNetwork)
                throw new RouteException(Fault.Family, "exit_address");
            if (ip.ToString() != value || !AddressRules.Public(ip))
                throw new RouteException(Fault.Protocol, "exit_address");
            return ip;
        }

        static async Task<string> Response(Stream stream, string header, CancellationToken token)
        {
            var fields = header.Split(new[] { "\r\n" }, StringSplitOptions.None).Skip(1)
                .Where(line => line.Contains(":")).Select(line => line.Split(new[] { ':' }, 2)).ToArray();
            var transfer = fields.Where(x => x[0].Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)).ToArray();
            var lengths = fields.Where(x => x[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).ToArray();
            byte[] body = new byte[128];
            int size = 0;
            if (transfer.Length != 0)
            {
                if (transfer.Length != 1 || lengths.Length != 0 || !transfer[0][1].Trim().Equals("chunked", StringComparison.OrdinalIgnoreCase))
                    throw new RouteException(Fault.Protocol, "exit_encoding");
                while (true)
                {
                    string line = "";
                    while (!line.EndsWith("\r\n", StringComparison.Ordinal) && line.Length < 64)
                        line += (char)(await Wire.Read(stream, 1, token).ConfigureAwait(false))[0];
                    int chunk;
                    if (!line.EndsWith("\r\n", StringComparison.Ordinal) ||
                        !Int32.TryParse(line.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out chunk) ||
                        chunk < 0 || chunk > body.Length - size)
                        throw new RouteException(Fault.Protocol, "exit_length");
                    if (chunk == 0) break;
                    Array.Copy(await Wire.Read(stream, chunk, token).ConfigureAwait(false), 0, body, size, chunk);
                    size += chunk;
                    if (!Encoding.ASCII.GetString(await Wire.Read(stream, 2, token).ConfigureAwait(false)).Equals("\r\n", StringComparison.Ordinal))
                        throw new RouteException(Fault.Protocol, "exit_encoding");
                }
            }
            else if (lengths.Length != 0)
            {
                if (lengths.Length != 1 || !Int32.TryParse(lengths[0][1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out size) || size > body.Length)
                    throw new RouteException(Fault.Protocol, "exit_length");
                body = await Wire.Read(stream, size, token).ConfigureAwait(false);
            }
            else
            {
                int received;
                while (size < body.Length && (received = await stream.ReadAsync(body, size, body.Length - size, token).ConfigureAwait(false)) != 0)
                    size += received;
                if (size == body.Length) throw new RouteException(Fault.Protocol, "exit_length");
            }
            return Encoding.ASCII.GetString(body, 0, size);
        }
    }
}
