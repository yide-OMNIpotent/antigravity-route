using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    enum WebGroup { WechatMain, CandidateResource, GoogleCore, Other, Invalid, Ncbi, Reserved }
    enum WebRole { NotChecked, Unknown, Untrusted, Desktop, Backend, Helper, Rtc }
    enum WebDecision { Policy, Invalid, Owner, Paused, Accepted, RelayError }
    enum WebStep { Header, Caller, Listener, Loopback, Peer, Clash, Reply, Build, FirstUp, FirstDown }
    enum WebEnd { Completed, NoTrigger, UserStopped, WindowClosed, Wake, Safety, SessionEnded, Incomplete }

    sealed class WebDiagnostics
    {
        internal const int Duration = 80000;
        internal const int OwnerBudget = 35;
        internal const int OwnerSlots = 2;
        static readonly int BucketCount = Enum.GetValues(typeof(WebGroup)).Length;
        const int RoleCount = 7, DecisionCount = 6;

        internal sealed class Timing
        {
            internal int Count;
            internal long Min = Int64.MaxValue, Max;
            internal readonly List<long> Samples = new List<long>();
        }

        internal sealed class Cell
        {
            internal int Requests, Closed, Dropped;
            internal readonly int[] Roles = new int[RoleCount], Decisions = new int[DecisionCount];
            internal readonly int[] Responses = new int[4], VerifiedPolicy = new int[4];
            internal int TriggeredPolicy;
            internal long WaitAfterMark = -1;
            internal readonly Dictionary<WebStep, Timing> Times = new Dictionary<WebStep, Timing>();
            internal readonly int[,] ReadingResults = new int[Enum.GetValues(typeof(ReadingStage)).Length,
                Enum.GetValues(typeof(ReadingOutcome)).Length];
            internal readonly int[] Paths = new int[Enum.GetValues(typeof(RelayPath)).Length];
        }

        internal sealed class Round
        {
            internal readonly int Number;
            internal readonly long Start;
            internal readonly bool SameReader, Front, Electron;
            internal readonly Cell[,] Cells = new Cell[3, BucketCount];
            internal readonly int[] Overflow = new int[3], ExitMatch = new int[3], ExitOther = new int[3], Recycled = new int[3];
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
            internal long Trigger = -1;
            internal WebEnd End;
            internal Round(int number, long start, bool sameReader, bool front, bool electron)
            {
                Number = number; Start = start; SameReader = sameReader; Front = front; Electron = electron;
                for (int p = 0; p < 3; p++)
                    for (int g = 0; g < BucketCount; g++) Cells[p, g] = new Cell();
            }
        }

        internal sealed class Ticket
        {
            internal readonly Round Run;
            internal readonly WebGroup Group;
            internal readonly RelayPath Path;
            internal readonly int Phase;
            internal readonly long Offset;
            internal bool Decided, Responded, Closed;

            internal Ticket(Round run, WebGroup group, RelayPath path, int phase, long offset)
            { Run = run; Group = group; Path = path; Phase = phase; Offset = offset; }
            internal Cell Counts { get { return Run.Cells[Phase, (int)Group]; } }
            internal bool Related { get { return Group == WebGroup.WechatMain || Group == WebGroup.CandidateResource || Group == WebGroup.Ncbi; } }
        }

        readonly object sync = new object();
        readonly SemaphoreSlim slots = new SemaphoreSlim(OwnerSlots, OwnerSlots);
        readonly Queue<Round> recent = new Queue<Round>(3);
        readonly RouteClock clock;
#if ROUTE_TEST
        readonly int ownerBudget;
#endif
        volatile Round active;
        bool ended;
        int number;

        internal WebDiagnostics(RouteClock clock
#if ROUTE_TEST
            , int observationBudget = 500
#endif
            )
        {
            this.clock = clock;
#if ROUTE_TEST
            ownerBudget = observationBudget;
#endif
        }

        internal static int Phase(long ms)
        { return ms < 0 || ms >= Duration ? -1 : ms < 20000 ? 0 : ms < 60000 ? 1 : 2; }

        internal bool Start(bool sameReader, bool front, bool electron)
        {
            lock (sync)
            {
                Expire();
                if (ended || active != null) return false;
                active = new Round(++number, clock.Now, sameReader, front, electron);
                return true;
            }
        }

        internal bool Mark()
        {
            lock (sync)
            {
                Expire();
                if (active == null || active.Trigger >= 0) return false;
                long elapsed = clock.Now - active.Start;
                if (Phase(elapsed) != 1) return false;
                active.Trigger = elapsed;
                return true;
            }
        }

        internal void Interrupt(WebEnd reason)
        {
            if (active == null && reason != WebEnd.SessionEnded) return;
            lock (sync)
            {
                Expire();
                if (active != null) Finish(reason);
                if (reason == WebEnd.SessionEnded) { ended = true; recent.Clear(); }
            }
        }

        void Expire()
        {
            if (active == null || clock.Now - active.Start < Duration) return;
            bool missing = active.Overflow.Any(n => n != 0);
            // A connection still under way at the end is counted as unfinished, not as a gap in the sampling.
            foreach (Cell cell in active.Cells) missing |= cell.Dropped > 0;
            Finish(active.Trigger < 0 ? WebEnd.NoTrigger : missing ? WebEnd.Incomplete : WebEnd.Completed);
        }

        void Finish(WebEnd reason)
        {
            var run = active;
            active = null;
            run.End = reason;
            run.Stop.Cancel();
            if (recent.Count == 3) recent.Dequeue();
            recent.Enqueue(run);
        }

        internal static WebGroup Group(string normalized, bool core, bool valid, string authority, bool reserved)
        {
            if (!valid || String.IsNullOrEmpty(normalized)) return WebGroup.Invalid;
            if (core) return WebGroup.GoogleCore;
            if (reserved) return WebGroup.Reserved;
            bool exact = authority != null && String.Equals(authority, normalized, StringComparison.OrdinalIgnoreCase);
            if (exact && normalized == RoutePolicy.WechatHost) return WebGroup.WechatMain;
            if (exact && (normalized == "res.wx.qq.com" || normalized == "mmbiz.qpic.cn")) return WebGroup.CandidateResource;
            return RoutePolicy.IsNcbi(normalized) ? WebGroup.Ncbi : WebGroup.Other;
        }

#if ROUTE_TEST || ROUTE_PREVIEW
        internal Ticket Begin(string normalized, bool core, bool valid, string authority = null)
        { return Begin(Group(normalized, core, valid, authority, false), RelayPath.Denied, Arrival()); }
#endif

        internal long Arrival() { return active == null ? -1 : clock.Now; }

        internal Ticket Begin(WebGroup group, RelayPath path, long arrived)
        {
            var run = active;
            if (run == null || arrived < 0) return null;
            long now = clock.Now;
            long offset = arrived - run.Start;
            int phase = Phase(offset);
            if (phase < 0 || now - run.Start >= Duration) return null;
            lock (sync)
            {
                if (run != active) return null;
                var ticket = new Ticket(run, group, path, phase, offset);
                var cell = ticket.Counts;
                cell.Requests++;
                cell.Paths[(int)path]++;
                // Requests are recorded once their header is complete, which need not be the order of arrival.
                if (run.Trigger >= 0 && offset >= run.Trigger && (cell.WaitAfterMark < 0 || offset - run.Trigger < cell.WaitAfterMark))
                    cell.WaitAfterMark = offset - run.Trigger;
                return ticket;
            }
        }

        internal void Measure(Ticket ticket, WebStep step, long ms)
        {
            lock (sync)
            {
                if (!Current(ticket)) return;
                Timing timing;
                if (!ticket.Counts.Times.TryGetValue(step, out timing)) ticket.Counts.Times.Add(step, timing = new Timing());
                timing.Count++;
                timing.Min = Math.Min(timing.Min, ms);
                timing.Max = Math.Max(timing.Max, ms);
                if (timing.Samples.Count < 256) timing.Samples.Add(ms);
            }
        }

        internal void Overflow()
        {
            var run = active;
            if (run == null) return;
            int phase = Phase(clock.Now - run.Start);
            lock (sync) if (run == active && phase >= 0) run.Overflow[phase]++;
        }

        internal void Recycled()
        {
            var run = active;
            if (run == null) return;
            int phase = Phase(clock.Now - run.Start);
            lock (sync) if (run == active && phase >= 0) run.Recycled[phase]++;
        }

        internal void ExitCheck(ExitResult result)
        {
            var run = active;
            if (run == null) return;
            int phase = Phase(clock.Now - run.Start);
            lock (sync) if (run == active && phase >= 0)
            {
                if (result.State == ExitState.Match && !result.HardFailure) run.ExitMatch[phase]++;
                else run.ExitOther[phase]++;
            }
        }

        bool Current(Ticket ticket)
        { return active == ticket.Run && clock.Now - ticket.Run.Start < Duration; }

        internal void Decide(Ticket ticket, WebDecision decision, WebRole role, bool dropped = false)
        {
            if (ticket == null) return;
            lock (sync)
            {
                if (!Current(ticket) || ticket.Decided) return;
                ticket.Decided = true;
                var entry = ticket.Counts;
                entry.Roles[(int)role]++;
                entry.Decisions[(int)decision]++;
                if (dropped) entry.Dropped++;
                if (decision == WebDecision.Policy && role >= WebRole.Desktop)
                {
                    entry.VerifiedPolicy[(int)role - (int)WebRole.Desktop]++;
                    if (ticket.Run.Trigger >= 0 && ticket.Offset >= ticket.Run.Trigger && ticket.Phase == 1)
                        entry.TriggeredPolicy++;
                }
            }
        }

        internal void Response(Ticket ticket, int code)
        {
            if (ticket == null) return;
            lock (sync)
            {
                if (!Current(ticket) || ticket.Responded) return;
                ticket.Responded = true;
                int index = code == 200 ? 0 : code == 403 ? 1 : code == 502 ? 2 : 3;
                ticket.Counts.Responses[index]++;
            }
        }

        internal void Closed(Ticket ticket)
        {
            if (ticket == null) return;
            lock (sync)
            {
                if (!Current(ticket) || ticket.Closed) return;
                ticket.Closed = true;
                ticket.Counts.Closed++;
            }
        }

        static bool PeerPresent(Socket socket)
        {
            return socket.Connected && !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }

        internal async Task NotePolicy(Ticket ticket, TcpClient client, Func<int, CancellationToken, WebRole> identify)
        {
            if (ticket == null) return;
            if (!ticket.Related || identify == null)
            { Decide(ticket, WebDecision.Policy, WebRole.NotChecked); return; }
            if (ticket.Run.Stop.IsCancellationRequested) return;
            if (!slots.Wait(0))
            { Decide(ticket, WebDecision.Policy, WebRole.NotChecked, true); return; }

            var token = ticket.Run.Stop.Token;
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                CancellationToken work = budget.Token;
                var worker = Task.Run(() =>
                {
                    try
                    {
                        if (work.IsCancellationRequested) return WebRole.Unknown;
                        var socket = client.Client;
                        if (socket == null || !PeerPresent(socket)) return WebRole.Unknown;
                        var local = (IPEndPoint)socket.LocalEndPoint;
                        var remote = (IPEndPoint)socket.RemoteEndPoint;
                        int pid = TcpTable.Owner(remote, local);
                        if (pid == 0 || work.IsCancellationRequested) return WebRole.Unknown;
                        var role = identify(pid, work);
                        if (work.IsCancellationRequested || !PeerPresent(socket) || TcpTable.Owner(remote, local) != pid)
                            return WebRole.Unknown;
                        return PeerPresent(socket) && role >= WebRole.NotChecked && role <= WebRole.Rtc ? role : WebRole.Unknown;
                    }
                    catch (Exception) { return WebRole.Unknown; }
                    finally { slots.Release(); }
                });
#if ROUTE_TEST
                var timeout = Task.Delay(ownerBudget, token);
#else
                var timeout = Task.Delay(OwnerBudget, token);
#endif
                if (await Task.WhenAny(worker, timeout).ConfigureAwait(false) == worker)
                    Decide(ticket, WebDecision.Policy, await worker.ConfigureAwait(false));
                else
                {
                    budget.Cancel();
                    Decide(ticket, WebDecision.Policy, WebRole.Unknown, true);
                }
            }
        }

        internal void Reading(Ticket ticket, ReadingEvent data)
        {
            lock (sync) if (Current(ticket)) ticket.Counts.ReadingResults[(int)data.Stage, (int)data.Outcome]++;
        }

        internal static WebRole AllowedRole(string role)
        {
            int index = Array.IndexOf(AppSession.Names, role);
            return index < 0 ? WebRole.Unknown : (WebRole)((int)WebRole.Desktop + index);
        }

        internal int Elapsed(out bool marked)
        {
            lock (sync)
            {
                Expire();
                marked = active != null && active.Trigger >= 0;
                return active == null ? -1 : (int)(clock.Now - active.Start);
            }
        }

        internal bool HasResults
        {
            get { lock (sync) { Expire(); return active != null || recent.Count > 0; } }
        }

        internal string Summary(bool sharing)
        {
            if (sharing) return "分享模式已隐藏网页诊断摘要。";
            lock (sync)
            {
                Expire();
                if (recent.Count == 0) return "本会话暂无完成或中断的轮次。";
                var output = new StringBuilder();
                foreach (var round in recent)
                {
                    output.AppendFormat(CultureInfo.InvariantCulture, "第 {0} 轮 · {1} · 触发 {2} · 同一阅读器 {3} · 前置 {4} · Electron {5}\r\n",
                        round.Number, EndName(round.End), round.Trigger < 0 ? "未标记" : (round.Trigger / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s",
                        Yes(round.SameReader), Yes(round.Front), Yes(round.Electron));
                    string[] phases = { "背景20s", "阅读40s", "尾部20s" };
                    string[] groups = { "微信主站", "候选资源", "核心目标", "其他目标", "无效请求", "NCBI", "保留目标" };
                    for (int phase = 0; phase < 3; phase++)
                    {
                        output.AppendFormat(CultureInfo.InvariantCulture, "{0} · 接入丢弃 {1} · 已有出口复测 匹配 {2} / 其他 {3} · 回收闲置 {4}\r\n",
                            phases[phase], round.Overflow[phase], round.ExitMatch[phase], round.ExitOther[phase], round.Recycled[phase]);
                        for (int group = 0; group < BucketCount; group++)
                        {
                            var c = round.Cells[phase, group];
                            if (c.Requests == 0 && group != (int)WebGroup.WechatMain) continue;
                            output.AppendFormat(CultureInfo.InvariantCulture,
                                "  {0} 请求={1} 每20秒={2:0.0} | 核验={3} 未核验={4} 未查={5} 不受信={6} 遗漏={7} 待判定={8}\r\n",
                                groups[group], c.Requests, c.Requests / (phase == 1 ? 2.0 : 1.0), c.Roles.Skip(3).Sum(),
                                c.Roles[(int)WebRole.Unknown], c.Roles[(int)WebRole.NotChecked], c.Roles[(int)WebRole.Untrusted],
                                c.Dropped, c.Requests - c.Decisions.Sum());
                            output.AppendFormat(CultureInfo.InvariantCulture,
                                "    判定 策略={0} 格式={1} 归属={2} 暂停={3} 接通={4} 异常={5} | 响应 200={6} 403={7} 502={8} 503={9} | 关闭={10}\r\n",
                                c.Decisions[0], c.Decisions[1], c.Decisions[2], c.Decisions[3], c.Decisions[4], c.Decisions[5],
                                c.Responses[0], c.Responses[1], c.Responses[2], c.Responses[3], c.Closed);
                            output.AppendFormat(CultureInfo.InvariantCulture, "    路径分类 core_isp={0} reading_clash={1} browser_clash={2} denied={3}\r\n",
                                c.Paths[(int)RelayPath.CoreIsp], c.Paths[(int)RelayPath.ReadingClash],
                                c.Paths[(int)RelayPath.BrowserClash], c.Paths[(int)RelayPath.Denied]);
                            for (int step = 0; step < c.ReadingResults.GetLength(0); step++)
                                for (int result = 0; result < c.ReadingResults.GetLength(1); result++)
                                    if (c.ReadingResults[step, result] != 0)
                                        output.AppendFormat(CultureInfo.InvariantCulture,
                                            "    path={4} stage={0} outcome={1} code={2} count={3}\r\n",
                                            (ReadingStage)step, (ReadingOutcome)result,
                                            (ReadingOutcome)result == ReadingOutcome.Authentication ? 407 :
                                            (ReadingOutcome)result == ReadingOutcome.Rejected ? 403 :
                                            (ReadingOutcome)result == ReadingOutcome.Established ? 200 :
                                            (ReadingOutcome)result == ReadingOutcome.Refused ? 10061 : 0,
                                            c.ReadingResults[step, result], group == (int)WebGroup.WechatMain ? "reading_clash" : "browser_clash");
                            if (c.Responses[0] != 0 || c.Decisions.Sum() != 0)
                                output.AppendFormat(CultureInfo.InvariantCulture,
                                    "    接通={0}/{1} 错误或拒绝={2}\r\n", c.Responses[0], c.Decisions.Sum(), c.Decisions.Sum() - c.Decisions[(int)WebDecision.Accepted]);
                            if (c.WaitAfterMark >= 0)
                                output.AppendFormat(CultureInfo.InvariantCulture, "    自标记等到首个新连接 {0} ms\r\n", c.WaitAfterMark);
                            foreach (var metric in c.Times.OrderBy(m => m.Key))
                            {
                                var timing = metric.Value;
                                var sorted = timing.Samples.OrderBy(x => x).ToArray();
                                output.AppendFormat(CultureInfo.InvariantCulture, "    {0} n={1} range_ms={2}–{3}",
                                    metric.Key, timing.Count, timing.Min, timing.Max);
                                if (sorted.Length >= 5)
                                    output.AppendFormat(CultureInfo.InvariantCulture, " median_ms={0:0.0}", (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2.0);
                                if (sorted.Length >= 20)
                                    output.AppendFormat(CultureInfo.InvariantCulture, " p90_ms={0}", sorted[(int)Math.Ceiling(sorted.Length * 0.9) - 1]);
                                if (timing.Count != sorted.Length) output.AppendFormat(CultureInfo.InvariantCulture, " sampled={0}", sorted.Length);
                                output.Append("\r\n");
                            }
                            if (group != (int)WebGroup.WechatMain && group != (int)WebGroup.CandidateResource && c.Roles.Skip(3).Sum() != 0)
                                output.AppendFormat(CultureInfo.InvariantCulture, "    归属 桌面={0} Go={1} 辅助={2} RTC={3}\r\n",
                                    c.Roles[3], c.Roles[4], c.Roles[5], c.Roles[6]);
                            if (group == (int)WebGroup.WechatMain || group == (int)WebGroup.CandidateResource)
                                output.AppendFormat(CultureInfo.InvariantCulture,
                                    "    已核验且被目标策略拒绝={0} 每20秒={6:0.0}（桌面={1} Go={2} 辅助={3} RTC={4}） 标记后阅读段={5}\r\n",
                                    c.VerifiedPolicy.Sum(), c.VerifiedPolicy[0], c.VerifiedPolicy[1], c.VerifiedPolicy[2],
                                    c.VerifiedPolicy[3], c.TriggeredPolicy, c.VerifiedPolicy.Sum() / (phase == 1 ? 2.0 : 1.0));
                        }
                    }
                    if (round.End == WebEnd.Completed || round.End == WebEnd.Incomplete)
                    {
                        output.Append("  结论（阅读段和尾部").Append(round.End == WebEnd.Completed ? "" : "，有采样遗漏，计数可能偏少").Append("）\r\n");
                        output.Append("    NCBI  ").Append(Conclusion(round, WebGroup.Ncbi)).Append("\r\n");
                        output.Append("    普通网页  ").Append(Conclusion(round, WebGroup.Other)).Append("\r\n");
                        output.Append("    图片等资源  ").Append(Conclusion(round, WebGroup.CandidateResource)).Append("\r\n");
                        output.Append("    微信主站  ").Append(Conclusion(round, WebGroup.WechatMain)).Append(WechatEvidence(round)).Append("\r\n\r\n");
                    }
                    else output.Append("  结论  本轮不用于归因\r\n\r\n");
                }
                return output.ToString().TrimEnd();
            }
        }

        static string Conclusion(Round round, WebGroup group)
        {
            var cells = new[] { round.Cells[1, (int)group], round.Cells[2, (int)group] };
            var parts = new List<string>();
            Action<string, int> add = (name, count) => { if (count > 0) parts.Add(name + " " + count); };
            Func<ReadingOutcome, int> outcome = kind => cells.Sum(cell =>
                Enumerable.Range(0, cell.ReadingResults.GetLength(0)).Sum(stage => cell.ReadingResults[stage, (int)kind]));
            // The front accepts a tunnel before it reaches the site, so data that came back is counted on its own.
            int connected = cells.Sum(cell => cell.Responses[0]);
            int strangers = cells.Sum(cell => cell.Decisions[(int)WebDecision.Owner]);
            int answered = cells.Sum(cell => cell.Times.ContainsKey(WebStep.FirstDown) ? cell.Times[WebStep.FirstDown].Count : 0);
            if (connected > 0) parts.Add("接通 " + connected + "，" + answered + " 条收到网站数据");
            add("名额已满", outcome(ReadingOutcome.Busy));
            add("超时", outcome(ReadingOutcome.Timeout));
            add("Clash 拒绝", outcome(ReadingOutcome.Rejected) + outcome(ReadingOutcome.Authentication) + outcome(ReadingOutcome.Refused));
            // An unverified calling program is also recorded as an unknown identity. Here it is a reason of its own.
            add("Clash 身份未确认", outcome(ReadingOutcome.IdentityUnknown) + outcome(ReadingOutcome.IdentityChanged) - strangers);
            add("进程未核验", strangers);
            add("线路暂停", cells.Sum(cell => cell.Decisions[(int)WebDecision.Paused]));
            add("中断或其他错误", outcome(ReadingOutcome.Error));
            add("被策略拒绝", cells.Sum(cell => cell.Decisions[(int)WebDecision.Policy]));
            add("到时未完成", cells.Sum(cell => cell.Requests - cell.Decisions.Sum()));
            return parts.Count == 0 ? "无新连接" : String.Join(" · ", parts);
        }

        static string WechatEvidence(Round round)
        {
            var background = round.Cells[0, (int)WebGroup.WechatMain];
            var triggered = round.Cells[1, (int)WebGroup.WechatMain];
            if (triggered.Requests > 0 && triggered.Decisions[(int)WebDecision.Policy] == 0) return "";
            return "。" + (background.Requests == 0 && triggered.TriggeredPolicy > 0 ? "观察到标记后的主站策略拒绝，需多轮及正文对照" :
                background.Requests > 0 ? "存在主站背景，需对照" : "本轮未取得已核验的触发后主站拒绝证据");
        }

        static string Yes(bool value) { return value ? "是" : "否"; }
        static string EndName(WebEnd end)
        {
            switch (end)
            {
                case WebEnd.Completed: return "有效";
                case WebEnd.NoTrigger: return "无效，未在阅读段标记";
                case WebEnd.UserStopped: return "无效，手动中断";
                case WebEnd.WindowClosed: return "无效，诊断窗口关闭";
                case WebEnd.Wake: return "无效，系统唤醒";
                case WebEnd.Safety: return "无效，线路安全状态变化";
                case WebEnd.Incomplete: return "无效，存在采样遗漏";
                default: return "无效，会话结束";
            }
        }
    }
}
