using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    sealed class ConnectRelay : IDisposable
    {
        static readonly HashSet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "oauth2.googleapis.com", "www.googleapis.com", "cloudcode-pa.googleapis.com",
            "daily-cloudcode-pa.googleapis.com", "aicode.googleapis.com", "businessaicode.googleapis.com",
            "generativelanguage.googleapis.com", "accounts.google.com", "antigravity.google",
            "antigravity.google.com", "oauthaccountmanager.googleapis.com", "storage.googleapis.com",
            "fonts.googleapis.com", "fonts.gstatic.com", "lh3.googleusercontent.com",
            "update.googleapis.com", "dl.google.com", "www.gstatic.com", "www.google.com"
        };

        readonly TcpListener listener;
        readonly Upstream upstream;
        readonly Func<int, string> authorizer;
        readonly Action<string, string, string, int> report;
        readonly Action<RouteException> failure;
        readonly ExitGate coordinator;
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly Dictionary<TcpClient, bool> clients = new Dictionary<TcpClient, bool>();
        readonly object sync = new object();
        bool ready, disposed;

        internal int Port { get; private set; }
        internal Task Completed { get; private set; }

        internal ConnectRelay(Upstream upstream, Func<int, string> authorizer,
            Action<string, string, string, int> report, Action<RouteException> failure, ExitGate coordinator = null)
        {
            this.upstream = upstream;
            this.authorizer = authorizer;
            this.report = report;
            this.failure = failure;
            this.coordinator = coordinator;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(32);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Completed = Accept();
        }

        internal void Gate(bool open, bool hard)
        {
            lock (sync)
            {
                if (disposed) return;
                ready = open;
                if (!open)
                    foreach (var item in clients)
                        if (hard && item.Value) item.Key.Close();
            }
        }

        async Task Accept()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception)
                {
                    if (!stop.IsCancellationRequested) failure(new RouteException(Fault.Io, "relay_listener"));
                    return;
                }
                lock (sync)
                {
                    if (disposed || clients.Count >= 64) { client.Close(); continue; }
                    clients.Add(client, false);
                }
                var worker = Serve(client);
                GC.KeepAlive(worker);
            }
        }

        async Task Serve(TcpClient client)
        {
            string target = "", role = "unknown";
            Stream stream = null;
            bool committed = false;
            var watch = Stopwatch.StartNew();
            try
            {
                client.NoDelay = true;
                stream = client.GetStream();
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                using (deadline.Token.Register(client.Close))
                {
                    deadline.CancelAfter(4000);
                    string header = await Wire.Header(stream, 8192, deadline.Token).ConfigureAwait(false);
                    var parts = header.Split('\n')[0].TrimEnd('\r').Split(' ');
                    if (parts.Length != 3 || parts[0] != "CONNECT" || (parts[2] != "HTTP/1.1" && parts[2] != "HTTP/1.0"))
                        throw new RouteException(Fault.Restricted, "method");
                    var address = parts[1].Split(':');
                    if (address.Length != 2 || address[1] != "443")
                        throw new RouteException(Fault.Restricted, "port");
                    target = RouteConfig.HostName(address[0]) ?? "";
                    if (!Allowed.Contains(target)) throw new RouteException(Fault.Restricted, "host");
                    var local = (IPEndPoint)client.Client.LocalEndPoint;
                    var remote = (IPEndPoint)client.Client.RemoteEndPoint;
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        int owner = TcpTable.Owner(remote, local);
                        if (owner > 0) role = authorizer(owner);
                        if (role != null && role != "unknown") break;
                        await Task.Delay(65, deadline.Token).ConfigureAwait(false);
                    }
                    if (role == null || role == "unknown") throw new RouteException(Fault.Owner, "relay_owner");
                    deadline.Token.ThrowIfCancellationRequested();
                }

                long ticket;
                lock (sync) ticket = CheckAdmission(client, null);

                using (var tunnel = await upstream.OpenTunnelAsync(target, 443, stop.Token, true).ConfigureAwait(false))
                {
                    lock (sync)
                    {
                        CheckAdmission(client, ticket);
                        clients[client] = true;
                        committed = true;
                    }
                    await Wire.Write(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", stop.Token).ConfigureAwait(false);
                    report(role, target, "connect_ok", (int)watch.ElapsedMilliseconds);
                    var up = Pump(stream, tunnel.Stream, tunnel.Client, stop.Token);
                    var down = Pump(tunnel.Stream, stream, client, stop.Token);
                    var first = await Task.WhenAny(up, down).ConfigureAwait(false);
                    try { await first.ConfigureAwait(false); }
                    catch { client.Close(); tunnel.Client.Close(); }
                    try
                    {
                        await Task.WhenAll(up, down).ConfigureAwait(false);
                        report(role, target, "closed", (int)watch.ElapsedMilliseconds);
                    }
                    catch (Exception)
                    {
                        if (!stop.IsCancellationRequested) report(role, target, "stream_ended", (int)watch.ElapsedMilliseconds);
                    }
                }
            }
            catch (Exception e)
            {
                if (!stop.IsCancellationRequested)
                {
                    var reason = Wire.Error(e, "relay", stop.Token, CancellationToken.None) as RouteException;
                    if (reason != null)
                    {
                        report(role ?? "unknown", target, reason.Fault + "/" + reason.Stage, reason.Code);
                        if (reason.Fault == Fault.Authentication || reason.Fault == Fault.Tls || reason.Fault == Fault.FrontOwner ||
                            reason.Fault == Fault.Update) failure(reason);
                    }
                    if (!committed && stream != null && reason != null && reason.Stage != "client_closed")
                    {
                        try
                        {
                            string status = reason != null && (reason.Fault == Fault.Owner || reason.Fault == Fault.Restricted)
                                ? "403 Forbidden" : reason != null && reason.Fault == Fault.Stale ? "503 Antigravity Route Paused" : "502 Bad Gateway";
                            WriteError(client, stream, status);
                        }
                        catch (Exception) { }
                    }
                }
            }
            finally
            {
                lock (sync) clients.Remove(client);
                client.Close();
            }
        }

        long CheckAdmission(TcpClient client, long? previous)
        {
            if (disposed) throw new OperationCanceledException();
            var socket = client.Client;
            if (socket == null || (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0))
                throw new RouteException(Fault.Io, "client_closed");
            if (coordinator != null) return coordinator.Admit(previous);
            if (!ready) throw new RouteException(Fault.Stale, "relay_gate");
            return 0;
        }

        static void WriteError(TcpClient client, Stream stream, string status)
        {
            client.SendTimeout = 300;
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
            stream.Write(bytes, 0, bytes.Length);
        }

        static async Task Pump(Stream source, Stream destination, TcpClient peer, CancellationToken token)
        {
            var buffer = new byte[16384];
            int read;
            while ((read = await source.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                await destination.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
            try { peer.Client.Shutdown(SocketShutdown.Send); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                ready = false;
                stop.Cancel();
                listener.Stop();
                foreach (var client in clients.Keys) client.Close();
            }
        }
    }

}
