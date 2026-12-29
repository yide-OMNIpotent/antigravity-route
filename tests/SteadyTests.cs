using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    // An unstable supplier drops connections at random. The route must live with that and still stop on a wrong exit.
    // Nothing here opens a port that answers: both ends of every connection belong to the test.
    static partial class SelfTest
    {
        static readonly IPAddress WrongExit = IPAddress.Parse("1.0.0.1");

        static ExitResult Seen(FixtureClock clock, IPAddress first, IPAddress second, RouteException firstError = null,
            RouteException secondError = null, long evidence = -1)
        { return new ExitResult(Http.Expected, new[] { first, second }, new[] { firstError, secondError }, clock, evidence); }

        static RouteException Dropped(string stage = "socks_method_reply") { return new RouteException(Fault.Io, stage, 1); }

        static void N15OneSource()
        {
            foreach (bool first in new[] { true, false })
            {
                var clock = new FixtureClock();
                Func<ExitResult> one = () => first ? Seen(clock, Http.Expected, null, null, Dropped()) :
                    Seen(clock, null, Http.Expected, Dropped());
                Require(!ExitGate.Fresh(one(), clock), "n15_start_needs_both");
                var gate = new ExitGate(Sample(clock), clock);
                gate.Start();
                for (int i = 0; i < 12; i++)
                {
                    clock.Millis += 30000;
                    Require(gate.Apply(gate.TryStart(), one()), "n15_applied");
                    var now = gate.Status();
                    Require(now.Mode == RouteMode.Running && now.Age == 0 && now.Next == 30000, "n15_one_source_is_enough");
                    gate.Admit(null);
                }
                clock.Millis += 90000;
                Require(gate.Status().Mode == RouteMode.Paused, "n15_no_evidence_still_pauses");
                gate.Apply(gate.TryStart(), one());
                Require(gate.Status().Mode == RouteMode.Recovering, "n15_first_of_two");
                clock.Millis += 5000;
                gate.Apply(gate.TryStart(), one());
                Require(gate.Status().Mode == RouteMode.Running, "n15_two_rounds_recover");
            }
            var tls = new RouteException(Fault.Tls, "exit_tls");
            var denied = new RouteException(Fault.Authentication, "socks_auth_reply", 1);
            var time = new FixtureClock();
            foreach (var bad in new[] { Seen(time, Http.Expected, WrongExit), Seen(time, WrongExit, null, null, Dropped()),
                Seen(time, null, WrongExit, Dropped()), Seen(time, Http.Expected, null, null, tls), Seen(time, Http.Expected, null, null, denied),
                Seen(time, Http.Expected, IPAddress.Parse("2606:4700:4700::1111")) })
            {
                var gate = new ExitGate(Sample(time), time);
                gate.Start();
                gate.Trigger();
                gate.Apply(gate.TryStart(), bad);
                Require(gate.Status().Mode == RouteMode.Locked, "n15_wrong_exit_locks");
            }
            Require(!new ExitResult(null, new[] { Http.Expected, null }, new RouteException[2], time).Enough &&
                !Seen(time, null, null, Dropped(), Dropped()).Enough, "n15_nothing_to_compare");
            foreach (string stage in new[] { "exit_address", "exit_http", "exit_length" })
                Require(!Seen(time, Http.Expected, null, null, new RouteException(Fault.Protocol, stage)).Enough, "n15_unreadable_answer_is_not_silence");
            Require(Seen(time, Http.Expected, null, null, new RouteException(Fault.Target, "exit_http", 503)).Enough, "n15_source_out_of_service");
            var limited = new RouteException(Fault.Target, "exit_http", 429) { RetryAfterSeconds = 600 };
            var busy = new ExitGate(Sample(time), time);
            busy.Start();
            busy.Trigger();
            busy.Apply(busy.TryStart(), Seen(time, null, null, Dropped(), limited));
            Require(busy.Status().Next == 5000, "n15_one_limited_source_does_not_stop_the_other");
            var steady = new ExitGate(Sample(time), time);
            steady.Start();
            for (int i = 0; i < 4; i++)
            {
                time.Millis += i == 0 ? 30000 : steady.Status().Next;
                steady.Apply(steady.TryStart(), Seen(time, null, null, Dropped(), Dropped()));
                Require(steady.Status().Next == (i == 0 ? 5000 : 10000), "n15_keeps_trying");
            }
        }

        static void N16EvidenceTime()
        {
            var clock = new FixtureClock();
            var gate = new ExitGate(Sample(clock), clock);
            gate.Start();
            clock.Millis = 30000;
            var round = gate.TryStart();
            clock.Millis = 46000; // the first source answered at 31 s, the second gave up at 46 s
            gate.Apply(round, Seen(clock, Http.Expected, null, null, Dropped(), 31000));
            Require(gate.Status().Age == 15000 && gate.Status().Last == clock.Wall.AddMilliseconds(31000), "n16_age_starts_at_the_match");

            clock.Millis = 115000;
            round = gate.TryStart();
            clock.Millis = 118000;
            gate.Confirm(round);
            clock.Millis = 125000; // more than 90 s since the round before
            Require(gate.Status().Mode == RouteMode.Running && gate.Status().Age == 7000, "n16_match_counts_at_once");
            gate.Admit(null);
            gate.Apply(round, Seen(clock, Http.Expected, WrongExit));
            Require(gate.Status().Mode == RouteMode.Locked, "n16_later_mismatch_still_locks");
            gate.Confirm(round);
            Require(gate.Status().Mode == RouteMode.Locked, "n16_lock_stays");

            gate = new ExitGate(Sample(clock), clock);
            gate.Start();
            gate.Trigger();
            var old = gate.TryStart();
            clock.Millis += 90000;
            Require(gate.Status().Mode == RouteMode.Paused, "n16_expired");
            gate.Confirm(old);
            Require(gate.Status().Mode == RouteMode.Paused && gate.Status().Age == 90000, "n16_pause_needs_two_rounds");
            gate.Apply(old, Seen(clock, null, null, Dropped(), Dropped()));
            gate.Confirm(old);
            Require(gate.Status().Age == 90000, "n16_finished_round_is_void");
        }

        static async Task N17ProbeRetries()
        {
            string ipify = ExitMonitor.Sources[0], aws = ExitMonitor.Sources[1];
            var asked = new List<string>();
            ExitMonitor kept = null;
            Func<Func<string, int, IPAddress>, Task<ExitResult>> run = async answer =>
            {
                asked.Clear();
                int matches = 0;
                var monitor = kept ?? new ExitMonitor(Http, new Upstream(Http, (c, h, p) => { throw new InvalidOperationException(); }));
                monitor.TestSource = host =>
                {
                    asked.Add(host);
                    return Task.FromResult(answer(host, asked.Count(h => h == host)));
                };
                var result = await monitor.Check(None, null, () => matches++);
                Require(matches == result.Samples.Count(ip => Http.Expected.Equals(ip)), "n17_reports_each_match");
                return result;
            };
            var seen = await run((host, attempt) => { if (attempt < 3) throw Dropped(); return Http.Expected; });
            Require(seen.State == ExitState.Match && asked.Count == 6, "n17_two_drops_are_survived");
            seen = await run((host, attempt) => { if (host == ipify) throw Dropped(); return Http.Expected; });
            Require(seen.State == ExitState.Insufficient && seen.Enough && asked.Count == 4 && seen.Failures[0].Attempt == 3, "n17_gives_up_after_three");
            seen = await run((host, attempt) => { throw new RouteException(Fault.Timeout, "exit_tls"); });
            Require(!seen.Enough && !seen.HardFailure && asked.Count == 6, "n17_timeouts_are_retried");
            seen = await run((host, attempt) => { throw new RouteException(Fault.Target, "exit_http", 429); });
            Require(!seen.Enough && asked.Count == 2, "n17_rate_limit_is_respected");
            seen = await run((host, attempt) => { throw new RouteException(Fault.Authentication, "socks_auth_reply", 1); });
            Require(seen.HardFailure && asked.Count == 1, "n17_refused_login_stops");
            seen = await run((host, attempt) => WrongExit);
            Require(seen.HardFailure && asked.Count == 1, "n17_wrong_exit_stops");
            seen = await run((host, attempt) => { if (host == ipify) throw new RouteException(Fault.Family, "exit_address"); return Http.Expected; });
            Require(seen.HardFailure && asked.Count == 1, "n17_ipv6_stops");
            kept = new ExitMonitor(Http, new Upstream(Http, (c, h, p) => { throw new InvalidOperationException(); }));
            Func<string, int, IPAddress> limited = (host, attempt) =>
            { if (host == aws) throw new RouteException(Fault.Target, "exit_http", 429) { RetryAfterSeconds = 600 }; return Http.Expected; };
            seen = await run(limited);
            Require(seen.Enough && asked.Count == 2, "n17_first_refusal");
            seen = await run(limited);
            Require(seen.Enough && asked.SequenceEqual(new[] { ipify }) && seen.Failures[1].Code == 429 &&
                seen.Failures[1].RetryAfterSeconds > 500, "n17_limited_source_is_left_alone");
            kept = null;
            seen = await run((host, attempt) => { if (attempt == 1) throw Dropped(); return host == aws ? WrongExit : Http.Expected; });
            Require(seen.State == ExitState.Mismatch, "n17_wrong_exit_after_retry");
        }

        static async Task N18DialRetries()
        {
            var pauses = new List<int>();
            int dials = 0;
            Func<Func<int, Exception>, bool, Action, Task<RouteException>> run = async (failure, retry, ensure) =>
            {
                pauses.Clear(); dials = 0;
                var upstream = new Upstream(Http, (c, h, p) => { throw failure(++dials); });
                upstream.TestRetryPause = ms => { pauses.Add(ms); return Task.FromResult(0); };
                try { using (await upstream.OpenTunnelAsync("test.example", 443, None, retry, ensure)) { } }
                catch (RouteException e) { return e; }
                throw new RouteException(Fault.Protocol, "n18_expected_failure");
            };
            Func<int, Exception> dropped = _ => new SocketException(10054), silent = _ => new SocketException(10060);
            var last = await run(dropped, true, null);
            Require(dials == 8 && last.Attempt == 8 && pauses.SequenceEqual(new[] { 150, 300, 600, 1200, 2400, 4000, 4000 }), "n18_drops");
            await run(silent, true, null);
            Require(dials == 2, "n18_timeouts_only_twice");
            await run(n => n == 2 || n == 4 ? silent(n) : dropped(n), true, null);
            Require(dials == 4, "n18_second_timeout_ends_it");
            await run(dropped, false, null);
            Require(dials == 1, "n18_no_retry_unless_asked");
            await run(n => n < 3 ? dropped(n) : new RouteException(Fault.Authentication, "socks_auth_reply", 1), true, null);
            Require(dials == 3, "n18_refused_login_stops");
            last = await run(dropped, true, () => { if (dials == 2) throw new RouteException(Fault.Stale, "relay_gate"); });
            Require(dials == 2 && last.Fault == Fault.Stale, "n18_pause_stops_retries");
        }

        // Two connected sockets. The listener lives only until the second one arrives and never answers anybody.
        static async Task<TcpClient> Join(TcpClient near)
        {
            var door = new TcpListener(IPAddress.Loopback, 0);
            door.Start(1);
            try
            {
                var connecting = near.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)door.LocalEndpoint).Port);
                var far = await door.AcceptTcpClientAsync();
                await connecting;
                if (far.Client.RemoteEndPoint.Equals(near.Client.LocalEndPoint)) return far;
                far.Close();
                throw new RouteException(Fault.Protocol, "fixture_joined_by_other_process");
            }
            finally { door.Stop(); }
        }

        sealed class Bench : IDisposable
        {
            internal readonly FixtureClock Clock = new FixtureClock();
            internal readonly ExitGate Gate;
            internal readonly ConnectRelay Relay;
            internal readonly ConcurrentQueue<TcpClient> Suppliers = new ConcurrentQueue<TcpClient>();
            internal readonly ConcurrentQueue<Fault> Faults = new ConcurrentQueue<Fault>();
            internal string Role = GoodRole;
            internal volatile int Dials;

            internal Bench(long hold = 20000)
            {
                Gate = new ExitGate(Sample(Clock), Clock);
                Gate.Start();
                ConnectRelay.TestDetached = true;
                try
                {
                    Relay = new ConnectRelay(new Upstream(Http, async (client, host, port) =>
                    {
                        Suppliers.Enqueue(await Join(client));
                        Dials++;
                    }), pid => pid == OwnPid ? Role : null, (a, b, c, d) => { }, e => { Faults.Enqueue(e.Fault); Gate.Lock(e); }, Gate);
                }
                finally { ConnectRelay.TestDetached = false; }
                Relay.TestHold = hold;
            }

            internal async Task<TcpClient> Ask(string host = Core)
            {
                var client = new TcpClient();
                Relay.TestServe(await Join(client));
                await Wire.Write(client.GetStream(), "CONNECT " + host + ":443 HTTP/1.1\r\n\r\n", None);
                return client;
            }

            internal async Task<Stream> Supplier(int number, int expected = 0)
            {
                await WaitFor(() => Dials == Math.Max(number, expected), "bench_dial_" + number);
                var stream = Suppliers.ElementAt(number - 1).GetStream();
                Require((await Wire.Header(stream, 8192, None)).StartsWith("CONNECT " + Core + ":443 ", StringComparison.Ordinal), "bench_target");
                return stream;
            }

            internal void Pause() { Clock.Millis += ExitGate.Lifetime; Require(Gate.Status().Mode == RouteMode.Paused, "bench_paused"); }

            internal void Recover()
            {
                Require(Gate.Apply(Gate.TryStart(), Sample(Clock)), "bench_first_round");
                Clock.Millis += 5000;
                Require(Gate.Apply(Gate.TryStart(), Sample(Clock)) && Gate.Status().Mode == RouteMode.Running, "bench_second_round");
            }

            // Finished tunnels stay until the supplier closes its end as well.
            internal Task Quiet() { foreach (var end in Suppliers) end.Close(); return WaitEmpty(Relay); }

            public void Dispose() { Relay.Dispose(); foreach (var end in Suppliers) end.Close(); }
        }

        static async Task Carries(TcpClient client, Stream supplier)
        {
            await Wire.Write(supplier, "HTTP/1.1 200 OK\r\n\r\n", None);
            Require(await TunnelStatus(client) == 200, "bench_tunnel");
            await Wire.Write(client.GetStream(), new byte[] { 42 }, None);
            Require((await Wire.Read(supplier, 1, None))[0] == 42, "bench_up");
            await Wire.Write(supplier, new byte[] { 43 }, None);
            Require((await Wire.Read(client.GetStream(), 1, None))[0] == 43, "bench_down");
        }

        static async Task N19HeldRequests()
        {
            using (var bench = new Bench())
            {
                bench.Pause();
                using (var client = await bench.Ask())
                using (var second = await bench.Ask())
                {
                    var answer = TunnelStatus(client);
                    await Task.Delay(400);
                    Require(!answer.IsCompleted && bench.Dials == 0, "n19_waits_without_dialling");
                    bench.Gate.Resume(); // the computer wakes while the requests wait
                    await Task.Delay(250);
                    Require(!answer.IsCompleted && bench.Dials == 0 && bench.Gate.Status().Denials == 0, "n19_wake_keeps_waiting");
                    bench.Recover();
                    for (int i = 1; i <= 2; i++)
                        await Wire.Write(await bench.Supplier(i, 2), "HTTP/1.1 200 OK\r\n\r\n", None);
                    Require(await answer == 200 && await TunnelStatus(second) == 200, "n19_goes_on_after_recovery");
                    Require(bench.Gate.Status().RecoveredDenials == 0, "n19_nothing_was_refused");
                }
                await bench.Quiet();
            }
            using (var bench = new Bench(300))
            {
                bench.Pause();
                using (var client = await bench.Ask())
                    Require(await TunnelStatus(client) == 503 && bench.Dials == 0 && bench.Gate.Status().Denials == 1, "n19_patience_ends");
                await bench.Quiet();
            }
            using (var bench = new Bench())
            {
                bench.Pause();
                (await bench.Ask()).Close();
                await bench.Quiet();
                Require(bench.Dials == 0 && bench.Gate.Status().Denials == 0, "n19_client_gave_up");
                using (var client = await bench.Ask("myaccount.google.com"))
                    Require(await TunnelStatus(client) == 403, "n19_forbidden_target_does_not_wait");
                using (var client = await bench.Ask())
                {
                    var answer = TunnelStatus(client);
                    await Task.Delay(250);
                    Require(!answer.IsCompleted, "n19_waiting_before_lock");
                    bench.Gate.Lock(new RouteException(Fault.Mismatch, "exit_compare"));
                    Require(await answer != 200 && bench.Dials == 0, "n19_lock_ends_the_wait");
                }
                await bench.Quiet();
            }
            using (var bench = new Bench())
            {
                bench.Role = null;
                bench.Pause();
                using (var client = await bench.Ask())
                    Require(await TunnelStatus(client) == 403 && bench.Dials == 0, "n19_unknown_process_does_not_wait");
            }
            using (var bench = new Bench())
            {
                bench.Pause();
                using (var client = await bench.Ask())
                {
                    var answer = TunnelStatus(client);
                    await Task.Delay(250);
                    Require(!answer.IsCompleted, "n19_waiting_before_identity_change");
                    bench.Role = null; // the process behind the connection is no longer the one that was checked
                    bench.Recover();
                    Require(await answer == 403 && bench.Dials == 0, "n19_identity_is_checked_again");
                }
            }
        }

        static async Task N20CutShort()
        {
            using (var bench = new Bench())
            {
                using (var client = await bench.Ask())
                {
                    var first = await bench.Supplier(1);
                    bench.Pause();
                    Require(await BrowserSocketClosed(first), "n20_old_attempt_is_closed");
                    var answer = TunnelStatus(client);
                    await Task.Delay(250);
                    Require(!answer.IsCompleted && bench.Dials == 1, "n20_waits");
                    bench.Recover();
                    var second = await bench.Supplier(2);
                    await Wire.Write(second, "HTTP/1.1 200 OK\r\n\r\n", None);
                    Require(await answer == 200, "n20_answered_by_new_attempt");
                    await Wire.Write(client.GetStream(), new byte[] { 42 }, None);
                    Require((await Wire.Read(second, 1, None))[0] == 42, "n20_payload");
                    bench.Pause(); // an answered request is not touched by a pause
                    await Wire.Write(second, new byte[] { 43 }, None);
                    Require((await Wire.Read(client.GetStream(), 1, None))[0] == 43, "n20_established_flow_survives");
                    Require(bench.Gate.Status().Denials == 0 && bench.Faults.Count == 0, "n20_quiet");
                }
                await bench.Quiet();
            }
            using (var bench = new Bench())
            {
                bool hold = true;
                var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bench.Relay.TestBeforeReply = async token =>
                {
                    if (!hold) return;
                    ready.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                };
                using (var client = await bench.Ask())
                {
                    var first = await bench.Supplier(1);
                    await Wire.Write(first, "HTTP/1.1 200 OK\r\n\r\n", None);
                    await ready.Task;
                    hold = false;
                    bench.Gate.Resume();
                    Require(await BrowserSocketClosed(first), "n20_ready_tunnel_is_closed");
                    bench.Recover();
                    await Carries(client, await bench.Supplier(2));
                }
                await bench.Quiet();
            }
            using (var bench = new Bench())
            using (var client = await bench.Ask())
            {
                var first = await bench.Supplier(1);
                bench.Gate.Lock(new RouteException(Fault.Mismatch, "exit_compare"));
                Require(await BrowserSocketClosed(first) && await TunnelStatus(client) != 200 && bench.Dials == 1, "n20_lock_does_not_retry");
                await bench.Quiet();
            }
        }
    }
}
