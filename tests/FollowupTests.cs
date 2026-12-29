using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        // WMI is only the independent reference for the native queries. The product no longer uses it.
        static List<ManagementObject> Reference(string statement)
        {
            using (var search = new ManagementObjectSearcher(statement))
            using (var rows = search.Get())
                return rows.Cast<ManagementObject>().ToList();
        }

        static void N01ProcessRows()
        {
            int index = 0, services = 0, own = 0;
            foreach (var row in Reference("SELECT ProcessId, Name, ParentProcessId, SessionId, CreationDate FROM Win32_Process"))
            using (row)
            {
                int pid = Convert.ToInt32(row["ProcessId"]);
                string created = Convert.ToString(row["CreationDate"]);
                if (pid == 0 || created.Length == 0 || (index++ % 4 != 0 && pid != OwnPid)) continue;
                var native = ProcessRow.Find(pid);
                long born = ManagementDateTimeConverter.ToDateTime(created).ToUniversalTime().Ticks;
                // A process that ended since the reference was taken proves nothing. The totals below catch a blind reader.
                if (native == null || Math.Abs(native.Born - born) > TimeSpan.TicksPerSecond) continue;
                Require(native.Pid == pid && native.Name == Convert.ToString(row["Name"]), "n01_name");
                Require(native.Parent == Convert.ToInt32(row["ParentProcessId"]), "n01_parent");
                Require(native.Session == Convert.ToInt32(row["SessionId"]), "n01_session");
                Require(Math.Abs(native.Born - born) < 20, "n01_creation_time");
                if (native.Session == 0) services++;
                if (pid == OwnPid) own++;
            }
            Require(services >= 10 && own == 1, "n01_enough_rows_compared");
            Require(ProcessRow.Find(3) == null, "n01_unknown_process");
        }

        static void N02ServiceRows()
        {
            int compared = 0, sameState = 0;
            foreach (var row in Reference("SELECT Name, State, StartName, ProcessId, PathName FROM Win32_Service"))
            using (row)
            {
                ServiceRow native;
                try { native = ServiceRow.Find(Convert.ToString(row["Name"])); }
                catch (Win32Exception) { continue; } // This account may not read every service.
                Require(native != null, "n02_installed_service_found");
                // Without administrator rights WMI leaves some registrations blank. Then there is nothing to compare with.
                if (Convert.ToString(row["StartName"]).Length == 0 && Convert.ToString(row["PathName"]).Length == 0) continue;
                Require(native.Account == Convert.ToString(row["StartName"]) && native.Path == Convert.ToString(row["PathName"]), "n02_registration");
                compared++;
                if (native.Running == (Convert.ToString(row["State"]) == "Running") && native.Pid == Convert.ToInt32(row["ProcessId"])) sameState++;
            }
            // A service may start or stop between the two readings.
            Require(compared >= 50 && sameState >= compared - 3, "n02_state");
            var log = ServiceRow.Find("EventLog");
            Require(log.Running && ProcessRow.Find(log.Pid).Session == 0, "n02_running_service_process");
            Require(ServiceRow.Find("AntigravityRoute-missing-service") == null, "n02_missing_service");
        }

        static async Task N03IdentityLoad(List<string> trace)
        {
            // Twenty-four connections that each prove the front twice, as a busy page asks for.
            int own = OwnPid;
            var timer = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, 24).Select(connection => Task.Run(() =>
            {
                for (int check = 0; check < 2; check++)
                {
                    for (int read = 0; read < 3; read++) Require(ProcessRow.Find(own) != null, "n03_process");
                    Require(ServiceRow.Find("EventLog").Running, "n03_service");
                }
            })));
            timer.Stop();
            trace.Add("info|identity_load|connections=24|ms=" + timer.ElapsedMilliseconds);
            Require(timer.ElapsedMilliseconds < 4000, "n03_queries_too_slow");
        }

        static async Task EchoUntilClosed(Stream stream, SemaphoreSlim unanswered)
        {
            var one = new byte[1];
            try
            {
                while (await stream.ReadAsync(one, 0, 1) != 0)
                    if (one[0] == 1) await Wire.Write(stream, new byte[] { 2 }, None);
                    else unanswered.Release();
            }
            catch (IOException) { }
        }

        static async Task Exchange(TcpClient peer)
        {
            await Wire.Write(peer.GetStream(), new byte[] { 1 }, None);
            Require((await Wire.Read(peer.GetStream(), 1, None))[0] == 2, "n04_exchange");
        }

        static bool Ended(TcpClient peer)
        {
            var socket = peer.Client;
            try { return socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0; }
            catch (SocketException) { return true; }
        }

        static async Task N04Recycle()
        {
            const int cap = 48;
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            using (var unanswered = new SemaphoreSlim(0))
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front), diagnostics: web))
            {
                relay.TestClock = clock;
                relay.Gate(true, false);
                web.Start(true, true, true);
                var peers = new List<TcpClient>();
                var servers = new List<Task>();
                Func<Task> open = async () =>
                {
                    servers.Add(WebReply(front, Ncbi, body: stream => EchoUntilClosed(stream, unanswered)));
                    var peer = await StartClient(relay, Ncbi);
                    peers.Add(peer);
                    Require(await TunnelStatus(peer) == 200, "n04_admitted");
                };
                Func<int> others = () => peers.Skip(3).Take(cap - 3).Count(Ended);
                try
                {
                    for (int i = 0; i < cap; i++) await open();
                    // 0 still waits for the site. 1 was answered at one second, 2 at one and a half, the others at two.
                    await Wire.Write(peers[0].GetStream(), new byte[] { 3 }, None);
                    Require(await unanswered.WaitAsync(5000), "n04_request_reached_site");
                    clock.Millis = 1000;
                    await Exchange(peers[1]);
                    clock.Millis = 1500;
                    await Exchange(peers[2]);
                    clock.Millis = 2000;
                    foreach (var peer in peers.Skip(3).ToArray()) await Exchange(peer);

                    clock.Millis = 5999;
                    Require(await WebRequest(relay, Ncbi) == 503 && !Ended(peers[1]), "n04_recent_tunnel_kept");
                    // From here on every answered tunnel qualifies. They must go in the order of their last data.
                    clock.Millis = 7000;
                    await open();
                    await WaitFor(() => Ended(peers[1]), "n04_longest_idle_closed");
                    Require(relay.TestBrowserCount == cap && !Ended(peers[0]) && !Ended(peers[2]) && others() == 0, "n04_only_one_closed");
                    await open();
                    await WaitFor(() => Ended(peers[2]), "n04_second_longest_closed");
                    Require(!Ended(peers[0]) && others() == 0, "n04_order_kept");
                    clock.Millis = 119999;
                    await open();
                    await WaitFor(() => others() == 1, "n04_third_idle_closed");
                    Require(!Ended(peers[0]), "n04_waiting_for_slow_reply_kept");
                    clock.Millis = 120000;
                    await open();
                    await WaitFor(() => Ended(peers[0]), "n04_waiting_limit");
                    Require(relay.TestBrowserCount == cap && others() == 1, "n04_cap_holds");

                    var server = SupplierReply(supplier, Core, Credential(Http));
                    Require(await WebRequest(relay, Core) == 200, "n04_core_untouched");
                    await server;
                    Require(web.Summary(false).Contains("回收闲置 2"), "n04_recycled_visible");
                }
                finally { foreach (var peer in peers) peer.Close(); }
                await Task.WhenAll(servers);
                await WaitEmpty(relay);
                Require(relay.TestBrowserCount == 0, "n04_slots_released_once");
            }
        }

        static async Task N10RefusedRequests()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            bool trusted = true;
            using (var unanswered = new SemaphoreSlim(0))
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front), authorizer: pid => trusted && pid == OwnPid ? GoodRole : null, diagnostics: web))
            {
                relay.TestClock = clock;
                relay.Gate(true, false);
                web.Start(true, true, true);
                var peers = new List<TcpClient>();
                var servers = new List<Task>();
                Func<Task> open = async () =>
                {
                    servers.Add(WebReply(front, Ncbi, body: stream => EchoUntilClosed(stream, unanswered)));
                    var peer = await StartClient(relay, Ncbi);
                    peers.Add(peer);
                    Require(await TunnelStatus(peer) == 200, "n10_admitted");
                };
                Func<int, Task<bool>> allRefused = async status =>
                    (await Task.WhenAll(Enumerable.Range(0, 3).Select(i => WebRequest(relay, Ncbi)))).All(code => code == status);
                try
                {
                    for (int i = 0; i < 48; i++) await open();
                    clock.Millis = 25000; // every tunnel is idle now
                    web.Mark();
                    trusted = false;
                    Require(await allRefused(403), "n10_wrong_process");
                    trusted = true;
                    relay.Gate(false, false);
                    Require(await allRefused(503), "n10_paused_session");
                    await Task.Delay(150); // sockets are closed on another thread
                    Require(!peers.Any(Ended) && relay.TestBrowserCount == 48, "n10_refused_request_costs_no_tunnel");
                    relay.Gate(true, false);
                    await open();
                    await WaitFor(() => peers.Count(Ended) == 1, "n10_allowed_request_still_gets_a_place");
                    clock.Millis = 80000;
                    string text = web.Summary(false);
                    Require(text.Contains("NCBI  接通 1，") && text.Contains("进程未核验 3") && text.Contains("线路暂停 3"), "n10_reasons_reported");
                }
                finally { foreach (var peer in peers) peer.Close(); }
                await Task.WhenAll(servers);
                await WaitEmpty(relay);
                Require(relay.TestBrowserCount == 0, "n10_slots_released_once");
            }
        }

        static bool Answered(TcpClient peer)
        {
            try { return peer.Available > 0 || Ended(peer); }
            catch (Exception) { return true; }
        }

        static async Task N12CoreReserve()
        {
            var clock = new FixtureClock();
            bool trusted = true;
            using (var unanswered = new SemaphoreSlim(0))
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front), Bound(front), pid => trusted && pid == OwnPid ? GoodRole : null))
            {
                relay.TestClock = clock;
                relay.Gate(true, false);
                var held = new List<TcpClient>();
                var burst = new List<TcpClient>();
                var servers = new List<Task>();
                Func<string, Task> start = async host =>
                {
                    burst.Add(await StartClient(relay, host));
                    // Only eight connections may be unread at once, so the next one waits until this one was taken in.
                    await WaitFor(() => burst.Count(Answered) + relay.TestCounts[0] >= held.Count + burst.Count, "n12_taken_in");
                    await WaitFor(() => relay.TestCounts[1] < 4, "n12_headers_read");
                };
                try
                {
                    for (int i = 0; i < 64; i++)
                    {
                        string host = i < 16 ? Wechat : Ncbi;
                        servers.Add(WebReply(front, host, body: stream => EchoUntilClosed(stream, unanswered)));
                        var peer = await StartClient(relay, host);
                        held.Add(peer);
                        Require(await TunnelStatus(peer) == 200, "n12_full_shares");
                        await Exchange(peer); // the reply proves the tunnel was stamped before the clock moves
                    }
                    clock.Millis = 25000; // every web tunnel is idle, so a full share accepts newcomers for checking
                    trusted = false;      // and each of them is checked for about half a second before it is refused
                    for (int i = 0; i < 48; i++) await start(Ncbi);
                    for (int i = 0; i < 40; i++) await start(Core);
                    // Zero means closed unread, which is what an exhausted total looks like.
                    var answers = await Task.WhenAll(burst.Select(TunnelStatus));
                    Require(answers.All(status => status == 403), "n12_core_reserve_kept");
                    Require(relay.TestBrowserCount == 48 && !held.Any(Ended), "n12_nothing_lost");
                }
                finally { foreach (var peer in held.Concat(burst)) peer.Close(); }
                await Task.WhenAll(servers);
                await WaitEmpty(relay);
            }
        }

        static async Task N11FreshTunnel()
        {
            var clock = new FixtureClock();
            using (var unanswered = new SemaphoreSlim(0))
            using (var front = new Fixture())
            using (var supplier = new Fixture())
            using (var relay = BrowserRelay(supplier, BoundBrowser(front)))
            {
                relay.TestClock = clock;
                relay.Gate(true, false);
                clock.Millis = 200000;
                var peers = new List<TcpClient>();
                var servers = new List<Task>();
                Func<Task> open = async () =>
                {
                    servers.Add(WebReply(front, Ncbi, body: stream => EchoUntilClosed(stream, unanswered)));
                    var peer = await StartClient(relay, Ncbi);
                    peers.Add(peer);
                    Require(await TunnelStatus(peer) == 200, "n11_admitted");
                };
                try
                {
                    for (int i = 0; i < 47; i++) await open();
                    var late = new TaskCompletionSource<int>();
                    bool armed = true;
                    // A pause that lands just after the reply was written settles the tunnel before its first timestamp.
                    relay.TestAfterReply = async token =>
                    {
                        if (!armed) return;
                        armed = false;
                        relay.Gate(false, false);
                        relay.Gate(true, false);
                        late.SetResult(await WebRequest(relay, Ncbi));
                    };
                    await open();
                    Require(await late.Task == 503, "n11_nothing_idle");
                    await Exchange(peers.Last());
                }
                finally { foreach (var peer in peers) peer.Close(); }
                await Task.WhenAll(servers);
                await WaitEmpty(relay);
            }
        }

        static void N05Conclusions()
        {
            var clock = new FixtureClock();
            var data = new WebDiagnostics(clock);
            data.Start(true, true, true);
            clock.Millis = 20000;
            data.Mark();
            Func<WebGroup, WebDiagnostics.Ticket> arrive = group => data.Begin(group, RelayPath.BrowserClash, clock.Millis);
            Action<WebGroup, bool> connect = (group, answered) =>
            {
                var ticket = arrive(group);
                data.Decide(ticket, WebDecision.Accepted, WebRole.Desktop);
                data.Response(ticket, 200);
                data.Reading(ticket, new ReadingEvent(ReadingStage.Stream, ReadingOutcome.Established, 200));
                if (answered) data.Measure(ticket, WebStep.FirstDown, 12);
            };
            Action<WebGroup, ReadingOutcome, int> fail = (group, outcome, status) =>
            {
                var ticket = arrive(group);
                data.Reading(ticket, new ReadingEvent(ReadingStage.Admission, outcome));
                data.Decide(ticket, WebDecision.RelayError, WebRole.Desktop);
                data.Response(ticket, status);
            };
            connect(WebGroup.Ncbi, true);
            connect(WebGroup.CandidateResource, true);
            connect(WebGroup.CandidateResource, false);
            fail(WebGroup.CandidateResource, ReadingOutcome.Busy, 503);
            clock.Millis = 65000;
            fail(WebGroup.CandidateResource, ReadingOutcome.Busy, 503);
            fail(WebGroup.Other, ReadingOutcome.Timeout, 502);
            fail(WebGroup.Other, ReadingOutcome.Rejected, 502);
            data.Decide(arrive(WebGroup.Other), WebDecision.Policy, WebRole.NotChecked);
            arrive(WebGroup.Other);
            clock.Millis = 80000;
            string text = data.Summary(false);
            Require(text.Contains("NCBI  接通 1，1 条收到网站数据"), "n05_ncbi");
            Require(text.Contains("图片等资源  接通 2，1 条收到网站数据 · 名额已满 2"), "n05_resources_full");
            Require(text.Contains("普通网页  超时 1 · Clash 拒绝 1 · 被策略拒绝 1 · 到时未完成 1"), "n05_other_reasons");
            Require(text.Contains("微信主站  无新连接"), "n05_wechat_idle");
            Require(!data.Summary(true).Contains("接通") && !data.Summary(true).Contains("名额"), "n05_sharing_hidden");

            data.Start(true, true, true);
            clock.Millis += 20000;
            data.Mark();
            // Paused before the request had a path, so only the decision was recorded.
            data.Decide(arrive(WebGroup.Ncbi), WebDecision.Paused, WebRole.Unknown);
            var stranger = arrive(WebGroup.Ncbi);
            data.Reading(stranger, new ReadingEvent(ReadingStage.Admission, ReadingOutcome.IdentityUnknown));
            data.Decide(stranger, WebDecision.Owner, WebRole.Unknown);
            var unproven = arrive(WebGroup.Ncbi);
            data.Reading(unproven, new ReadingEvent(ReadingStage.Listener, ReadingOutcome.IdentityUnknown));
            data.Decide(unproven, WebDecision.RelayError, WebRole.Desktop);
            clock.Millis += 60000;
            Require(data.Summary(false).Contains("NCBI  Clash 身份未确认 1 · 进程未核验 1 · 线路暂停 1"), "n05_every_request_has_one_reason");
        }

        static void N06Pending()
        {
            var clock = new FixtureClock();
            var data = new WebDiagnostics(clock);
            data.Start(true, true, true);
            clock.Millis = 20000;
            data.Mark();
            data.Begin(WebGroup.Ncbi, RelayPath.BrowserClash, 79000);
            clock.Millis = 80000;
            Require(data.Summary(false).Contains("第 1 轮 · 有效 ·") && data.Summary(false).Contains("NCBI  到时未完成 1"), "n06_unfinished_is_not_a_gap");
            data.Start(true, true, true);
            clock.Millis += 20000;
            data.Mark();
            data.Decide(data.Begin(WebGroup.Ncbi, RelayPath.Denied, clock.Millis), WebDecision.Policy, WebRole.Unknown, true);
            clock.Millis += 60000;
            Require(data.Summary(false).Contains("第 2 轮 · 无效，存在采样遗漏 ·"), "n06_real_gap_still_reported");
        }

        static void N07FirstArrival()
        {
            var clock = new FixtureClock();
            var data = new WebDiagnostics(clock);
            data.Start(true, true, true);
            clock.Millis = 21000;
            data.Mark();
            clock.Millis = 21503;
            // The later connection finishes sending its header first.
            data.Begin(WebGroup.Ncbi, RelayPath.BrowserClash, 21500);
            data.Begin(WebGroup.Ncbi, RelayPath.BrowserClash, 21100);
            clock.Millis = 80000;
            Require(data.Summary(false).Contains("首个新连接 100 ms"), "n07_earliest_arrival");
        }

        static Task N08ElectronDefault() { return OnWindow(form => form.ElectronDefaultFixture()); }

        static void N09BypassMessage()
        {
            Func<string, string, string> say = (stage, evidence) =>
                MainForm.MessageFor(new RouteException(Fault.Bypass, stage) { Evidence = evidence });
            string clash = say("other_loopback_listener", "role0/tcp5/configured_front");
            string local = say("other_loopback_listener", "role0/tcp5/other_listener");
            string outside = say("external_tcp", "role0/tcp5/external");
            Require(clash.Contains("直接连了 Clash") && local.Contains("直接连了其他本机程序") && outside.Contains("直接连了外网"), "n09_names_the_path");
            Require(new[] { clash, local, outside }.All(text => text.Contains("退出 Antigravity") && text.Contains("同时设置 Electron 代理参数")), "n09_says_what_to_do");
        }
    }

    sealed partial class MainForm
    {
        internal Task ElectronDefaultFixture()
        {
            ShowFixture();
            SelectPage(1);
            SelfTest.Require(electron.Checked, "n08_on_by_default");
            browserIntent.Checked = true;
            browserIntent.Checked = false;
            SelfTest.Require(electron.Checked, "n08_stays_on_after_web_mode");
            electron.Checked = false;
            browserIntent.Checked = true;
            SelfTest.Require(electron.Checked, "n08_web_mode_needs_it");
            browserIntent.Checked = false;
            SelfTest.Require(!electron.Checked, "n08_own_choice_restored");
            return Task.FromResult(0);
        }
    }
}
