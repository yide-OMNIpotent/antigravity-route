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
        // The web share counts twice: a full share may be checking one newcomer for every idle tunnel it could give up.
        const int UnclassifiedLimit = 8, ReadingLimit = 16, BrowserLimit = 48, CoreReserve = 40,
            TotalLimit = UnclassifiedLimit + ReadingLimit + 2 * BrowserLimit + CoreReserve;
        // A browser keeps finished connections open for minutes. When the web share is full, the longest
        // idle one makes room. A site that still owes an answer gets far longer before it counts as idle.
        const long IdleAfter = 5000, UnansweredAfter = 120000;
        // How long one request may wait, in all, for a paused route to recover.
        const int HoldLimit = 60000;

        sealed class Flow : IDisposable
        {
            internal readonly TcpClient Client;
            readonly CancellationTokenSource pending = new CancellationTokenSource();
            readonly object cancelSync = new object();
            bool finished;
            internal readonly CancellationToken Token;
            internal RelayPath Path;
            internal WebGroup Group;
            internal long Generation;
            internal bool Classified, Revoked, Hard, Sending, Established, Recycled;
            // A pause ended the current attempt before the client got an answer. The request itself goes on.
            internal bool CutShort;
            internal readonly Stopwatch Held = new Stopwatch();
            internal CancellationTokenSource Attempt { get; private set; }
            // Relay clock. The complement (negative) means the browser spoke last. The initial value lies
            // in the far future, so a tunnel is never idle before its first timestamp.
            long lastByte = Int64.MinValue;
            internal Tunnel Tunnel;
            internal volatile Task ReplyWrite;

            internal Flow(TcpClient client) { Client = client; Token = pending.Token; }

            internal void Note(bool fromSite, long now) { Interlocked.Exchange(ref lastByte, fromSite ? now : ~now); }

            // How long this tunnel has been idle, or -1 while it is still of use.
            internal long Idle(long now)
            {
                long mark = Interlocked.Read(ref lastByte);
                long silent = now - (mark < 0 ? ~mark : mark);
                return silent >= (mark < 0 ? UnansweredAfter : IdleAfter) ? silent : -1;
            }

            internal void Abort(Tunnel outbound, bool closeInbound)
            {
                // Socket shutdown and token callbacks run outside the relay/Gate state lock.
                if (outbound != null) Close(outbound.Client);
                if (closeInbound) Close(Client);
                lock (cancelSync) if (!finished)
                {
                    try { pending.Cancel(); }
                    catch (AggregateException) { } // The token has still been cancelled and both captured sockets are handled above.
                }
            }

            // The caller holds the relay lock, so a pause sees either the old attempt or the new one.
            internal CancellationToken Begin()
            {
                lock (cancelSync)
                {
                    if (Attempt != null) Attempt.Dispose();
                    Attempt = CancellationTokenSource.CreateLinkedTokenSource(Token);
                    CutShort = false;
                    Tunnel = null;
                    return Attempt.Token;
                }
            }

            internal void End(CancellationTokenSource attempt, Tunnel outbound)
            {
                if (outbound != null) Close(outbound.Client);
                lock (cancelSync) if (!finished && attempt != null && attempt == Attempt)
                {
                    try { attempt.Cancel(); }
                    catch (AggregateException) { }
                }
            }

            static void Close(TcpClient client)
            {
                try { client.Close(); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }

            public void Dispose()
            {
                Close(Client);
                lock (cancelSync)
                {
                    finished = true;
                    if (Attempt != null) Attempt.Dispose();
                    pending.Dispose();
                }
            }
        }

        readonly TcpListener listener;
        readonly Upstream upstream;
        readonly ReadingTunnel reading;
        readonly BrowserTunnel browser;
        readonly Func<int, string> authorizer;
        readonly Action<string, string, string, int> report;
        readonly Action<RouteException> failure;
        readonly Action<ReadingEvent> readingReport, browserReport;
        readonly ExitGate coordinator;
        readonly WebDiagnostics web;
        readonly Func<int, CancellationToken, WebRole> observeOwner;
        readonly HashSet<Flow> clients = new HashSet<Flow>();
        readonly object sync;
        long manualEpoch;
        bool ready, disposed;
        int unclassified, readingCount, browserCount;

        internal int Port { get; private set; }
        internal Task Completed { get; private set; }
#if ROUTE_TEST
        internal RouteClock TestClock;
        internal static bool TestDetached; // serves only sockets handed to TestServe, no port is opened
        internal long TestHold = -1;
        internal void TestServe(TcpClient client) { Take(client); }
        internal Func<CancellationToken, Task> TestBeforeReply, TestDuringReply, TestAfterReply;
        internal int[] TestCounts { get { lock (sync) return new[] { clients.Count, unclassified, readingCount }; } }
        internal int TestBrowserCount { get { lock (sync) return browserCount; } }
        long Now { get { return (TestClock ?? RouteClock.Live).Now; } }
#else
        static long Now { get { return RouteClock.Live.Now; } }
#endif

        internal ConnectRelay(Upstream upstream, Func<int, string> authorizer,
            Action<string, string, string, int> report, Action<RouteException> failure, ExitGate coordinator = null,
            WebDiagnostics web = null, Func<int, CancellationToken, WebRole> observeOwner = null,
            ReadingTunnel reading = null, Action<ReadingEvent> readingReport = null,
            BrowserTunnel browser = null, Action<ReadingEvent> browserReport = null)
        {
            this.upstream = upstream;
            this.authorizer = authorizer;
            this.report = report;
            this.failure = failure;
            this.coordinator = coordinator;
            this.web = web;
            this.observeOwner = observeOwner;
            this.reading = reading;
            this.readingReport = readingReport;
            this.browser = browser;
            this.browserReport = browserReport;
            sync = coordinator == null ? new object() : coordinator.Sync;
            listener = new TcpListener(IPAddress.Loopback, 0);
            if (coordinator != null) coordinator.Revoked += Revoke;
#if ROUTE_TEST
            if (TestDetached) { Completed = Task.FromResult(0); return; }
#endif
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
                if (!open) { manualEpoch++; Revoke(hard); }
            }
        }

        void Revoke(bool hard)
        {
            // The caller holds sync, also used by ExitGate. Revocation and reply
            // promotion are serialized; queued work only closes captured sockets.
            foreach (var flow in clients)
            {
                if (hard ? flow.Hard : flow.Revoked) continue;
                if (!hard)
                {
                    // A completed write can be visible to the peer before Serve resumes.
                    // Treat it as established only if the transport accepted the whole reply.
                    var reply = flow.ReplyWrite;
                    if (reply != null && reply.Status == TaskStatus.RanToCompletion) flow.Established = true;
                    if (flow.Established) continue;
                }
                var outbound = flow.Tunnel;
                if (!hard && coordinator != null && flow.Classified && flow.Path != RelayPath.Denied && !flow.Sending)
                {
                    flow.CutShort = true;
                    var attempt = flow.Attempt;
                    ThreadPool.QueueUserWorkItem(_ => flow.End(attempt, outbound));
                    continue;
                }
                flow.Revoked = true;
                flow.Hard |= hard;
                bool closeInbound = hard || flow.Sending || !flow.Classified;
                ThreadPool.QueueUserWorkItem(_ => flow.Abort(outbound, closeInbound));
            }
        }

        async Task Accept()
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception)
                {
                    bool unexpected;
                    lock (sync) unexpected = !disposed;
                    if (unexpected) failure(new RouteException(Fault.Io, "relay_listener"));
                    return;
                }
                Take(client);
            }
        }

        void Take(TcpClient client)
        {
            Flow flow = null;
            lock (sync)
            {
                if (!disposed)
                {
                    // Apply clock-based expiry to older flows before admitting this connection.
                    if (coordinator != null) coordinator.Status();
                    if (clients.Count < TotalLimit && unclassified < UnclassifiedLimit)
                    {
                        flow = new Flow(client);
                        clients.Add(flow);
                        unclassified++;
                    }
                    else if (web != null) web.Overflow();
                }
            }
            if (flow == null) { client.Close(); return; }
            GC.KeepAlive(Serve(flow));
        }

        async Task Serve(Flow flow)
        {
            string target = "", role = "unknown";
            Stream stream = null;
            WebDiagnostics.Ticket observed = null;
            long arrived = web == null ? -1 : web.Arrival();
            var watch = Stopwatch.StartNew();
            try
            {
                Exception caught = null;
                try
                {
                    var client = flow.Client;
                    client.NoDelay = true;
                    stream = client.GetStream();
                    string header;
                    using (var parse = CancellationTokenSource.CreateLinkedTokenSource(flow.Token))
                    using (parse.Token.Register(client.Close))
                    {
                        parse.CancelAfter(4000);
                        header = await Wire.Header(stream, 8192, parse.Token).ConfigureAwait(false);
                    }
                    var parts = header.Split('\n')[0].TrimEnd('\r').Split(' ');
                    if (parts.Length != 3 || parts[0] != "CONNECT" || (parts[2] != "HTTP/1.1" && parts[2] != "HTTP/1.0"))
                    {
                        if (web != null) observed = web.Begin(WebGroup.Invalid, RelayPath.Denied, arrived);
                        Reserve(flow, RelayPath.Denied);
                        throw new RouteException(Fault.Restricted, "method");
                    }
                    var address = parts[1].Split(':');
                    if (address.Length != 2 || address[1] != "443")
                    {
                        if (web != null) observed = web.Begin(WebGroup.Invalid, RelayPath.Denied, arrived);
                        Reserve(flow, RelayPath.Denied);
                        throw new RouteException(Fault.Restricted, "port");
                    }
                    target = RoutePolicy.Normalize(address[0]) ?? "";
                    RoutePolicy.BrowserTarget browserTarget;
                    var path = RoutePolicy.Classify(target, reading != null, browser != null, upstream.ProviderHost, out browserTarget);
                    bool reserved = path == RelayPath.Denied && RoutePolicy.IsProtected(target, upstream.ProviderHost);
                    flow.Group = WebDiagnostics.Group(target, path == RelayPath.CoreIsp, true, address[0], reserved);
                    long headerMs = watch.ElapsedMilliseconds;
                    if (web != null) observed = web.Begin(flow.Group, path, arrived);
                    Action<WebStep, long> timing = observed == null ? null : (Action<WebStep, long>)((step, ms) => web.Measure(observed, step, ms));
                    if (timing != null) timing(WebStep.Header, headerMs);
                    Reserve(flow, path);
                    if (path == RelayPath.Denied) throw new RouteException(Fault.Restricted, "host");
                    var socket = client.Client;
                    var local = (IPEndPoint)socket.LocalEndPoint;
                    var remote = (IPEndPoint)socket.RemoteEndPoint;
                    int owner = 0;
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        EnsureNotRevoked(flow);
                        owner = TcpTable.Owner(remote, local);
                        if (owner > 0) role = authorizer(owner);
                        if (RoutePolicy.Authorizes(path, role)) break;
                        await Task.Delay(65, flow.Token).ConfigureAwait(false);
                    }
                    if (!RoutePolicy.Authorizes(path, role)) throw new RouteException(Fault.Owner, "relay_owner");

                    EnsurePeer(socket, remote, local, owner, role, path, false);
                    if (timing != null) timing(WebStep.Caller, watch.ElapsedMilliseconds - headerMs);
                    Action check = () => CheckPending(flow);
                    Action peerCheck = () => EnsurePeer(socket, remote, local, owner, role, path, true);
                    Tunnel opened = null;
                    while (opened == null)
                    {
                        if (await Hold(flow, socket).ConfigureAwait(false)) peerCheck();
                        CancellationToken attempt;
                        lock (sync)
                        {
                            CheckRevocation(flow);
                            flow.Generation = coordinator == null ? (ready ? manualEpoch : DenyPending()) : coordinator.Admit(null);
                            // Only a request that may really go out can cost an idle tunnel its place.
                            if (path == RelayPath.BrowserClash && browserCount > BrowserLimit) RecycleIdle();
                            attempt = flow.Begin();
                        }
                        try { opened = await Establish(flow, path, target, browserTarget, attempt, check, peerCheck, timing).ConfigureAwait(false); }
                        catch (Exception)
                        {
                            // Closing the sockets of a cut attempt can surface as any error. What a pause cut short starts over.
                            if (!StartsOver(flow)) throw;
                        }
                    }
                    using (var tunnel = opened)
                    {
#if ROUTE_TEST
                        if (TestDuringReply != null) await TestDuringReply(flow.Token).ConfigureAwait(false);
#endif
                        check();
                        long replyStart = watch.ElapsedMilliseconds;
                        var reply = flow.ReplyWrite = Wire.Write(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", flow.Token);
                        await reply.ConfigureAwait(false);
#if ROUTE_TEST
                        if (TestAfterReply != null) await TestAfterReply(flow.Token).ConfigureAwait(false);
#endif
                        lock (sync)
                        {
                            CheckRevocation(flow);
                            if (!flow.Established) { CheckPending(flow); flow.Established = true; }
                            flow.Note(true, Now);
                        }
                        long establishedAt = watch.ElapsedMilliseconds;
                        if (timing != null)
                        {
                            timing(WebStep.Reply, establishedAt - replyStart);
                            timing(WebStep.Build, establishedAt);
                        }
                        if (observed != null)
                        {
                            web.Decide(observed, WebDecision.Accepted, WebDiagnostics.AllowedRole(role));
                            web.Response(observed, 200);
                        }
                        if (IsClash(path))
                            FrontEvent(flow, observed, new ReadingEvent(ReadingStage.Stream, ReadingOutcome.Established, 200));
                        else report(role, target, "connect_ok", (int)watch.ElapsedMilliseconds);
                        await Transfer(stream, tunnel, flow, target, role, watch, establishedAt, timing).ConfigureAwait(false);
                    }
                }
                catch (Exception error) { caught = error; }
                if (caught != null)
                    await ReportFailure(flow, stream, target, role, observed, caught).ConfigureAwait(false);
            }
            finally
            {
                if (observed != null) web.Closed(observed);
                lock (sync)
                {
                    clients.Remove(flow);
                    if (!flow.Classified) unclassified--;
                    if (flow.Path == RelayPath.ReadingClash) readingCount--;
                    if (flow.Path == RelayPath.BrowserClash && !flow.Recycled) browserCount--;
                }
                flow.Dispose();
            }
        }

        // One attempt, up to the point where the client may be told that its tunnel is open.
        async Task<Tunnel> Establish(Flow flow, RelayPath path, string target, RoutePolicy.BrowserTarget browserTarget,
            CancellationToken attempt, Action check, Action peerCheck, Action<WebStep, long> timing)
        {
            var tunnel = await Open(path, target, browserTarget, attempt, check, () => { check(); peerCheck(); check(); }, timing).ConfigureAwait(false);
            bool keep = false;
            try
            {
                lock (sync)
                {
                    CheckPending(flow);
                    flow.Tunnel = tunnel;
                }
#if ROUTE_TEST
                if (TestBeforeReply != null) await TestBeforeReply(attempt).ConfigureAwait(false);
#endif
                check();
                peerCheck();
                lock (sync) { CheckPending(flow); flow.Sending = true; }
                keep = true;
                return tunnel;
            }
            finally { if (!keep) tunnel.Dispose(); }
        }

        bool StartsOver(Flow flow)
        { lock (sync) return flow.CutShort && !flow.Revoked && !flow.Hard && !disposed; }

        // While the route is paused a new request waits here instead of failing. It leaves when the client gives up.
        async Task<bool> Hold(Flow flow, Socket socket)
        {
            if (coordinator == null || !coordinator.Waiting) return false;
            int limit = HoldLimit;
#if ROUTE_TEST
            if (TestHold >= 0) limit = (int)TestHold;
#endif
            flow.Held.Start();
            try
            {
                while (flow.Held.ElapsedMilliseconds < limit && coordinator.Waiting)
                {
                    EnsureClient(socket);
                    await Task.Delay(100, flow.Token).ConfigureAwait(false);
                }
            }
            finally { flow.Held.Stop(); }
            return true;
        }

        Task<Tunnel> Open(RelayPath path, string host, RoutePolicy.BrowserTarget target, CancellationToken token,
            Action check, Action frontCheck, Action<WebStep, long> timing)
        {
            switch (path)
            {
                case RelayPath.CoreIsp: return upstream.OpenTunnelAsync(host, 443, token, true, check);
                case RelayPath.ReadingClash: return reading.Open(token, frontCheck, timing);
                case RelayPath.BrowserClash: return browser.Open(target, token, frontCheck, timing);
                default: throw new RouteException(Fault.Restricted, "host");
            }
        }

        static bool IsClash(RelayPath path) { return path == RelayPath.ReadingClash || path == RelayPath.BrowserClash; }

        void Reserve(Flow flow, RelayPath path)
        {
            lock (sync)
            {
                CheckRevocation(flow);
                flow.Classified = true;
                unclassified--;
                // A full web share still accepts as many requests as it has idle tunnels to give up.
                int idle = 0;
                if (path == RelayPath.BrowserClash && browserCount >= BrowserLimit) LongestIdle(out idle);
                if ((path == RelayPath.ReadingClash && readingCount >= ReadingLimit) ||
                    (path == RelayPath.BrowserClash && browserCount >= BrowserLimit + idle))
                    throw new ReadingFailure(ReadingStage.Admission, ReadingOutcome.Busy);
                flow.Path = path;
                if (path == RelayPath.ReadingClash) readingCount++;
                if (path == RelayPath.BrowserClash) browserCount++;
            }
        }

        // The caller holds sync.
        Flow LongestIdle(out int count)
        {
            long now = Now, longest = -1;
            Flow found = null;
            count = 0;
            foreach (var flow in clients)
            {
                if (flow.Path != RelayPath.BrowserClash || !flow.Established || flow.Recycled) continue;
                long silent = flow.Idle(now);
                if (silent < 0) continue;
                count++;
                if (silent > longest) { longest = silent; found = flow; }
            }
            return found;
        }

        // The caller holds sync. The slot is free at once; closing the sockets follows outside the lock.
        void RecycleIdle()
        {
            int count;
            var idle = LongestIdle(out count);
            if (idle == null) throw new ReadingFailure(ReadingStage.Admission, ReadingOutcome.Busy);
            idle.Recycled = true;
            browserCount--;
            if (web != null) web.Recycled();
            var outbound = idle.Tunnel;
            ThreadPool.QueueUserWorkItem(_ => idle.Abort(outbound, true));
        }

        void EnsureNotRevoked(Flow flow) { lock (sync) CheckRevocation(flow); }

        void CheckRevocation(Flow flow)
        {
            if (disposed || flow.Hard) throw new OperationCanceledException();
            if (flow.Revoked) throw new RouteException(Fault.Stale, "relay_gate");
        }

        static long DenyPending() { throw new RouteException(Fault.Stale, "relay_gate"); }

        void CheckPending(Flow flow)
        {
            lock (sync)
            {
                CheckRevocation(flow);
                if (coordinator != null)
                {
                    if (!coordinator.MayContinue(flow.Generation) && !flow.Established) DenyPending();
                }
                else if (!ready || flow.Generation != manualEpoch) DenyPending();
            }
        }

        static void EnsureClient(Socket socket)
        {
            if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                throw new RouteException(Fault.Io, "client_closed");
        }

        void EnsurePeer(Socket socket, IPEndPoint remote, IPEndPoint local, int pid, string role, RelayPath path, bool resolveAgain)
        {
            EnsureClient(socket);
            if (TcpTable.Owner(remote, local) != pid ||
                (resolveAgain && (!RoutePolicy.Authorizes(path, role) || authorizer(pid) != role)))
                throw new RouteException(Fault.Owner, "relay_owner");
        }

        async Task Transfer(Stream stream, Tunnel tunnel, Flow flow, string target, string role, Stopwatch watch,
            long establishedAt, Action<WebStep, long> timing)
        {
            var up = Pump(stream, tunnel.Stream, tunnel.Client, () => flow.Note(false, Now), timing == null ? null :
                (Action)(() => timing(WebStep.FirstUp, watch.ElapsedMilliseconds - establishedAt)));
            var down = Pump(tunnel.Stream, stream, flow.Client, () => flow.Note(true, Now), timing == null ? null :
                (Action)(() => timing(WebStep.FirstDown, watch.ElapsedMilliseconds - establishedAt)));
            var first = await Task.WhenAny(up, down).ConfigureAwait(false);
            try { await first.ConfigureAwait(false); }
            catch { flow.Client.Close(); tunnel.Client.Close(); }
            string result = "closed";
            try { await Task.WhenAll(up, down).ConfigureAwait(false); }
            catch (Exception) { result = "stream_ended"; }
            if (IsClash(flow.Path)) FrontEvent(flow, observed: null, data: new ReadingEvent(ReadingStage.Stream, ReadingOutcome.Closed));
            else report(role, target, result, (int)watch.ElapsedMilliseconds);
        }

        void FrontEvent(Flow flow, WebDiagnostics.Ticket observed, ReadingEvent data)
        {
            if (observed != null) web.Reading(observed, data);
            bool browserEvent = flow.Path == RelayPath.BrowserClash ||
                (data.Outcome == ReadingOutcome.Busy && flow.Path == RelayPath.Denied && flow.Group != WebGroup.WechatMain);
            if (browserEvent)
            {
                if (browserReport != null) browserReport(new ReadingEvent(data.Stage, data.Outcome, data.Code, flow.Group));
            }
            else if (readingReport != null) readingReport(data);
        }

        async Task ReportFailure(Flow flow, Stream stream, string target, string role,
            WebDiagnostics.Ticket observed, Exception error)
        {
            bool invalidated, hard, sending;
            lock (sync)
            {
                invalidated = flow.Revoked;
                hard = disposed || flow.Hard;
                sending = flow.Sending;
                if (invalidated && !hard && flow.Path != RelayPath.Denied && coordinator != null)
                    coordinator.CountRevokedRequest();
            }
            if (hard) return;
            var readFailure = error as ReadingFailure;
            bool readingPath = IsClash(flow.Path) || readFailure != null;
            var reason = invalidated ? new RouteException(Fault.Stale, "relay_gate") :
                Wire.Error(error, "relay", CancellationToken.None, CancellationToken.None) as RouteException;
            if (reason == null) return;

            if (readingPath)
            {
                var detail = reason.Fault == Fault.Stale ? new ReadingEvent(ReadingStage.Admission, ReadingOutcome.Paused) :
                    readFailure != null ? readFailure.Event : new ReadingEvent(ReadingStage.Admission,
                        reason.Fault == Fault.Owner ? ReadingOutcome.IdentityUnknown : ReadingOutcome.Error);
                FrontEvent(flow, observed, detail);
                // A 403/407 from a still verified front is local to the reading path.
                if (!invalidated && ((readFailure != null && readFailure.Shared) || reason.Fault == Fault.Update))
                    failure(reason.Fault == Fault.Update ? reason : new RouteException(Fault.FrontOwner, "reading_shared_front"));
            }
            else
            {
                report(role ?? "unknown", target, reason.Fault + "/" + reason.Stage, reason.Code);
                if (reason.Fault == Fault.Authentication || reason.Fault == Fault.Tls || reason.Fault == Fault.FrontOwner ||
                    reason.Fault == Fault.Update) failure(reason);
            }

            if (observed != null && !flow.Established)
            {
                if (reason.Fault == Fault.Restricted && observed.Group != WebGroup.Invalid)
                {
                    try { await web.NotePolicy(observed, flow.Client, observeOwner).ConfigureAwait(false); }
                    catch (Exception) { web.Decide(observed, WebDecision.Policy, WebRole.Unknown, true); }
                }
                else
                {
                    var decision = observed.Group == WebGroup.Invalid ? WebDecision.Invalid :
                        reason.Fault == Fault.Owner ? WebDecision.Owner : reason.Fault == Fault.Stale ? WebDecision.Paused : WebDecision.RelayError;
                    web.Decide(observed, decision, decision == WebDecision.Invalid ? WebRole.NotChecked : WebDiagnostics.AllowedRole(role));
                }
            }

            if (sending || stream == null || reason.Stage == "client_closed") return;
            try
            {
                bool forbidden = reason.Fault == Fault.Owner || reason.Fault == Fault.Restricted;
                bool paused = reason.Fault == Fault.Stale;
                bool busy = readFailure != null && readFailure.Event.Outcome == ReadingOutcome.Busy;
                string status = forbidden ? "403 Forbidden" : paused ? "503 Antigravity Route Paused" :
                    busy ? "503 Route Capacity" : "502 Bad Gateway";
                WriteError(flow.Client, stream, status);
                if (observed != null) web.Response(observed, forbidden ? 403 : paused || busy ? 503 : 502);
            }
            catch (Exception) { }
        }

        static void WriteError(TcpClient client, Stream stream, string status)
        {
            client.SendTimeout = 300;
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
            stream.Write(bytes, 0, bytes.Length);
        }

        static async Task Pump(Stream source, Stream destination, TcpClient peer, Action moved, Action firstByte)
        {
            var buffer = new byte[16384];
            int read;
            while ((read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            {
                moved();
                if (firstByte != null) { firstByte(); firstByte = null; }
                await destination.WriteAsync(buffer, 0, read).ConfigureAwait(false);
            }
            try { var socket = peer.Client; if (socket != null) socket.Shutdown(SocketShutdown.Send); }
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
                if (coordinator != null) coordinator.Revoked -= Revoke;
                Revoke(true);
            }
            listener.Stop();
        }
    }
}
