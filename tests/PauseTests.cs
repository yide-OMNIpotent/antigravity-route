using System;
using System.Collections.Generic;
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
        static ExitResult Sample(FixtureClock clock, int count = 2)
        {
            return new ExitResult(Http.Expected,
                new[] { count > 0 ? Http.Expected : null, count > 1 ? Http.Expected : null },
                new[] { null, count < 2 ? new RouteException(Fault.Timeout, "exit_http") : null }, clock);
        }

        static void TimingAndRecovery()
        {
            var clock = new FixtureClock();
            var first = Sample(clock);
            Require(!ExitGate.Fresh(Sample(clock, 1), clock), "insufficient_launch");
            var gate = new ExitGate(first, clock);
            gate.Start();
            clock.Millis = 30000;
            var round = gate.TryStart();
            Require(round != null && !gate.Trigger() && gate.TryStart() == null, "single_flight");
            clock.Millis = 40000;
            Require(gate.Apply(round, Sample(clock, 0)), "empty_result");
            Require(gate.Status().Mode == RouteMode.Fluctuating && gate.Status().Age == 40000 && gate.Status().Next == 5000, "fast_retest");
            gate.Admit(null);
            clock.Millis = 45000;
            round = gate.TryStart();
            clock.Millis = 48000;
            Require(gate.Apply(round, Sample(clock)), "new_evidence");
            Require(gate.Status().Mode == RouteMode.Running && gate.Status().Next == 27000, "normal_cadence");
            clock.Wall = clock.Wall.AddDays(-1);
            clock.Millis = 137999;
            Require(ExitGate.Fresh(Sample(clock), clock), "wall_independence");
            long permitted = gate.Admit(null);
            clock.Wall = clock.Wall.AddDays(2);
            clock.Millis = 138000;
            Require(gate.Status().Age == 90000 && gate.Status().Cause == "evidence_expired" &&
                    !ExitGate.Fresh(first, clock), "exact_expiry");
            try { gate.Admit(permitted); Require(false, "expiry"); }
            catch (RouteException e) { Require(e.Fault == Fault.Stale, "paused_connect"); }

            round = gate.TryStart();
            clock.Millis = 142000;
            Require(gate.Apply(round, Sample(clock)) && !gate.Apply(round, Sample(clock)) &&
                gate.Status().Streak == 1, "duplicate_must_not_recover");
            clock.Millis = 147000;
            round = gate.TryStart();
            Require(gate.Apply(round, Sample(clock, 0)) && gate.Status().Streak == 0, "failure_resets");
            clock.Millis = 152000;
            Require(gate.Apply(gate.TryStart(), Sample(clock)) && gate.Status().Streak == 1, "first_recovery");
            clock.Millis += 5000;
            round = gate.TryStart();
            gate.Resume();
            Require(gate.Status().Streak == 0 && !gate.Apply(round, Sample(clock)), "old_result_after_resume");
            Require(gate.Apply(gate.TryStart(), Sample(clock)) && gate.Status().Mode == RouteMode.Recovering, "first_after_resume");
            clock.Millis += 5000;
            Require(gate.Apply(gate.TryStart(), Sample(clock)) && gate.Status().Mode == RouteMode.Running, "two_independent_rounds");
            var summary = gate.Drain().Single(e => e.Kind == "recovered");
            Require(summary.Status.Cause == "evidence_expired" && summary.Status.Denials == 1, "recovery_first_cause");
            Require(gate.Trigger() && !gate.Trigger(), "manual_coalescing");
            var stale = gate.TryStart();
            gate.Lock(new RouteException(Fault.Bypass, "other_loopback_listener"));
            Require(!gate.Apply(stale, Sample(clock)) && !gate.Trigger() && gate.Status().Mode == RouteMode.Locked, "hard_no_reopen");
            gate.Stop();
            Require(gate.TryStart() == null && gate.Status().Mode == RouteMode.Stopped, "stop_epoch");
        }

        static void SafetyAndScheduling()
        {
            foreach (var why in new[] {
                new RouteException(Fault.Authentication, "provider_connect_reply", 407),
                new RouteException(Fault.Authentication, "socks_auth_reply", 1),
                new RouteException(Fault.Tls, "provider_tls"),
                new RouteException(Fault.FrontOwner, "front_peer_changed"),
                new RouteException(Fault.Bypass, "other_loopback_listener"),
                new RouteException(Fault.Owner, "app_unassociated") })
            {
                var clock = new FixtureClock();
                var gate = new ExitGate(Sample(clock), clock);
                gate.Start();
                if (why.Fault == Fault.Bypass || why.Fault == Fault.Owner) gate.Lock(why);
                else
                {
                    Require(gate.Trigger(), "new_fixture_round");
                    gate.Apply(gate.TryStart(), new ExitResult(Http.Expected, new IPAddress[2], new[] { why, null }, clock));
                }
                Require(gate.Status().Mode == RouteMode.Locked && gate.Status().Fault.Stage == why.Stage && !gate.Trigger(), "hard_lock");
            }
            var elapsed = new FixtureClock();
            var recovery = new ExitGate(Sample(elapsed), elapsed);
            recovery.Start();
            elapsed.Millis = 30000;
            var crossing = recovery.TryStart();
            elapsed.Millis = 90000;
            Require(recovery.Status().Mode == RouteMode.Paused, "crossing_expiry");
            Require(recovery.Apply(crossing, Sample(elapsed)) && recovery.Status().Streak == 1, "crossing_counts_once");
            elapsed.Millis = 180000;
            Require(recovery.Status().Mode == RouteMode.Paused && recovery.Status().Streak == 0, "recovering_window_expires");

            var retries = new FixtureClock();
            var gateRetry = new ExitGate(Sample(retries), retries);
            gateRetry.Start();
            for (int i = 0; i < 3; i++)
            {
                retries.Millis += 30000;
                Require(gateRetry.Apply(gateRetry.TryStart(), Sample(retries, 0)), "failed_round");
                Require(gateRetry.Status().Next == (i == 0 ? 5000 : 10000), "retry_backoff");
            }
            retries.Millis += 30000;
            var rate = new RouteException(Fault.Target, "exit_http", 429) { RetryAfterSeconds = 60 };
            Require(gateRetry.Apply(gateRetry.TryStart(), new ExitResult(Http.Expected, new IPAddress[2], new[] { rate, null }, retries))
                && gateRetry.Status().Next == 60000, "retry_after");
        }

        static Task SoftPauseLiveRelay() { return SoftPauseLiveRelay(0); }

        static async Task SoftPauseLiveRelay(int realMilliseconds)
        {
            var clock = new FixtureClock();
            var gate = new ExitGate(Sample(clock), clock);
            gate.Start();
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var established = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var upstream = new Fixture())
            using (var relay = new ConnectRelay(new Upstream(Http, async (c, h, p) => { events.Enqueue("dial"); await upstream.Dial(c, h, p).ConfigureAwait(false); events.Enqueue("dial_ok"); }), p => p == pid ? "test" : null,
                (r, t, st, n) => { events.Enqueue(st); if (st == "connect_ok") established.TrySetResult(true); }, e => { }, gate))
            using (var client = new TcpClient())
            {
                var pending = new TaskCompletionSource<bool>();
                var server = upstream.ServeOwned(pid, async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    await pending.Task;
                    for (int elapsed = 0; elapsed < realMilliseconds; elapsed += 5000)
                    {
                        await Task.Delay(Math.Min(5000, realMilliseconds - elapsed)).ConfigureAwait(false);
                        await Wire.Write(stream, ": tick\n\n", None);
                    }
                    await Wire.Write(stream, "data: continued\n\n", None);
                    Require((await Wire.Read(stream, 1, None))[0] == 42, "long_flow_reply");
                }, () => events.Enqueue("fixture_rejected_other_process"));
                await client.ConnectAsync(IPAddress.Loopback, relay.Port);
                var wire = client.GetStream();
                await Wire.Write(wire, "CONNECT aicode.googleapis.com:443 HTTP/1.1\r\n\r\n", None);
                Require((await Wire.Header(wire, 8192, None)).Contains("200"), "committed");
                await established.Task;
                clock.Millis = 90000;
                relay.TestHold = 0;
                Require((await RelayRequest(relay, "aicode.googleapis.com")).Contains("503 Antigravity Route Paused"), "blocked_new_flow");
                pending.SetResult(true);
                for (int elapsed = 0; elapsed < realMilliseconds; elapsed += 5000)
                    Require(Encoding.ASCII.GetString(await Wire.Read(wire, 8, None)) == ": tick\n\n", "sse_keepalive");
                Require(Encoding.ASCII.GetString(await Wire.Read(wire, 17, None)) == "data: continued\n\n", "sse_during_pause");
                await Wire.Write(wire, new byte[] { 42 }, None);
                await server;
                Require(gate.Apply(gate.TryStart(), Sample(clock)), "first");
                clock.Millis += 5000;
                Require(gate.Apply(gate.TryStart(), Sample(clock)), "second");
                var again = upstream.ServeOwned(pid, async stream => {
                    events.Enqueue("accept_restored");
                    await Wire.Header(stream, 8192, None);
                    events.Enqueue("connect_restored");
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                }, () => events.Enqueue("fixture_rejected_other_process"));
                string restored = await RelayRequest(relay, "aicode.googleapis.com");
                Require(restored.Contains("200"), "new_flow_restored/" + String.Join("/", events.ToArray()));
                await again;
            }
        }

        static async Task PauseBeforeCommit()
        {
            var clock = new FixtureClock();
            var gate = new ExitGate(Sample(clock), clock);
            gate.Start();
            var open = new TaskCompletionSource<bool>();
            var proceed = new TaskCompletionSource<bool>();
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            using (var upstream = new Fixture())
            using (var relay = new ConnectRelay(new Upstream(Http, upstream.Dial), p => p == pid ? "test" : null,
                (r, t, st, n) => { }, e => { }, gate))
            {
                relay.TestHold = 0;
                var server = upstream.Serve(async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    open.SetResult(true);
                    await proceed.Task;
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                });
                var request = RelayRequest(relay, "aicode.googleapis.com");
                await open.Task;
                gate.Resume();
                proceed.SetResult(true);
                Require((await request).Contains("503 Antigravity Route Paused"), "precommit_503");
                await server;
                Require(gate.Status().Cause == "power_resume" && gate.Status().Denials == 1, "resume_reason");
            }
        }

        static string Qa(string purpose)
        {
            return Path.Combine(Path.GetTempPath(), "AntigravityRoute-QA-" + purpose + "-" + Guid.NewGuid().ToString("N"));
        }

        static void ServicePause()
        {
            var log = new ServiceLog(Path.Combine(Qa("source"), "synthetic.log"));
            DateTime now = DateTime.Now;
            string prefix = now.ToString("yyyy-MM-dd HH:mm:ss") + " ";
            log.Parse(prefix + "streamGenerateContent Antigravity Route Paused fixture_secret", now);
            Require(log.Summary().Contains("原因未记录") && !log.Snapshot().Contains("fixture_secret"), "local_pause_no_leak");
            log.Parse(prefix + "streamGenerateContent HTTP 503", now);
            Require(log.Summary().Contains("HTTP 503，来源未核实"), "remote_status_separate");
            log.Parse(prefix + "outcome=success valid=true", now);
            Require(log.Summary().Contains("本轮有效"), "login_success");
            log.Parse(prefix + "outcome=error valid=false reason=transient", now);
            Require(log.Summary().Contains("会话校验暂时失败") && !log.Summary().Contains("本轮有效"), "transient_login");
            log.Parse(prefix + "valid=true", now);
            Require(log.Summary().Contains("已有会话有效"), "login_rechecks");
        }

        static void JournalPressure(List<string> report)
        {
            var clock = new FixtureClock();
            string folder = Qa("journal");
            int emitted = 0, merged, dropped;
            long raw = 0;
            using (var journal = new Journal(folder, clock, true))
            {
                const int count = 57662;
                for (int i = 0; i < count; i++)
                {
                    clock.Millis = i * 86400000L / count;
                    int sample = i % 1842;
                    string stage = sample < 936 ? "restricted_host" : sample < 1190 ? "front_owner" :
                        sample < 1443 ? "front_peer" : "api";
                    string state = sample < 936 ? "Restricted/host" : sample < 1443 ? "verified" : "connect_ok";
                    if (sample >= 936 && sample < 1443) journal.RouteEvent(Http, "local", stage,
                        stage == "front_owner" ? "verified/service_topology_and_image/0/kernel_nt_image/open_process/5" : state, 0);
                    else journal.Add(Http.Id, "tool", stage, state, 0);
                    raw += Encoding.UTF8.GetByteCount(clock.Utc.ToString("o") + " " + Http.Id +
                        " route Socks5 front local " + stage + " " + state + " 0\r\n");
                    emitted++;
                    if (i % 128 == 0) journal.FlushQueue();
                }
                merged = journal.Merged; dropped = journal.Dropped;
            }
            long bytes = new DirectoryInfo(folder).GetFiles("log-*.txt").Sum(f => f.Length);
            report.Add("info|journal_bytes|" + raw + "/" + bytes + "/events=" + emitted + "/merged=" + merged + "/dropped=" + dropped);
            Require(bytes <= 192 * 1024 && dropped == 0 && merged > 55000, "bounded_day");
            string day = Path.Combine(folder, "log-" + clock.Utc.ToLocalTime().ToString("yyyy-MM-dd") + ".txt");
            using (var file = new FileStream(day, FileMode.OpenOrCreate, FileAccess.Write)) file.SetLength(Journal.Daily);
            using (var journal = new Journal(folder, clock, true))
            {
                journal.Add(Http.Id, "tool", "test", "outside_daily", 0);
                for (int i = 0; i < 1032; i++)
                {
                    clock.Millis += 1000;
                    journal.Critical(Http.Id, new GateEvent { Kind = "recovered", Time = clock.Utc, Duration = 9000, Status = new RouteStatus {
                        Cause = "evidence_expired", Incident = "123456abcdef", Since = clock.Utc.AddSeconds(-9), Last = clock.Utc, Denials = i } });
                    journal.FlushQueue();
                }
                Require(journal.Limited && !journal.MemoryOnly, "daily_full_ring_alive");
            }
            var ringPath = Path.Combine(folder, "events-v2.ring");
            using (var broken = File.OpenWrite(ringPath)) { broken.Position = 1024 * 7 + 16; broken.WriteByte(255); }
            var ring = new EventRing(ringPath, 0);
            Require(ring.Records.Count() == 511 && ring.Records.Last().Contains("denied=1030"), "ring_corrupt_recover");
            using (var restored = new Journal(folder, clock, true))
                Require(restored.LocalSnapshot().Contains("evidence_expired") && restored.LocalSnapshot().Contains("duration_ms=9000"), "history_after_restart");

            string bad = Qa("unwritable");
            File.WriteAllText(bad, "fixture");
            using (var journal = new Journal(bad, clock, true))
            {
                journal.Add(Http.Id, "tool", "test", "unwritable", 0);
                journal.FlushQueue();
                Require(journal.Unavailable && journal.LocalSnapshot().Contains("unwritable"), "unwritable_keeps_memory");
            }
        }
    }
}
