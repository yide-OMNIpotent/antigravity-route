using System;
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
        const string Wechat = "mp.weixin.qq.com", Resource = "res.wx.qq.com", Core = "accounts.google.com";

        static async Task<int> WebRequest(ConnectRelay relay, string host, int port = 443, string extra = "")
        {
            using (var peer = new TcpClient())
            {
                await peer.ConnectAsync(System.Net.IPAddress.Loopback, relay.Port);
                Stream stream = peer.GetStream();
                await Wire.Write(stream, "CONNECT " + host + ":" + port + " HTTP/1.1\r\n" + extra + "\r\n", None);
                int code = Wire.Status(await Wire.Header(stream, 4096, None));
                if (code != 200) Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "web_denial_closed");
                return code;
            }
        }

        static ConnectRelay ObserveDeny(WebDiagnostics data, Func<int, CancellationToken, WebRole> inspect = null,
            Action auth = null, Action dial = null, Action failure = null)
        {
            return new ConnectRelay(new Upstream(Http, (client, h, p) =>
            {
                if (dial != null) dial();
                throw new RouteException(Fault.Io, "unexpected_dial");
            }), pid => { if (auth != null) auth(); return null; }, (role, target, state, code) => { },
                e => { if (failure != null) failure(); }, web: data, observeOwner: inspect);
        }

        static Task UpstreamOk(Fixture service)
        {
            return service.ServeOwned(Process.GetCurrentProcess().Id, async stream =>
            {
                string header = await Wire.Header(stream, 8192, None);
                Require(header.StartsWith("CONNECT " + Core + ":443 "), "web_core_target_unchanged");
                await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
            }, () => { });
        }

        static async Task DiagPolicy()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            int auth = 0, dials = 0, seen = 0, fails = 0;
            using (var service = new Fixture())
            using (var relay = new ConnectRelay(new Upstream(Http, (c, h, p) =>
            { dials++; return service.Dial(c, h, p); }),
                pid => { auth++; return AppSession.Names[0]; }, (role, target, state, code) => { },
                e => fails++, web: web, observeOwner: (pid, token) => { seen++; return WebRole.Desktop; }))
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    if (pass == 1) Require(web.Start(true, false, false), "d01_on");
                    int before = auth;
                    Require(await WebRequest(relay, Wechat) == 403 && auth == before && dials == pass, "d01_reject_before_authorizer");
                    if (pass == 0) Require(seen == 0, "d01_off_zero_identity");
                    relay.Gate(false, false);
                    Require(await WebRequest(relay, Core) == 503 && dials == pass, "d01_core_pause");
                    relay.Gate(true, false);
                    var supplier = UpstreamOk(service);
                    Require(await WebRequest(relay, Core) == 200, "d01_core_ok");
                    await supplier;
                }
                Require(dials == 2, "d01_core_dial_count");
                Require(fails == 0, "d01_fault_count");
                Require(seen == 1, "d01_on_only_identity_work");
            }
        }

        static async Task DiagOwner()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            int auth = 0, dial = 0, fault = 0;
            var outcomes = new Queue<Func<WebRole>>(new Func<WebRole>[]
            {
                () => WebRole.Desktop, () => WebRole.Backend, () => WebRole.Helper, () => WebRole.Rtc,
                () => WebRole.Untrusted, () => WebRole.Untrusted, () => WebRole.Unknown, () => WebRole.NotChecked,
                () => { throw new ArgumentException(); }, () => { throw new IOException(); }
            });
            var root = new ProcInfo(100, 0, 1000, 0);
            var known = new Dictionary<int, ProcInfo> { { root.Pid, root } };
            var child = new ProcInfo(200, 100, 1100, 1);
            Require(AppSession.ResolveLineage(child.Pid, root, known, id => id == root.Pid ? root : child) == child &&
                known.Count == 1 && !known.ContainsKey(child.Pid), "d02_snapshot_resolution_not_register");
            using (var app = new AppSession())
                Require(app.ObserveOwner(Process.GetCurrentProcess().Id, None) == WebRole.NotChecked && app.RootId == 0,
                    "d02_no_root_not_checked");
            using (var relay = ObserveDeny(web, (pid, token) =>
            {
                Require(pid == Process.GetCurrentProcess().Id, "d02_observed_live_peer");
                return outcomes.Dequeue()();
            }, () => auth++, () => dial++, () => fault++))
            {
                web.Start(true, true, false);
                clock.Millis = 21000;
                web.Mark();
                for (int i = 0; i < 10; i++)
                    Require(await WebRequest(relay, Wechat) == 403, "d02_policy_still_403");
                clock.Millis = 80000;
                var data = web.Summary(false);
                Require(outcomes.Count == 0 && auth == 0 && dial == 0 && fault == 0, "d02_no_auth_side_effects");
                Require(data.Contains("桌面=1 Go=1 辅助=1 RTC=1") && data.Contains("未核验=3 未查=1 不受信=2"),
                    "d02_stable_identity_buckets");
            }
        }

        static async Task DiagPeriodic()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            int rejects = 0, matched = 0;
            using (var relay = ObserveDeny(web))
            {
                for (int bucket = 0; bucket <= 53; bucket++)
                {
                    clock.Millis = bucket * 5000L;
                    if (bucket == 4) web.Start(true, false, false);
                    if (bucket == 8) web.Mark();
                    int count = bucket < 47 ? 3 : bucket < 51 ? 5 : bucket < 53 ? 4 : 2;
                    for (int i = 0; i < count; i++)
                    {
                        Require(await WebRequest(relay, "heartbeat.example") == 403, "d03_periodic_denial");
                        rejects++;
                    }
                    if (bucket % 6 == 0 && bucket < 53)
                    {
                        web.ExitCheck(Sample(clock));
                        matched++;
                    }
                }
                var data = web.Summary(false);
                Require(rejects == 171 && matched == 9 && Occurrences(data, "保留目标 请求=12 每20秒=12.0") == 2 &&
                    data.Contains("保留目标 请求=24 每20秒=12.0") && Occurrences(data, "微信主站 请求=0") == 3 &&
                    data.Contains("阅读40s · 接入丢弃 0 · 已有出口复测 匹配 1") &&
                    !data.Contains("观察到标记后的"), "d03_isolated_window_no_misattribution");
            }

            clock.Millis = 0;
            web = new WebDiagnostics(clock);
            using (var relay = ObserveDeny(web, (pid, token) => WebRole.Backend))
            {
                web.Start(true, false, false);
                for (int block = 0; block < 16; block++)
                {
                    clock.Millis = block * 5000;
                    if (block == 4) web.Mark();
                    Require(await WebRequest(relay, Wechat) == 403, "d03_constant_wechat_denial");
                }
                clock.Millis = 80000;
                var data = web.Summary(false);
                Require(Occurrences(data, "微信主站 请求=4 每20秒=4.0") == 2 &&
                    data.Contains("微信主站 请求=8 每20秒=4.0") && data.Contains("存在主站背景，需对照") &&
                    !data.Contains("观察到标记后的"), "d03_duration_normalization");
            }
        }

        static int Occurrences(string text, string sample)
        { return text.Split(new[] { sample }, StringSplitOptions.None).Length - 1; }

        static async Task DiagTarget()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            using (var relay = ObserveDeny(web, (pid, token) => WebRole.Desktop))
            {
                web.Start(true, false, true);
                clock.Millis = 19000;
                Require(await WebRequest(relay, "other.example") == 403, "d04_other_background");
                clock.Millis = 20000;
                web.Mark();
                foreach (string h in new[] { "mP.WeIXin.Qq.CoM", Resource, "mmbiz.qpic.cn", "mp.weixin.qq.com.other.example", Wechat + "." })
                    Require(await WebRequest(relay, h) == 403, "d04_exact_match");
                Require(await WebRequest(relay, Wechat, 80) == 403, "d04_wrong_port");
                clock.Millis = 80000;
                string text = web.Summary(false);
                Require(text.Contains("微信主站 请求=1") && text.Contains("候选资源 请求=2") &&
                    text.Contains("保留目标 请求=1") && text.Contains("无效请求 请求=2") &&
                    text.Contains("观察到标记后的主站策略拒绝"), "d04_primary_evidence");
            }
            clock.Millis = 100000;
            web.Start(true, true, false);
            clock.Millis += 20000;
            web.Mark();
            clock.Millis += 60000;
            Require(web.Summary(false).Contains("本轮未取得已核验的触发后主站拒绝证据"), "d04_zero_does_not_prove");
        }

        static async Task DiagEpochs()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            using (var relay = ObserveDeny(web))
            {
                web.Start(true, false, true);
                Require(!web.Start(true, false, true), "d05_duplicate_start");
                clock.Millis = 19999;
                Require(!web.Mark(), "d05_early_marker");
                Require(await WebRequest(relay, "other.example") == 403, "d05_19s");
                clock.Millis = 20000;
                Require(web.Mark() && !web.Mark(), "d05_20s_mark_once");
                Require(await WebRequest(relay, "other.example") == 403, "d05_20s");
                clock.Millis = 60000;
                Require(await WebRequest(relay, "other.example") == 403, "d05_60s");
                var old = web.Begin(Wechat, false, true, Wechat);
                clock.Millis = 80000;
                Require(await WebRequest(relay, "other.example") == 403, "d05_80s");
                Require(web.Summary(false).Contains("第 1 轮 · 有效 ·") && web.Summary(false).Contains("到时未完成 1") &&
                    Occurrences(web.Summary(false), "保留目标 请求=1") == 3,
                    "d05_bounds_and_pending_visible");
                web.Start(true, false, false);
                int lateStart = (int)clock.Millis;
                clock.Millis += 60000;
                Require(!web.Mark(), "d05_60s_marker_rejected");
                web.Decide(old, WebDecision.Policy, WebRole.Rtc);
                web.Response(old, 403);
                web.Closed(old);
                clock.Millis = lateStart + 80000;
                Require(web.Summary(false).Contains("未在阅读段标记") && !web.Summary(false).Contains("RTC=1"), "d05_late_record_discarded");
                web.Start(true, false, false);
                web.Interrupt(WebEnd.Wake);
                web.Start(true, false, false);
                web.Interrupt(WebEnd.UserStopped);
                string text = web.Summary(false);
                Require(!text.Contains("第 1 轮") && text.Contains("第 2 轮") && text.Contains("第 3 轮") &&
                    text.Contains("第 4 轮") && text.Contains("系统唤醒") && text.Contains("手动中断"), "d05_retains_three");
                web.Interrupt(WebEnd.SessionEnded);
                Require(!web.HasResults && !web.Start(true, true, true), "d05_session_end_clears");
            }
        }

        static async Task DiagBurst(List<string> results)
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock, WebDiagnostics.OwnerBudget);
            int probes = 0, dials = 0, errors = 0;
            var off = new List<long>();
            var on = new List<long>();
            using (var blocked = new ManualResetEventSlim(false))
            using (var service = new Fixture())
            using (var relay = new ConnectRelay(new Upstream(Http, (c, h, p) => { dials++; return service.Dial(c, h, p); }),
                pid => AppSession.Names[0], (role, target, state, code) => { }, e => errors++, web: web,
                observeOwner: (pid, token) =>
                {
                    Interlocked.Increment(ref probes);
                    blocked.Wait(1200);
                    return WebRole.Backend;
                }))
            {
                relay.Gate(true, false);
                try
                {
                    foreach (bool diagnostic in new[] { false, true })
                    {
                        if (diagnostic) web.Start(true, false, false);
                        var burst = ObserverWaves(relay);
                        for (int i = 0; i < 4; i++)
                        {
                            var server = UpstreamOk(service);
                            var watch = Stopwatch.StartNew();
                            Require(await WebRequest(relay, Core) == 200, "d06_core_under_burst");
                            (diagnostic ? on : off).Add(watch.ElapsedMilliseconds);
                            await server;
                        }
                        Require((await burst).All(code => code == 403), "d06_bounded_rejections");
                        if (!diagnostic) Require(probes == 0, "d06_no_work_while_off");
                    }
                    Require(probes > 0 && probes <= WebDiagnostics.OwnerSlots && dials == 8 && errors == 0, "d06_work_bound_and_core");
                    clock.Millis = 20000;
                    web.Mark();
                    clock.Millis = 80000;
                    Require(web.Summary(false).Contains("无效，存在采样遗漏"), "d06_dropped_visible");
                }
                finally { blocked.Set(); }
            }
            results.Add("info|web_core_ms|off=" + String.Join(",", off) + "|on=" + String.Join(",", on) + "|errors=" + errors);
        }

        static async Task<int[]> ObserverWaves(ConnectRelay relay)
        {
            // Exercise 24 classified requests and the observer's two slots, rather
            // than making this case depend on the new preclassification cap.
            // W14 separately asserts the behavior at that cap.
            var statuses = new List<int>(24);
            for (int wave = 0; wave < 4; wave++)
                statuses.AddRange(await Task.WhenAll(Enumerable.Range(0, 6).Select(i => WebRequest(relay, Wechat))));
            return statuses.ToArray();
        }

        static async Task DiagPrivacy()
        {
            var clock = new FixtureClock();
            var web = new WebDiagnostics(clock);
            var marker = Marker();
            using (var relay = ObserveDeny(web, (pid, token) => WebRole.Desktop))
            {
                web.Start(true, true, false);
                clock.Millis = 20000;
                web.Mark();
                Require(await WebRequest(relay, Wechat, 443, "Proxy-Authorization: " + marker + "\r\n") == 403 &&
                    await WebRequest(relay, marker + ".example") == 403, "d07_live_sensitive_inputs");
                clock.Millis = 80000;
                string summary = web.Summary(false);
                string share = web.Summary(true);
                Require(summary.Contains("微信主站 请求=1") && summary.Contains("桌面=1") && summary.Contains("保留目标 请求=1") &&
                    !summary.Contains(marker) && !summary.Contains(Wechat) && !share.Contains("微信主站") && !share.Contains("前置"), "d07_minimal_preview");
                string target = Qa("web-observation.txt");
                Require(!WebDiagnosisWindow.SaveSummary(target, summary, false, false) && !File.Exists(target) &&
                    !WebDiagnosisWindow.SaveSummary(target, summary, true, true) && !File.Exists(target), "d07_no_unapproved_file");
                Require(WebDiagnosisWindow.SaveSummary(target, summary, true, false) &&
                    File.ReadAllText(target).TrimEnd() == summary && !File.ReadAllText(target).Contains(marker), "d07_export_allowlist");
            }
        }

        static async Task DiagSession()
        {
            Require(Path.GetFileName(DiskProfile.DirectoryPath) == "AntigravityRoute-Browser" &&
                Program.WindowMutex != Program.CurrentReleaseMutex && Program.WindowMutex != Program.StableReleaseMutex &&
                Program.WindowMutex != Program.DiagnosticMutex && Program.WindowMutex != Program.ReadingReleaseMutex,
                "d08_isolated_identity_and_data");
            var clock = new FixtureClock();
            var first = new WebDiagnostics(clock);
            using (var relay = ObserveDeny(first))
            {
                for (int i = 0; i < 4; i++)
                {
                    first.Start(true, i == 1, false);
                    Require(await WebRequest(relay, "different.example") == 403, "d08_synthetic_round");
                    first.Interrupt(WebEnd.WindowClosed);
                    clock.Millis += 1000;
                }
                var state = first.Summary(false);
                Require(!state.Contains("第 1 轮") && Occurrences(state, "保留目标 请求=1") == 3 &&
                    state.Contains("第 2 轮") && state.Contains("第 4 轮"), "d08_reopen_history");
            }
            first.Interrupt(WebEnd.SessionEnded);
            var next = new WebDiagnostics(clock);
            using (var relay = ObserveDeny(next))
            {
                Require(!first.HasResults && !next.HasResults, "d08_no_cross_session_records");
                next.Start(false, false, true);
                Require(await WebRequest(relay, Resource) == 403, "d08_new_session_live");
                next.Interrupt(WebEnd.UserStopped);
                Require(next.Summary(false).Contains("第 1 轮") && next.Summary(false).Contains("候选资源 请求=1") &&
                    !next.Summary(false).Contains("保留目标 请求=1"), "d08_isolated_counts");
            }
        }
    }
}
