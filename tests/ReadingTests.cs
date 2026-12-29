using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        static string GoodRole { get { return AppSession.Names[0]; } }
        static int OwnPid { get { return Process.GetCurrentProcess().Id; } }
        static ReadingTunnel Bound(Fixture front, FixtureEvidence proof = null, int budget = 8000)
        {
            var inspect = new FrontProxy(proof ?? new FixtureEvidence());
            return new ReadingTunnel(inspect.Verify(front.Port), inspect, budget);
        }

        static ConnectRelay ReadingRelay(Fixture supplier, ReadingTunnel reading, Func<int, string> auth = null,
            ExitGate gate = null, Action<RouteException> failure = null, Action<ReadingEvent> notice = null,
            WebDiagnostics web = null, RouteConfig core = null, Action onCoreDial = null)
        {
            return new ConnectRelay(new Upstream(core ?? Http, (client, host, port) =>
                { if (onCoreDial != null) onCoreDial(); return supplier.Dial(client, host, port); }), auth ?? (p => p == OwnPid ? GoodRole : null),
                (a,b,c,d) => { }, failure ?? (_ => { }), gate, web, reading: reading, readingReport: notice);
        }

        static Task FrontReply(Fixture front, int code = 200, Func<Stream, Task> body = null)
        {
            return front.ServeOwned(OwnPid, async stream =>
            {
                string header = await Wire.Header(stream, 8192, None);
                Require(header == "CONNECT " + Wechat + ":443 HTTP/1.1\r\nHost: " + Wechat + ":443\r\n\r\n",
                    "reading_minimal_front_header");
                if (code != 0) await Wire.Write(stream, "HTTP/1.1 " + code + " fixture\r\n\r\n", None);
                if (body != null) await body(stream);
            }, () => { });
        }

        static Task SupplierReply(Fixture supplier, string target, string authorization, int code = 200)
        {
            return supplier.ServeOwned(OwnPid, async stream =>
            {
                string head = await Wire.Header(stream, 8192, None);
                Require(head.StartsWith("CONNECT " + target + ":443 ") && head.Contains("Proxy-Authorization: Basic " + authorization),
                    "core_handshake_target_and_credentials");
                await Wire.Write(stream, "HTTP/1.1 " + code + " fixture\r\n\r\n", None);
            }, () => { });
        }

        static string Credential(RouteConfig config)
        { return Convert.ToBase64String(Encoding.UTF8.GetBytes(config.User + ":" + config.Password)); }

        static async Task<TcpClient> StartClient(ConnectRelay relay, string host, string extra = "")
        {
            var socket = new TcpClient();
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, relay.Port);
                await Wire.Write(socket.GetStream(), "CONNECT " + host + ":443 HTTP/1.1\r\n" + extra + "\r\n", None);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        }

        static async Task<int> TunnelStatus(TcpClient peer)
        {
            try { return Wire.Status(await Wire.Header(peer.GetStream(), 4096, None)); }
            catch (EndOfStreamException) { return 0; }
            catch (IOException) { return 0; }
        }

        static async Task WaitEmpty(ConnectRelay relay)
        {
            for (int i = 0; i < 100 && relay.TestCounts[0] != 0; i++) await Task.Delay(10);
            Require(relay.TestCounts.SequenceEqual(new int[3]), "relay_all_slots_returned");
        }

        static async Task W01ModeAndProtocol()
        {
            var web = new WebDiagnostics(new FixtureClock());
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, null, web: web))
            {
                relay.Gate(true, false);
                Require(await WebRequest(relay, Wechat) == 403, "w01_strict");
                web.Start(true, false, true);
                Require(await WebRequest(relay, Wechat) == 403 && !supplier.PendingFromThisProcess, "w01_diagnosis_never_grants_permission");
            }
            await OnWindow(form => form.ReadingSettingsFixture());
        }

        static async Task W02CoreMatrix()
        {
            var expectedHosts = new[] {
                "oauth2.googleapis.com", "www.googleapis.com", "cloudcode-pa.googleapis.com",
                "daily-cloudcode-pa.googleapis.com", "aicode.googleapis.com", "businessaicode.googleapis.com",
                "generativelanguage.googleapis.com", "accounts.google.com", "antigravity.google",
                "antigravity.google.com", "oauthaccountmanager.googleapis.com", "storage.googleapis.com",
                "fonts.googleapis.com", "fonts.gstatic.com", "lh3.googleusercontent.com",
                "update.googleapis.com", "dl.google.com", "www.gstatic.com", "www.google.com" };
            Require(new HashSet<string>(expectedHosts).SetEquals(RoutePolicy.CoreHosts), "w02_original_allowlist");
            foreach (bool enable in new[] { false, true })
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                int readingDials = 0;
                var connector = enable ? Bound(front) : null;
                if (connector != null) connector.TestDialing = () => readingDials++;
                using (var relay = ReadingRelay(supplier, connector))
                {
                    relay.Gate(true, false);
                    foreach (string host in expectedHosts)
                    {
                        var serve = SupplierReply(supplier, host, Credential(Http));
                        Require(await WebRequest(relay, host) == 200, "w02_all_core_hosts");
                        await serve;
                    }
                    var deniedSupplier = SupplierReply(supplier, Core, Credential(Http), 407);
                    using (var client = await StartClient(relay, Core))
                        Require(await TunnelStatus(client) == 502, "w02_no_reading_fallback");
                    await deniedSupplier;
                    Require(readingDials == 0 && !front.PendingFromThisProcess, "w02_zero_core_to_reading");
                }
            }

            // A shared first hop still receives distinct targets. The ISP is only the
            // second hop for the core path; the user credential never goes to the front handshake.
            using (var front = new Fixture())
            {
                var proof = new FrontProxy(new FixtureEvidence());
                var snapshot = proof.Verify(front.Port);
                var config = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, Http.User, Http.Password, front.Port, "8.8.4.4");
                using (var relay = new ConnectRelay(new Upstream(config, front: proof, pinned: snapshot),
                    _ => GoodRole,(a,b,c,d)=>{},_=>{},reading:new ReadingTunnel(snapshot, proof)))
                {
                    relay.Gate(true, false);
                    var core = front.ServeOwned(OwnPid, async stream =>
                    {
                        string first = await Wire.Header(stream, 8192, None);
                        Require(first.StartsWith("CONNECT " + Http.Host + ":" + Http.Port + " ") &&
                            !first.Contains("Proxy-Authorization"), "w02_shared_front_isp_target");
                        await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                        string second = await Wire.Header(stream, 8192, None);
                        Require(second.StartsWith("CONNECT " + Core + ":443 ") && second.Contains(Credential(Http)), "w02_shared_nested_core");
                        await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    }, ()=>{});
                    Require(await WebRequest(relay, Core) == 200, "w02_shared_core_success");
                    await core;
                    var article = FrontReply(front);
                    Require(await WebRequest(relay, Wechat) == 200, "w02_shared_wechat_success");
                    await article;
                }
            }
        }

        static async Task W03HalfClose()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front)))
            {
                relay.Gate(true, false);
                var serve = FrontReply(front, 200, async stream =>
                {
                    Require((await Wire.Read(stream, 1, None))[0] == 37, "w03_reading_upstream_body");
                    Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "w03_half_close_forwarded");
                    await Wire.Write(stream, new byte[] { 72 }, None);
                });
                using (var peer = await StartClient(relay, Wechat))
                {
                    Require(await TunnelStatus(peer) == 200, "w03_reading_200");
                    var stream = peer.GetStream();
                    await Wire.Write(stream, new byte[] { 37 }, None);
                    peer.Client.Shutdown(SocketShutdown.Send);
                    Require((await Wire.Read(stream, 1, None))[0] == 72, "w03_reading_downstream_after_half_close");
                    Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "w03_reading_complete");
                }
                await serve;
                Require(!supplier.PendingFromThisProcess, "w03_reading_never_dials_isp");
                await WaitEmpty(relay);
            }
        }

        static async Task W04Secrets()
        {
            var marker = Marker();
            var config = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, "fixture_user", marker, 0, "8.8.4.4");
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front), web: web, core: config))
            {
                relay.Gate(true, false);
                web.Start(true, true, true);
                clock.Millis = 21000; web.Mark();
                var core = SupplierReply(supplier, Core, Credential(config));
                var article = FrontReply(front);
                var jobs = new[] { WebRequest(relay, Core), WebRequest(relay, Wechat, 443,
                    "Proxy-Authorization: " + marker + "\r\nCookie: " + marker + "\r\n") };
                Require((await Task.WhenAll(jobs)).All(x => x == 200), "w04_parallel_positive");
                await Task.WhenAll(core, article);
                await WaitEmpty(relay);
                clock.Millis = 80000;
                string data = web.Summary(false);
                Require(data.Contains("path=reading_clash stage=Stream outcome=Established code=200") &&
                    !data.Contains(marker) && !data.Contains(Credential(config)) && !data.Contains(Wechat), "w04_export_no_credentials");
            }
        }

        static async Task W05Owners()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                string role = null;
                int roadDials = 0, coreDials = 0;
                var connector = Bound(front);
                connector.TestDialing = () => roadDials++;
                using (var relay = ReadingRelay(supplier, connector, _ => role, onCoreDial: () => coreDials++))
                {
                    relay.Gate(true, false);
                    Require(await WebRequest(relay, Wechat) == 403, "w05_unbound_process");
                    role = "independent_tool";
                    Require(await WebRequest(relay, Wechat) == 403, "w05_nonofficial_role");
                    Require(roadDials == 0 && coreDials == 0, "w05_zero_unauthorized_dials");
                    role = GoodRole;
                    var server = FrontReply(front);
                    Require(await WebRequest(relay, Wechat) == 200, "w05_official_positive");
                    await server;
                }
                int snapshots = 0;
                using (var relay = ReadingRelay(supplier, connector, _ => ++snapshots == 1 ? GoodRole : null))
                {
                    relay.Gate(true, false);
                    Require(await WebRequest(relay, Wechat) == 403 && snapshots >= 2 && roadDials == 1, "w05_expiring_role_before_dial");
                }
            }
        }

        static async Task W06Headers()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front)))
            {
                relay.Gate(true, false);
                foreach (var host in new[] { Wechat + ".", Wechat + ".other.example", "weixin.qq.com", "res.wx.qq.com",
                    "mmbiz.qpic.cn", "127.0.0.1", "10.0.0.1", "224.0.0.1", "localhost", "user@" + Wechat,
                    "mp.weixin.qq\u3002com", "mp_weixin.qq.com", "mp..qq.com", "mp.weixin.qq.com:443", "a-.example", "" })
                    Require(await WebRequest(relay, host) == 403, "w06_exact_authority");
                Require(await WebRequest(relay, Wechat, 80) == 403 && !front.PendingFromThisProcess && !supplier.PendingFromThisProcess, "w06_non443_zero_dial");
                using (var socket = new TcpClient())
                {
                    await socket.ConnectAsync(IPAddress.Loopback, relay.Port);
                    await Wire.Write(socket.GetStream(), "GET / HTTP/1.1\r\n\r\n", None);
                    Require(await TunnelStatus(socket) == 403, "w06_method");
                }
                var server = FrontReply(front);
                Require(await WebRequest(relay, "MP.WeIXin.QQ.cOm") == 200, "w06_case_positive");
                await server;
            }
        }

        static async Task W07BoundFront()
        {
            foreach (string change in new[] { "gone", "replaced", "unknown-peer", "different-peer" })
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var evidence = new FixtureEvidence();
                var tunnel = Bound(front, evidence);
                var failures = new List<RouteException>();
                Task server = null;
                if (change == "gone") evidence.Owners = new int[0];
                else if (change == "replaced") { evidence.Proof = VerifiedService(); evidence.Proof.Born++; }
                else
                {
                    evidence.PeerPid = change == "unknown-peer" ? 0 : 202;
                    server = front.ServeOwned(OwnPid, async stream =>
                        Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "w07_zero_front_target_bytes"), () => {});
                }
                using (var relay = ReadingRelay(supplier, tunnel, failure: failures.Add))
                {
                    relay.Gate(true, false);
                    Require(await WebRequest(relay, Wechat) == 502, "w07_hard_or_unknown_refusal");
                    if (server != null) await server;
                    else Require(!front.PendingFromThisProcess, "w07_no_dial_if_listener_changed");
                    Require(!supplier.PendingFromThisProcess && failures.Count == (change == "unknown-peer" ? 0 : 1),
                        "w07_only_confirmed_change_shared");
                    evidence.Owners = new[] {101}; evidence.Proof = VerifiedService(); evidence.PeerPid = 101;
                    var positive = FrontReply(front);
                    Require(await WebRequest(relay, Wechat) == 200, "w07_valid_front_positive");
                    await positive;
                }
            }

            await OnWindow(async form =>
            {
                form.ShowFixture();
                form.ImportFixture("https://8.8.4.4:443", ConnectionMode.Automatic, false);
                form.SetReadingFixture(true);
                int port = 7897, checks = 0;
                form.TestDiscovery = () => new FrontDiscovery { Port = port };
                form.TestInspect = p => Proof(p);
                form.TestConfirm = (request, review) => ConnectionChoice.Connect;
                form.TestReadingConfirm = request => { port++; return true; };
                form.TestProbe = (request, token) => { checks++; return Task.FromResult(Matched(request.Config)); };
                await form.DetectFixture();
                Require(checks == 0 && !form.FixtureCanStart, "w07_confirmation_port_switched");
                form.TestReadingConfirm = request => true;
                await form.DetectFixture();
                Require(checks == 1 && form.ReadingVerifiedFixture, "w07_approved_recheck");
            });
        }

        static async Task W08FaultIsolation()
        {
            var clock = new FixtureClock();
            var gate = new ExitGate(Sample(clock), clock);
            gate.Start();
            var all = new ConcurrentQueue<ReadingEvent>();
            var faults = new ConcurrentQueue<Fault>();
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front, budget: 250), gate: gate,
                failure: e => { faults.Enqueue(e.Fault); gate.Lock(e); }, notice: all.Enqueue))
            {
                var held = supplier.ServeOwned(OwnPid, async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    for (int i = 0; i < 3; i++)
                        await Wire.Write(stream, await Wire.Read(stream, 1, None), None);
                }, () => {});
                using (var core = await StartClient(relay, Core))
                {
                    Require(await TunnelStatus(core) == 200, "w08_core_established");
                    foreach (int code in new[] { 407, 403, 0 })
                    {
                        var article = FrontReply(front, code, code != 0 ? (Func<Stream, Task>)null : async stream =>
                            Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "w08_read_timeout_closes_upstream"));
                        Require(await WebRequest(relay, Wechat) == 502, "w08_local_read_failure");
                        await article;
                        await Wire.Write(core.GetStream(), new byte[] {42}, None);
                        Require((await Wire.Read(core.GetStream(), 1, None))[0] == 42 && gate.Status().Mode == RouteMode.Running,
                            "w08_existing_core_unchanged");
                        var fresh = SupplierReply(supplier, Core, Credential(Http));
                        Require(await WebRequest(relay, Core) == 200, "w08_new_core_unchanged");
                        await fresh;
                    }
                }
                await held;
                Require(faults.Count == 0 && all.Any(x => x.Outcome == ReadingOutcome.Authentication && x.Code == 407) &&
                    all.Any(x => x.Outcome == ReadingOutcome.Rejected && x.Code == 403) &&
                    all.Any(x => x.Outcome == ReadingOutcome.Timeout), "w08_typed_local_outcomes");
                var deniedCore = SupplierReply(supplier, Core, Credential(Http), 407);
                using (var peer = await StartClient(relay, Core))
                    Require(await TunnelStatus(peer) != 200, "w08_core_auth_aborts");
                await deniedCore;
                Require(gate.Status().Mode == RouteMode.Locked && faults.Contains(Fault.Authentication), "w08_core_hard_lock");
            }

            gate = new ExitGate(Sample(clock), clock); gate.Start();
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var proof = new FixtureEvidence();
                var connector = Bound(front, proof);
                proof.Proof = VerifiedService();
                proof.Proof.Born++;
                using (var relay = ReadingRelay(supplier, connector, gate: gate, failure: e => gate.Lock(e)))
                using (var peer = await StartClient(relay, Wechat))
                {
                    Require(await TunnelStatus(peer) != 200 && !front.PendingFromThisProcess && gate.Status().Mode == RouteMode.Locked,
                        "w08_shared_epoch_locks_both_paths");
                }
            }
        }
        static async Task W09Leases()
        {
            var clock = new FixtureClock();
            foreach (string boundary in new[] { "unclassified", "owner", "front", "upstream-ready", "sending-200", "retry", "half-close" })
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var gate = new ExitGate(Sample(clock), clock); gate.Start();
                var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int attempts = 0;
                var core = new Upstream(Http, (client,h,p) => { attempts++; return supplier.Dial(client,h,p); });
                if (boundary == "retry") core.TestRetryWaiting = () => seen.TrySetResult(true);
                using (var relay = new ConnectRelay(core, _ =>
                {
                    if (boundary == "owner")
                    {
                        seen.TrySetResult(true);
                        release.Task.GetAwaiter().GetResult();
                    }
                    return GoodRole;
                }, (a,b,c,d)=>{}, e=> gate.Lock(e), gate, reading: Bound(front)))
                {
                    relay.TestHold = 0;
                    Func<CancellationToken,Task> stopPoint = async token =>
                    {
                        seen.TrySetResult(true);
                        await Task.Delay(Timeout.Infinite, token);
                    };
                    if (boundary == "upstream-ready") relay.TestBeforeReply = stopPoint;
                    if (boundary == "sending-200") relay.TestDuringReply = stopPoint;
                    Task server = null;
                    TcpClient peer = null;
                    Stream heldInput = null;
                    try
                    {
                        if (boundary == "unclassified")
                        {
                            peer = new TcpClient();
                            await peer.ConnectAsync(IPAddress.Loopback, relay.Port);
                            await Wire.Write(peer.GetStream(), "CONNECT ", None);
                            await WaitFor(() => relay.TestCounts[1] == 1, "w09_slow_header_is_pending");
                        }
                        else if (boundary == "owner")
                        {
                            peer = await StartClient(relay, Wechat);
                            await seen.Task;
                        }
                        else if (boundary == "retry")
                        {
                            server = supplier.ServeOwned(OwnPid, async stream => { await Wire.Header(stream, 8192, None); }, () => {});
                            peer = await StartClient(relay, Core);
                            await seen.Task;
                        }
                        else
                        {
                            server = FrontReply(front, boundary == "front" ? 0 : 200, async stream =>
                            {
                                if (boundary == "front") seen.TrySetResult(true);
                                Require(await stream.ReadAsync(new byte[1],0,1) == 0, "w09_outbound_closed");
                                if (boundary == "half-close")
                                {
                                    seen.TrySetResult(true);
                                    await release.Task;
                                }
                            });
                            peer = await StartClient(relay, Wechat);
                            if (boundary == "half-close")
                            {
                                Require(await TunnelStatus(peer) == 200, "w09_half_close_positive");
                                heldInput = peer.GetStream();
                                peer.Client.Shutdown(SocketShutdown.Send);
                            }
                            await seen.Task;
                        }

                        if (boundary == "front")
                        {
                            clock.Millis += ExitGate.Lifetime;
                            Require(gate.Status().Mode == RouteMode.Paused, "w09_tick_revokes_existing_pending");
                        }
                        else if (boundary == "sending-200" || boundary == "half-close")
                            gate.Lock(new RouteException(Fault.Mismatch, "fixture_lock"));
                        else if (boundary == "unclassified") gate.Stop();
                        else gate.Resume();

                        release.TrySetResult(true);
                        if (boundary == "half-close")
                        {
                            int read;
                            try { read = await heldInput.ReadAsync(new byte[1],0,1); }
                            catch (IOException) { read = 0; }
                            Require(read == 0, "w09_hard_closes_existing_input");
                        }
                        else
                        {
                            int status = await TunnelStatus(peer);
                            Require(status == (boundary == "sending-200" || boundary == "unclassified" ? 0 : 503),
                                "w09_revoked_before_local_200_" + boundary);
                        }
                        if (server != null) await server;
                        await WaitEmpty(relay);
                        Require(!supplier.PendingFromThisProcess && !front.PendingFromThisProcess && attempts == (boundary == "retry" ? 1 : 0),
                            "w09_no_stale_dial");
                        if (gate.Status().Mode == RouteMode.Paused)
                        {
                            Require(gate.Apply(gate.TryStart(), Sample(clock)), "w09_first_recheck");
                            clock.Millis += 5000;
                            Require(gate.Apply(gate.TryStart(), Sample(clock)), "w09_second_recheck");
                            relay.TestBeforeReply = relay.TestDuringReply = null;
                            var positive = FrontReply(front);
                            Require(await WebRequest(relay, Wechat) == 200, "w09_new_generation_allowed");
                            await positive;
                        }
                    }
                    finally { release.TrySetResult(true); if (peer != null) peer.Close(); }
                }
            }
            var settleGate = new ExitGate(Sample(clock), clock);
            settleGate.Start();
            var replyComplete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var continuation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front), gate: settleGate))
            {
                relay.TestAfterReply = async token =>
                {
                    replyComplete.SetResult(true);
                    await continuation.Task;
                    token.ThrowIfCancellationRequested();
                };
                var server = FrontReply(front, 200, async stream => await Wire.Write(stream, new byte[] { 90 }, None));
                using (var peer = await StartClient(relay, Wechat))
                {
                    Require(await TunnelStatus(peer) == 200, "w09_acknowledged_200");
                    await replyComplete.Task;
                    settleGate.Resume();
                    continuation.SetResult(true);
                    Require((await Wire.Read(peer.GetStream(), 1, None))[0] == 90, "w09_completed_reply_kept_on_soft_pause");
                }
                await server;
            }
        }

        static async Task WaitFor(Func<bool> ready, string stage)
        {
            for (int i = 0; i < 200; i++)
            {
                if (ready()) return;
                await Task.Delay(10);
            }
            Require(false, stage);
        }

        static async Task W10ExitIsolation()
        {
            await FrontProductionPath();
            await AutomaticAndCurrent();
            var clock = new FixtureClock();
            var gate = new ExitGate(Sample(clock), clock);
            gate.Start();
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front), gate: gate))
            {
                Require(await WebRequest(relay, ExitMonitor.Sources[0]) == 403 &&
                    await WebRequest(relay, ExitMonitor.Sources[1]) == 403, "w10_probe_hosts_not_general_targets");
                clock.Millis = 89000;
                var serve = FrontReply(front);
                Require(await WebRequest(relay, Wechat) == 200, "w10_reading_healthy");
                await serve;
                clock.Millis = 90000;
                relay.TestHold = 0;
                Require(await WebRequest(relay, Core) == 503 && gate.Status().Cause == "evidence_expired" &&
                    !supplier.PendingFromThisProcess, "w10_reading_does_not_refresh_isp_evidence");
            }
        }

        static async Task W11WebEvidence()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front), web: web))
            {
                relay.Gate(true,false);
                web.Start(true,true,true);
                for (int phase = 0; phase < 3; phase++)
                {
                    clock.Millis = new long[] { 10000, 25000, 60000 }[phase];
                    if (phase == 1) Require(web.Mark(), "w11_mark");
                    for (int i = 0; i < 12; i++)
                        Require(await WebRequest(relay, "unlisted.example") == 403, "w11_background_kept_separate");
                    if (phase == 1)
                    {
                        var article = FrontReply(front, 403);
                        Require(await WebRequest(relay, Wechat) == 502, "w11_front_403_vs_local_502");
                        await article;
                    }
                    web.ExitCheck(Sample(clock));
                }
                clock.Millis = 80000;
                string summary = web.Summary(false);
                Require(Occurrences(summary, "已有出口复测 匹配 1 / 其他 0") == 3 &&
                    summary.Contains("path=reading_clash stage=FrontConnect outcome=Rejected code=403") &&
                    summary.Contains("502=1") && !summary.Contains(Wechat) && !web.Summary(true).Contains("403"),
                    "w11_path_and_status_separate");
                string file = Qa("reading-web-export.txt");
                Require(!WebDiagnosisWindow.SaveSummary(file, summary, false, false) && !File.Exists(file) &&
                    WebDiagnosisWindow.SaveSummary(file, summary, true, false), "w11_explicit_export");
                web.Interrupt(WebEnd.SessionEnded);
                Require(!web.HasResults && !new WebDiagnostics(clock).HasResults, "w11_session_isolated");
            }
        }

        static async Task W12NewTargets()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front)))
            {
                relay.Gate(true,false);
                var serve = FrontReply(front, 200, async stream =>
                {
                    var payload = await Wire.Read(stream, 1, None);
                    Require(payload[0] == 65, "w12_payload_opaque");
                    await Wire.Write(stream, "HTTP/1.1 302 Redirect\r\nLocation: https://res.wx.qq.com/example\r\n\r\n", None);
                });
                using (var peer = await StartClient(relay, Wechat))
                {
                    Require(await TunnelStatus(peer) == 200, "w12_one_tunnel");
                    await Wire.Write(peer.GetStream(), new byte[] {65}, None);
                    Require(Wire.Status(await Wire.Header(peer.GetStream(), 8192, None)) == 302, "w12_opaque_forward");
                }
                await serve;
                Require(await WebRequest(relay, Resource) == 403 && !front.PendingFromThisProcess && !supplier.PendingFromThisProcess, "w12_next_target_separate");
            }
        }

        static async Task W13Protection()
        {
            await WakeDuringLaunchAndActiveRoute();
            await FixedAndPinned();
            await ImportLateResults();
        }

        static async Task W14Quotas(List<string> trace)
        {
            var strict = new List<long>();
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, null))
            {
                relay.Gate(true,false);
                var slow = new List<TcpClient>();
                try
                {
                    for (int i = 0; i < 7; i++)
                    {
                        var socket = new TcpClient();
                        slow.Add(socket);
                        await socket.ConnectAsync(IPAddress.Loopback, relay.Port);
                        await Wire.Write(socket.GetStream(), "CONNECT ", None);
                    }
                    await WaitFor(() => relay.TestCounts[1] == 7, "w14_strict_slow_headers");
                    for (int i = 0; i < 4; i++)
                    {
                        var worker = SupplierReply(supplier, Core, Credential(Http));
                        var elapsed = Stopwatch.StartNew();
                        Require(await WebRequest(relay, Core) == 200, "w14_strict_baseline");
                        strict.Add(elapsed.ElapsedMilliseconds);
                        await worker;
                    }
                }
                finally { foreach (var socket in slow) socket.Close(); }
                await WaitEmpty(relay);
            }

            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = ReadingRelay(supplier, Bound(front)))
            {
                relay.Gate(true,false);
                var peers = new List<TcpClient>();
                var held = new List<Task>();
                var slow = new List<TcpClient>();
                var clock = new Stopwatch();
                var on = new List<long>();
                try
                {
                    for (int i = 0; i < 16; i++)
                    {
                        held.Add(FrontReply(front, 200, async stream =>
                            Require(await stream.ReadAsync(new byte[1],0,1) == 0, "w14_close_held_reading")));
                        var peer = await StartClient(relay, Wechat);
                        peers.Add(peer);
                        Require(await TunnelStatus(peer) == 200, "w14_full_reading_positive");
                    }
                    await WaitFor(() => relay.TestCounts[2] == 16, "w14_reading_peak");
                    Require(await WebRequest(relay, Wechat) == 503 && !front.PendingFromThisProcess, "w14_reading_limit_no_dial");
                    for (int i = 0; i < 7; i++)
                    {
                        var head = new TcpClient();
                        slow.Add(head);
                        await head.ConnectAsync(IPAddress.Loopback, relay.Port);
                        await Wire.Write(head.GetStream(), "CONNECT ", None);
                    }
                    await WaitFor(() => relay.TestCounts[1] == 7, "w14_slow_headers");
                    int peak = relay.TestCounts[0];
                    for (int i = 0; i < 4; i++)
                    {
                        var server = SupplierReply(supplier, Core, Credential(Http));
                        clock.Restart();
                        Require(await WebRequest(relay, Core) == 200, "w14_core_reserved_capacity");
                        on.Add(clock.ElapsedMilliseconds);
                        await server;
                    }
                    trace.Add("info|reading_pressure|strict_ms=" + String.Join(",",strict) + "|core_ms=" + String.Join(",",on) + "|open_floor=" + peak + "|reading=16|unclassified=7|core_errors=0");
                    var eighth = new TcpClient(); slow.Add(eighth);
                    await eighth.ConnectAsync(IPAddress.Loopback, relay.Port);
                    await Wire.Write(eighth.GetStream(), "CONNECT ", None);
                    await WaitFor(() => relay.TestCounts[1] == 8, "w14_unclassified_cap");
                    using (var blocked = new TcpClient())
                    {
                        await blocked.ConnectAsync(IPAddress.Loopback, relay.Port);
                        Require(await TunnelStatus(blocked) == 0, "w14_no_admission_before_classification");
                    }
                }
                finally
                {
                    foreach (var peer in peers.Concat(slow)) peer.Close();
                }
                await Task.WhenAll(held);
                await WaitEmpty(relay);
                var good = SupplierReply(supplier, Core, Credential(Http));
                Require(await WebRequest(relay, Core) == 200, "w14_recovered_capacity");
                await good;
            }
        }

        static async Task W15Release()
        {
            for (int i = 0; i < 3; i++)
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var relay = ReadingRelay(supplier, Bound(front, budget: 180));
                try
                {
                    relay.Gate(true,false);
                    Require(await WebRequest(relay, Resource) == 403, "w15_policy_denial_cleanup");
                    var stalled = FrontReply(front, 0, async stream =>
                        Require(await stream.ReadAsync(new byte[1],0,1) == 0, "w15_timeout_no_upstream_linger"));
                    Require(await WebRequest(relay, Wechat) == 502, "w15_timeout_cleanup");
                    await stalled;
                    await WaitEmpty(relay);
                    var article = FrontReply(front, 200, async stream =>
                        Require(await stream.ReadAsync(new byte[1],0,1) == 0, "w15_stop_closes_upstream"));
                    using (var peer = await StartClient(relay, Wechat))
                    {
                        Require(await TunnelStatus(peer) == 200, "w15_new_connection_after_error");
                        relay.Dispose();
                        relay.Dispose();
                        try { Require(await peer.GetStream().ReadAsync(new byte[1],0,1) == 0, "w15_stop_inbound"); }
                        catch (IOException) { }
                    }
                    await article;
                    await relay.Completed;
                    await WaitEmpty(relay);
                }
                finally { relay.Dispose(); }
            }
        }

    }

    sealed partial class MainForm
    {
        internal void SetReadingFixture(bool value) { readingIntent.Checked = value; }
        internal bool ReadingVerifiedFixture { get { return verified != null && verified.ReadingApproved; } }

        internal async Task ReadingSettingsFixture()
        {
            ShowFixture();
            int probes = 0;
            TestProbe = (request, token) => { probes++; return Task.FromResult(SelfTest.ReadingSample(request.Config)); };
            await DetectFixture();
            SelfTest.Require(!detect.Enabled && !settingsDetect.Enabled && !launch.Enabled && probes == 0 &&
                headline.Text == "等待检测" && subline.Text.Contains("选择供应商协议"), "w01_protocol_required");
            ImportFixture("https://8.8.4.4:443", ConnectionMode.Direct, false);
            TestConfirm = (request, review) => ConnectionChoice.Connect;
            SetReadingFixture(true);
            TestReadingConfirm = request => false;
            await DetectFixture();
            SelfTest.Require(probes == 0 && readingIntent.Checked && verified == null, "w01_cancel_no_dial");
            TestReadingConfirm = request => !request.CanBindReading;
            await DetectFixture();
            SelfTest.Require(probes == 1 && verified != null && !verified.ReadingApproved, "w01_explicit_core_only");
            ImportFixture("https://8.8.4.4:443", ConnectionMode.FixedFront, false);
            TestInspect = p => SelfTest.ReadingFront(p);
            TestReadingConfirm = request => request.CanBindReading;
            await DetectFixture();
            SelfTest.Require(probes == 2 && ReadingVerifiedFixture && readingState.Text.Contains("待启动"), "w01_state_verified");
            SetReadingFixture(false);
            SelfTest.Require(verified == null && username.TextLength == 0 && host.Text == "8.8.4.4", "w01_switch_invalidates_evidence");
            SetReadingFixture(true);
            StopRoute();
            SelfTest.Require(!readingIntent.Checked, "w01_stop_resets_intention");
        }
    }

    static partial class SelfTest
    {
        internal static ExitResult ReadingSample(RouteConfig config) { return Matched(config); }
        internal static FrontSnapshot ReadingFront(int port) { return Proof(port); }
    }
}
