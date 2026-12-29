using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        const string Ncbi = "www.ncbi.nlm.nih.gov";
        static readonly string[] Science = { Ncbi, "pubmed.ncbi.nlm.nih.gov", "pmc.ncbi.nlm.nih.gov", "ncbi.nlm.nih.gov", "cdn.ncbi.nlm.nih.gov" };
        static readonly string[] OtherWeb = { "www.bing.com", "doi.org", "www.iana.org", "www.nature.com", "cdn.jsdelivr.net", "developers.google.com" };

        static BrowserTunnel BoundBrowser(Fixture front, FixtureEvidence evidence = null, int budget = 8000)
        {
            var proof = new FrontProxy(evidence ?? new FixtureEvidence());
            return new BrowserTunnel(proof.Verify(front.Port), proof, budget);
        }

        static ConnectRelay BrowserRelay(Fixture supplier, BrowserTunnel browser = null, ReadingTunnel reading = null,
            Func<int, string> authorizer = null, ExitGate gate = null, Action<RouteException> onFault = null,
            Action<ReadingEvent> onWeb = null, WebDiagnostics diagnostics = null, Action onIspDial = null)
        {
            return new ConnectRelay(new Upstream(Http, (client, host, port) =>
            {
                if (onIspDial != null) onIspDial();
                return supplier.Dial(client, host, port);
            }), authorizer ?? (pid => pid == OwnPid ? GoodRole : null),
                (role, host, result, code) => { }, onFault ?? (e => { }),
                gate, diagnostics, reading: reading, browser: browser, browserReport: onWeb);
        }

        static Task WebReply(Fixture front, string host, int code = 200, Func<Stream, Task> body = null)
        {
            return front.ServeOwned(OwnPid, async stream =>
            {
                string header = await Wire.Header(stream, 8192, None);
                Require(header == "CONNECT " + host + ":443 HTTP/1.1\r\nHost: " + host + ":443\r\n\r\n", "browser_exact_minimal_target");
                if (code != 0) await Wire.Write(stream, "HTTP/1.1 " + code + " fixture\r\n\r\n", None);
                if (body != null) await body(stream);
            }, () => { });
        }

        static async Task C01Strict()
        {
            foreach (bool reading in new[] { false, true })
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                int dials = 0;
                var diagnostics = new WebDiagnostics(new FixtureClock());
                var branch = reading ? Bound(front) : null;
                if (branch != null) branch.TestDialing = () => dials++;
                using (var relay = BrowserRelay(supplier, reading: branch, diagnostics: diagnostics, onIspDial: () => dials++))
                {
                    relay.Gate(true, false);
                    Require(await WebRequest(relay, Ncbi) == 403, "c01_ncbi_strict_or_wechat");
                    diagnostics.Start(true, reading, true);
                    Require(await WebRequest(relay, Ncbi) == 403 && dials == 0, "c01_observation_not_authorization");
                    if (reading)
                    {
                        var server = FrontReply(front);
                        Require(await WebRequest(relay, Wechat) == 200, "c01_wechat_positive");
                        await server;
                    }
                    else Require(await WebRequest(relay, Wechat) == 403, "c01_wechat_off");
                }
            }
        }

        static async Task C02Options()
        {
            var store = new MemoryProfile();
            store.Save(new SavedRoute(Http, ConnectionMode.Direct));
            await OnWindow(form => form.BrowserModesFixture(), store);
            await OnWindow(form => form.BrowserReopenFixture(), store);
        }

        static async Task C03Ncbi()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front)))
            {
                relay.Gate(true, false);
                foreach (var host in Science)
                {
                    var server = WebReply(front, host, body: async stream =>
                    {
                        Require((await Wire.Read(stream, 1, None))[0] == 31, "c03_duplex_up");
                        await Wire.Write(stream, new byte[] { 59 }, None);
                    });
                    using (var peer = await StartClient(relay, host))
                    {
                        Require(await TunnelStatus(peer) == 200, "c03_ncbi_tunnel");
                        await Wire.Write(peer.GetStream(), new byte[] { 31 }, None);
                        Require((await Wire.Read(peer.GetStream(), 1, None))[0] == 59, "c03_duplex_down");
                    }
                    await server;
                }
                Require(!supplier.PendingFromThisProcess, "c03_never_isp");
            }
        }

        static async Task C04Redirects()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front)))
            {
                relay.Gate(true, false);
                foreach (var host in OtherWeb)
                {
                    var server = WebReply(front, host);
                    Require(await WebRequest(relay, host) == 200, "c04_generic_not_allowlist");
                    await server;
                }
                Require(await WebRequest(relay, "myaccount.google.com") == 403 && !supplier.PendingFromThisProcess,
                    "c04_new_connect_independent");
            }
        }

        static async Task C05Core()
        {
            Require(RoutePolicy.CoreHosts.Count() == 19, "c05_exact_core_inventory");
            foreach (bool reading in new[] {false, true})
            foreach (bool browser in new[] {false, true})
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                int clash = 0;
                var article = reading ? Bound(front) : null;
                var general = browser ? BoundBrowser(front) : null;
                if (article != null) article.TestDialing = () => clash++;
                if (general != null) general.TestDialing = () => clash++;
                using (var relay = BrowserRelay(supplier, general, article))
                {
                    relay.Gate(true, false);
                    foreach (string host in RoutePolicy.CoreHosts)
                    {
                        var accepted = SupplierReply(supplier, host, Credential(Http));
                        Require(await WebRequest(relay, host) == 200, "c05_core_upstream");
                        await accepted;
                    }
                    var rejected = SupplierReply(supplier, "www.google.com", Credential(Http), 407);
                    Require(await WebRequest(relay, "www.google.com") == 502, "c05_no_fallback");
                    await rejected;
                    Require(clash == 0, "c05_core_never_web");
                }
            }
        }

        static async Task C06Reserved()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                int dials = 0;
                var branch = BoundBrowser(front);
                branch.TestDialing = () => dials++;
                using (var relay = BrowserRelay(supplier, branch, onIspDial: () => dials++))
                {
                    relay.Gate(true, false);
                    foreach (var host in ExitMonitor.Sources.Concat(new[] {Http.Host, "myaccount.google.com", "gemini.google.com",
                        "accounts.google.co.uk", "oauth2.other.googleapis.com", "foo.antigravity.google",
                        "clash.razord.top", "d.metacubex.one", "router.home.arpa", "localhost.direct"}))
                        Require(await WebRequest(relay, host) == 403, "c06_reserved_probe_or_service");
                    Require(dials == 0, "c06_zero_outbound");
                }
            }
            await W10ExitIsolation();
        }

        static async Task C07Owners()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var browser = BoundBrowser(front);
                int dials = 0;
                browser.TestDialing = () => dials++;
                string role = null;
                using (var relay = BrowserRelay(supplier, browser, Bound(front), p => p == OwnPid ? role : null))
                {
                    relay.Gate(true, false);
                    foreach (var denied in AppSession.Names.Skip(1).Concat(new[] {null, "unknown", "chrome", "powershell"}))
                    {
                        role = denied;
                        Require(await WebRequest(relay, Ncbi) == 403, "c07_role_rejected");
                    }
                    Require(dials == 0, "c07_zero_dial_non_desktop");
                    role = AppSession.Names[1];
                    var article = FrontReply(front);
                    Require(await WebRequest(relay, Wechat) == 200, "c07_existing_wechat_role");
                    await article;
                    role = GoodRole;
                    var server = WebReply(front, Ncbi);
                    Require(await WebRequest(relay, Ncbi) == 200, "c07_verified_desktop");
                    await server;
                }
                int resolutions = 0;
                using (var relay = BrowserRelay(supplier, browser, authorizer: p => ++resolutions == 1 ? GoodRole : null))
                {
                    relay.Gate(true, false);
                    Require(await WebRequest(relay, Ncbi) == 403 && dials == 1, "c07_identity_lost_before_front_dial");
                }
            }
        }

        static async Task C08Authority()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                int dials = 0;
                var connector = BoundBrowser(front);
                connector.TestDialing = () => dials++;
                using (var relay = BrowserRelay(supplier, connector, onIspDial: () => dials++))
                {
                    relay.Gate(true, false);
                    foreach (string malformed in new[] { Ncbi + ".", Ncbi + "/nuccore", Ncbi + "\t", Ncbi + ":443",
                        "user@" + Ncbi, "http://" + Ncbi, "foo..com", "foo-.com", new string('a', 64) + ".com",
                        "8.8.8.8", "2130706433", "0177.0.0.1", "0x7f.0.0.0x1", "[::1]", "localhost",
                        "foo.local", "foo.internal", "foo.invalid", "foo.onion", "foo.alt", "foo.example.com",
                        "foo.unregisteredfixture", "１２３.com", "router.home.arpa" })
                        Require(await WebRequest(relay, malformed) == 403, "c08_bad_authority");
                    Require(await WebRequest(relay, Ncbi, 444) == 403 && dials == 0, "c08_port_no_dial");
                    var server = WebReply(front, Ncbi);
                    Require(await WebRequest(relay, Ncbi.ToUpperInvariant()) == 200, "c08_case_fold");
                    await server;
                    Require(!RoutePolicy.IsNcbi("ncbi.nlm.nih.gov.nature.com") && RoutePolicy.IsNcbi("ncbi.nlm.nih.gov"),
                        "c08_anchored_ncbi");
                }
            }
        }

        static async Task C09Independent()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front)))
            {
                relay.Gate(true, false);
                Require(await WebRequest(relay, Wechat) == 403, "c09_web_does_not_grant_wechat");
                var resource = WebReply(front, Resource);
                Require(await WebRequest(relay, Resource) == 200, "c09_public_resource_has_own_target");
                await resource;
            }
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front), Bound(front)))
            {
                relay.Gate(true, false);
                var article = FrontReply(front);
                Require(await WebRequest(relay, Wechat) == 200, "c09_both_wechat");
                await article;
                var page = WebReply(front, Ncbi);
                Require(await WebRequest(relay, Ncbi) == 200, "c09_both_independent");
                await page;
            }
        }

        static async Task C10Front()
        {
            await W07BoundFront();
            await OnWindow(form => form.BrowserChangedDuringConsent());
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var proof = new FixtureEvidence();
                var faults = new ConcurrentQueue<RouteException>();
                var connector = BoundBrowser(front, proof);
                int dials = 0, isp = 0;
                connector.TestDialing = () => dials++;
                using (var relay = BrowserRelay(supplier, connector, onFault: faults.Enqueue, onIspDial: () => isp++))
                {
                    relay.Gate(true, false);
                    proof.PeerPid = 202;
                    var closed = front.ServeOwned(OwnPid, async stream =>
                        Require(await stream.ReadAsync(new byte[1],0,1) == 0, "c10_zero_target_bytes_before_peer"), () => { });
                    Require(await WebRequest(relay, Ncbi) == 502, "c10_bad_actual_peer");
                    await closed;
                    proof.PeerPid = 101;
                    proof.Proof = VerifiedService();
                    proof.Proof.Born++;
                    Require(await WebRequest(relay, Ncbi) == 502 && dials == 1 && isp == 0 && faults.Count > 0,
                        "c10_pinned_epoch_no_fallback");
                }
            }
        }

        static async Task C11Credentials()
        {
            string mark = Marker();
            using (var front = new Fixture())
            {
                var proof = new FrontProxy(new FixtureEvidence());
                var bound = proof.Verify(front.Port);
                var config = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, "fixture", mark, front.Port, "8.8.4.4");
                using (var relay = new ConnectRelay(new Upstream(config, front: proof, pinned: bound),
                    _ => GoodRole,(a,b,c,d)=>{},_=>{},browser:new BrowserTunnel(bound, proof)))
                {
                    relay.Gate(true, false);
                    var core = front.ServeOwned(OwnPid, async stream =>
                    {
                        string first = await Wire.Header(stream, 8192, None);
                        Require(first == "CONNECT " + config.Host + ":" + config.Port + " HTTP/1.1\r\nHost: " +
                            config.Host + ":" + config.Port + "\r\n\r\n", "c11_front_no_auth");
                        await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                        string next = await Wire.Header(stream, 8192, None);
                        Require(next.StartsWith("CONNECT " + Core + ":443 ") && next.Contains(Credential(config)), "c11_isp_only_auth");
                        await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    }, () => { });
                    Require(await WebRequest(relay, Core) == 200, "c11_core");
                    await core;
                    var page = WebReply(front, Ncbi);
                    Require(await WebRequest(relay, Ncbi, extra: "Proxy-Authorization: " + mark + "\r\nCookie: " + mark + "\r\n") == 200,
                        "c11_browser_ignores_inbound_headers");
                    await page;
                }
            }
        }

        static async Task C12Failures()
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var clock = new FixtureClock();
                var gate = new ExitGate(Sample(clock),clock);
                var reports = new ConcurrentQueue<ReadingEvent>();
                using (var relay = BrowserRelay(supplier, BoundBrowser(front, budget:500),
                    gate: gate, onFault: e => gate.Lock(e), onWeb: reports.Enqueue))
                {
                    gate.Start();
                    var core = supplier.ServeOwned(OwnPid, async stream =>
                    {
                        await Wire.Header(stream,8192,None);
                        await Wire.Write(stream,"HTTP/1.1 200 OK\r\n\r\n",None);
                        byte data = (await Wire.Read(stream, 1, None))[0];
                        await Wire.Write(stream,new[] {data},None);
                    }, () => {});
                    using (var live = await StartClient(relay, Core))
                    {
                        Require(await TunnelStatus(live) == 200, "c12_existing_core");
                        foreach (int code in new[] {403,407,0})
                        {
                            var bad = WebReply(front, Ncbi, code, code == 0 ? (Func<Stream,Task>)(async stream =>
                                Require(await stream.ReadAsync(new byte[1],0,1)==0,"c12_timeout_closes_front")) : null);
                            Require(await WebRequest(relay, Ncbi) == 502, "c12_front_error_local");
                            await bad;
                        }
                        await Wire.Write(live.GetStream(),new byte[]{101},None);
                        Require((await Wire.Read(live.GetStream(),1,None))[0] == 101, "c12_core_kept");
                    }
                    await core;
                    var next = SupplierReply(supplier, Core, Credential(Http));
                    Require(await WebRequest(relay, Core) == 200 && gate.Status().Mode == RouteMode.Running, "c12_new_core_alive");
                    await next;
                    Require(reports.Any(e => e.Outcome == ReadingOutcome.Rejected && e.Code == 403) &&
                        reports.Any(e => e.Outcome == ReadingOutcome.Authentication && e.Code == 407) &&
                        reports.Any(e => e.Outcome == ReadingOutcome.Timeout), "c12_typed_failures");
                }
            }
        }

        static async Task C13Revoke()
        {
            var committed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front), onWeb: entry =>
            {
                if (entry.Outcome == ReadingOutcome.Established) committed.TrySetResult(true);
            }))
            {
                var entered = new TaskCompletionSource<bool>();
                relay.TestBeforeReply = async token =>
                {
                    entered.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                };
                relay.Gate(true,false);
                var pending = WebReply(front, Ncbi, body: async stream =>
                    Require(await BrowserSocketClosed(stream),"c13_front_revoked"));
                using (var peer = await StartClient(relay,Ncbi))
                {
                    await entered.Task;
                    relay.Gate(false,false);
                    Require(await TunnelStatus(peer) != 200,"c13_no_revoked_200");
                }
                await pending;
                await WaitEmpty(relay);
                relay.TestBeforeReply = null;
                relay.Gate(true,false);
                var echo = WebReply(front,Ncbi,body:async stream =>
                {
                    byte value=(await Wire.Read(stream,1,None))[0];
                    await Wire.Write(stream,new[]{value},None);
                    Require(await BrowserSocketClosed(stream),"c13_hard_closes_front");
                });
                using (var peer = await StartClient(relay,Ncbi))
                {
                    Require(await TunnelStatus(peer)==200,"c13_client_received_200");
                    await committed.Task;
                    var established = peer.GetStream();
                    relay.Gate(false,false);
                    await Wire.Write(established,new byte[]{58},None);
                    Require((await Wire.Read(established,1,None))[0]==58,"c13_soft_keeps_committed");
                    relay.Gate(false,true);
                    Require(await BrowserSocketClosed(established),"c13_hard_closes_inbound");
                }
                await echo;
                await WaitEmpty(relay);
            }
        }

        static async Task<bool> BrowserSocketClosed(Stream stream)
        {
            try { return await stream.ReadAsync(new byte[1], 0, 1) == 0; }
            catch (IOException e)
            {
                var socket = e.InnerException as SocketException;
                if (socket == null || (socket.SocketErrorCode != SocketError.ConnectionReset &&
                    socket.SocketErrorCode != SocketError.ConnectionAborted)) throw;
                return true;
            }
        }

        static async Task C14Wake()
        {
            await WakeDuringLaunchAndActiveRoute();
            var clock = new FixtureClock();
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                var gate = new ExitGate(Sample(clock),clock);
                using (var relay = BrowserRelay(supplier, BoundBrowser(front), gate:gate))
                {
                    gate.Start();
                    relay.TestHold = 0;
                    clock.Millis = 90000;
                    Require(await WebRequest(relay,Ncbi)==503,"c14_expiry_stops_new_web");
                    gate.Resume();
                    gate.Apply(gate.TryStart(),Sample(clock));
                    Require(await WebRequest(relay,Ncbi)==503,"c14_first_round_still_paused");
                    clock.Millis += 5000;
                    gate.Apply(gate.TryStart(),Sample(clock));
                    var received=WebReply(front,Ncbi);
                    Require(await WebRequest(relay,Ncbi)==200,"c14_two_rounds_resume_web");
                    await received;
                }
            }
        }

        static async Task C15Capacity(List<string> trace)
        {
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            {
                using (var relay = BrowserRelay(supplier))
                {
                    relay.Gate(true,false);
                    await MeasureBrowserCore("rc5-strict",relay,supplier,trace);
                }
                using (var relay = BrowserRelay(supplier, BoundBrowser(front),Bound(front)))
                {
                    relay.TestClock = new FixtureClock(); // A slow computer must not turn held tunnels into idle ones.
                    relay.Gate(true,false);
                    await MeasureBrowserCore("rc5-web-idle",relay,supplier,trace);
                    var peers = new List<TcpClient>();
                    var workers = new List<Task>();
                    try
                    {
                        for (int i=0;i<64;i++)
                        {
                            bool article=i<16;
                            string host=article ? Wechat : (i%2==0 ? Ncbi : OtherWeb[i%OtherWeb.Length]);
                            Func<Stream,Task> hold=async stream => Require(await stream.ReadAsync(new byte[1],0,1)==0,"c15_hold_ends");
                            workers.Add(WebReply(front,host,body:hold));
                            var peer=await StartClient(relay,host);
                            peers.Add(peer);
                            Require(await TunnelStatus(peer)==200,"c15_quota_positive");
                        }
                        Require(relay.TestBrowserCount==48 && relay.TestCounts[2]==16,"c15_peaks");
                        Require(await WebRequest(relay,Ncbi)==503 && await WebRequest(relay,Wechat)==503,"c15_caps_independent");
                        for (int slow = 0; slow < 7; slow++)
                        {
                            var peer = new TcpClient();
                            peers.Add(peer);
                            await peer.ConnectAsync(System.Net.IPAddress.Loopback, relay.Port);
                            await Wire.Write(peer.GetStream(), "CON", None);
                        }
                        await WaitFor(() => relay.TestCounts[1] == 7, "c15_seven_incomplete");
                        await MeasureBrowserCore("rc5-web-and-wechat-full",relay,supplier,trace,71);
                        trace.Add("info|browser_capacity|web=48|wechat=16|unclassified=7|core_errors=0");
                    }
                    finally { foreach(var peer in peers) peer.Dispose(); }
                    await Task.WhenAll(workers);
                    await WaitEmpty(relay);
                    Require(relay.TestBrowserCount==0,"c15_browser_slots_released");
                }
            }
        }

        static async Task MeasureBrowserCore(string label, ConnectRelay relay, Fixture supplier, List<string> trace, int floor=0)
        {
            long[] us = new long[30];
            int failures = 0;
            var elapsed = new Stopwatch();
            for(int i=-5;i<us.Length;i++)
            {
                if(i==0) elapsed.Start();
                var response=SupplierReply(supplier,Core,Credential(Http));
                long then=Stopwatch.GetTimestamp();
                using(var peer=await StartClient(relay,Core))
                {
                    byte lead=(await Wire.Read(peer.GetStream(),1,None))[0];
                    if(i>=0) us[i]=(Stopwatch.GetTimestamp()-then)*1000000/Stopwatch.Frequency;
                    var rest=await Wire.Header(peer.GetStream(),4096,None);
                    if(Wire.Status(((char)lead)+rest)!=200) failures++;
                }
                await response;
                await WaitFor(()=>relay.TestCounts[0]<=floor,"c15_core_slot_released");
            }
            elapsed.Stop();
            trace.Add("info|browser_bench|"+label+"|warm=5|n=30|errors="+failures+
                "|elapsed_ms="+elapsed.ElapsedMilliseconds+"|first_byte_us="+String.Join(",",us));
            Require(failures==0,"c15_core_reserve");
        }

        static async Task C16Payload()
        {
            byte[] binary = Enumerable.Range(0,257).Select(i => (byte)i).ToArray();
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front)))
            {
                relay.Gate(true,false);
                foreach(string host in new[] {Ncbi, "doi.org", "www.nature.com"})
                {
                    var result=WebReply(front,host,body:async stream =>
                    {
                        Require((await Wire.Read(stream,binary.Length,None)).SequenceEqual(binary),"c16_split_up_exact");
                        Require(await stream.ReadAsync(new byte[1],0,1)==0,"c16_half_close_up");
                        await Wire.Write(stream,binary,None);
                    });
                    using(var peer=await StartClient(relay,host))
                    {
                        Require(await TunnelStatus(peer)==200,"c16_each_request_approved");
                        var stream = peer.GetStream();
                        await Wire.Write(stream,binary.Take(13).ToArray(),None);
                        await Wire.Write(stream,binary.Skip(13).ToArray(),None);
                        peer.Client.Shutdown(SocketShutdown.Send);
                        Require((await Wire.Read(stream,binary.Length,None)).SequenceEqual(binary),"c16_split_down_exact");
                    }
                    await result;
                }
            }
        }

        static void C17Timing()
        {
            var clock=new FixtureClock();
            var data=new WebDiagnostics(clock);
            Require(data.Begin(WebGroup.Ncbi,RelayPath.BrowserClash,0)==null,"c17_off_no_observation");
            data.Start(true,true,true);
            clock.Millis=21000; data.Mark();
            clock.Millis=22025;
            var ticket=data.Begin(WebGroup.Ncbi,RelayPath.BrowserClash,22000);
            data.Measure(ticket,WebStep.Header,25);
            data.Measure(ticket,WebStep.Clash,42);
            data.Measure(ticket,WebStep.Build,96);
            data.Decide(ticket,WebDecision.Accepted,WebRole.Desktop);
            data.Response(ticket,200);
            clock.Millis=22050;
            var resource=data.Begin(WebGroup.Other,RelayPath.BrowserClash,22050);
            data.Decide(resource,WebDecision.RelayError,WebRole.Desktop);
            data.Reading(resource,new ReadingEvent(ReadingStage.FrontConnect,ReadingOutcome.Timeout));
            clock.Millis=80000;
            string text=data.Summary(false);
            Require(text.Contains("NCBI 请求=1") && text.Contains("其他目标 请求=1") &&
                text.Contains("首个新连接 1000 ms") && text.Contains("Build n=1 range_ms=96–96") &&
                !text.Contains("Build n=2") && text.Contains("path=browser_clash"),"c17_valid_relative_samples");
            data.Start(false,true,true);clock.Millis+=80000;
            Require(data.Summary(false).Contains("未在阅读段标记"),"c17_idle_no_success");
        }

        static async Task C18Privacy()
        {
            var clock=new FixtureClock();
            var data=new WebDiagnostics(clock);
            string marker=Marker();
            string host=marker+".nature.com";
            using(var front=new Fixture())
            using(var supplier=new Fixture())
            using(var relay=BrowserRelay(supplier,BoundBrowser(front),diagnostics:data))
            {
                relay.Gate(true,false);
                for(int i=0;i<2;i++)
                {
                    data.Start(true,true,true);
                    clock.Millis+=21000; data.Mark();
                    var server=WebReply(front,host);
                    Require(await WebRequest(relay,host,extra:"Cookie: "+marker+"\r\n")==200,"c18_positive_anonymous_record");
                    await server;
                    await WaitEmpty(relay);
                    clock.Millis+=59000;
                    string summary=data.Summary(false);
                    Require(summary.Contains("其他目标 请求=1") && summary.Contains("Build n=1") && !summary.Contains(marker) &&
                        !summary.Contains(host) && !data.Summary(true).Contains("其他目标"),"c18_no_private_material");
                    using(var file=new FileStream(Qa("browser-web-export-" + i + ".txt"),FileMode.CreateNew,FileAccess.Write))
                    using(var writer=new StreamWriter(file)) writer.Write(summary);
                }
                data.Interrupt(WebEnd.SessionEnded);
                Require(!data.HasResults && !data.Summary(false).Contains("其他目标"),"c18_session_reset");
                Require(!new WebDiagnostics(clock).HasResults,"c18_new_session_empty");
            }
        }

        static void C19Launch()
        {
            string proxy="http://127.0.0.1:43210", fixture=Path.GetTempPath(), mark=Marker();
            var info=AppSession.BuildLaunchInfo("synthetic.exe",fixture,proxy,true);
            Require(info.WorkingDirectory==fixture && info.Arguments=="--proxy-server="+proxy+" --proxy-bypass-list=localhost;127.0.0.1;[::1]" &&
                !info.Arguments.Contains(mark) && !info.UseShellExecute,"c19_electron_arguments");
            Require(AppSession.BuildLaunchInfo("synthetic.exe",fixture,proxy,false).Arguments=="","c19_electron_preference");
            Require(Program.ReadingReleaseMutex==@"Local\AntigravityRoute.Reading.Window" && Program.WindowMutex!=Program.ReadingReleaseMutex,
                "c19_old_names_unchanged");
            string first=@"Local\RouteFixture-"+Guid.NewGuid().ToString("N"), second=first+"-second";
            using(var held=Program.VersionGuards.Acquire(second))
            {
                bool refused=false;
                try { using(Program.VersionGuards.Acquire(first,second)){} }
                catch(RouteException e){refused=e.Fault==Fault.AppActive;}
                Require(refused,"c19_second_version_refused");
                using(Program.VersionGuards.Acquire(first)){}
            }
            using(Program.VersionGuards.Acquire(first,second)){}
        }
    }

    sealed partial class MainForm
    {
        internal async Task BrowserModesFixture()
        {
            ShowFixture();
            SelectPage(1);
            ImportFixture("https://8.8.4.4:443",ConnectionMode.FixedFront,false);
            bool approval=true;
            int probes=0;
            TestConfirm=(request,review)=>ConnectionChoice.Connect;
            TestReadingConfirm=request=>approval;
            TestBrowserConfirm=(request,both)=>approval;
            TestInspect=port=>SelfTest.ReadingFront(port);
            TestProbe=(request,token)=>{probes++;return Task.FromResult(SelfTest.ReadingSample(request.Config));};
            foreach(bool reading in new[]{false,true})
            foreach(bool browser in new[]{false,true})
            {
                readingIntent.Checked=reading;
                browserIntent.Checked=browser;
                await DetectFixture();
                SelfTest.Require(verified!=null && verified.BrowserApproved==browser && verified.ReadingApproved==reading &&
                    verified.Electron,"c02_immutable_four_modes");
            }
            approval=false;
            await DetectFixture();
            SelfTest.Require(probes==4 && verified==null,"c02_cancel_no_probe");
            approval=true;
            connection.SelectedIndex=DirectMode;
            await DetectFixture();
            SelfTest.Require(probes==5 && verified!=null && !verified.BrowserApproved && !verified.ReadingApproved &&
                verified.Electron && browserState.Text.Contains("仅核心"),"c02_missing_front_explicit_core_only");
            PasteFixture(()=> "invalid fixture");
            browserIntent.Checked=false;
            readingIntent.Checked=false;
            SelfTest.Require(importBlocked && !importEdited && verified==null,"c02_options_never_accept_failed_import");
        }

        internal async Task BrowserChangedDuringConsent()
        {
            ImportFixture("https://8.8.4.4:443",ConnectionMode.Automatic,false);
            browserIntent.Checked=true;
            int port=7897, probes=0;
            TestDiscovery=()=>new FrontDiscovery {Port=port};
            TestInspect=number=>SelfTest.ReadingFront(number);
            TestConfirm=(request,review)=>ConnectionChoice.Connect;
            TestBrowserConfirm=(request,both)=>{port++;return true;};
            TestProbe=(request,token)=>{probes++;return Task.FromResult(SelfTest.ReadingSample(request.Config));};
            await DetectFixture();
            SelfTest.Require(probes==0 && verified==null, "c10_changed_in_web_prompt");
            TestBrowserConfirm=(request,both)=>true;
            await DetectFixture();
            SelfTest.Require(probes==1 && verified!=null && verified.BrowserApproved, "c10_stable_positive");
        }

        internal Task BrowserReopenFixture()
        {
            SelfTest.Require(!browserIntent.Checked && !readingIntent.Checked && electron.Checked,"c02_reopen_default");
            return Task.FromResult(0);
        }
    }
}
