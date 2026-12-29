using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    sealed class EventRing
    {
        internal const int Slot = 1024;
        readonly string file;
        readonly int capacity;
        long sequence;
        readonly SortedDictionary<long, string> records = new SortedDictionary<long, string>();
        internal int Reserved { get { return capacity * Slot; } }
        internal IEnumerable<string> Records { get { return records.Values; } }

        internal EventRing(string file, long allowed)
        {
            this.file = file;
            long length = File.Exists(file) ? new FileInfo(file).Length : 0;
            if (length < 0 || length > 512 * Slot || length % Slot != 0) return;
            capacity = length == 0 ? (int)Math.Min(512, Math.Max(0, allowed / Slot)) : (int)(length / Slot);
            if (length == 0) return;
            using (var stream = File.OpenRead(file))
            using (var reader = new BinaryReader(stream))
            {
                for (int i = 0; i < length / Slot; i++)
                {
                    stream.Position = i * Slot;
                    long seq = reader.ReadInt64();
                    int size = reader.ReadInt32();
                    uint check = reader.ReadUInt32();
                    if (seq <= 0 || (seq - 1) % capacity != i || size <= 0 || size > Slot - 16) continue;
                    byte[] bytes = reader.ReadBytes(size);
                    if (bytes.Length != size || Hash(seq, bytes) != check) continue;
                    string line = Encoding.UTF8.GetString(bytes);
                    if (!Regex.IsMatch(line, @"\A[0-9T:Z.+\- ]+ \S+ (started|paused|locked|recovering|recovered|stopped|power_resume|recovery_expired|checkpoint) [A-Za-z0-9_=: ./+\-]+\z")) continue;
                    records[seq] = line;
                    sequence = Math.Max(sequence, seq);
                }
            }
        }

        static uint Hash(long seed, byte[] bytes)
        {
            uint hash = unchecked(2166136261u ^ (uint)seed ^ (uint)(seed >> 32) ^ (uint)bytes.Length);
            foreach (byte value in bytes) hash = unchecked((hash ^ value) * 16777619u);
            return hash;
        }

        internal void Write(string value)
        {
            if (capacity == 0) return;
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > Slot - 16) return;
            long next = sequence + 1;
            using (var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            using (var writer = new BinaryWriter(stream))
            {
                if (stream.Length == 0) stream.SetLength(Reserved);
                if (stream.Length != Reserved) throw new IOException();
                stream.Position = ((next - 1) % capacity) * Slot;
                writer.Write(next);
                writer.Write(bytes.Length);
                writer.Write(Hash(next, bytes));
                writer.Write(bytes);
                writer.Flush();
            }
            sequence = next;
            records[next] = value;
            records.Remove(next - capacity);
        }
    }

    sealed class Journal : IDisposable
    {
        internal const int Daily = 256 * 1024, Total = 4 * 1024 * 1024;
        readonly string root;
        readonly RouteClock clock;
        readonly bool inline;
        readonly object sync = new object(), disk = new object();
        readonly Queue<string> recent = new Queue<string>(), ordinary = new Queue<string>(), critical = new Queue<string>();
        readonly Queue<string> history = new Queue<string>();
        readonly Dictionary<string, Aggregate> stats = new Dictionary<string, Aggregate>();
        EventRing ring;
        bool running, closed;
        long dayBytes, total, bucket = -1;
        string date;
        internal int Merged { get; private set; }
        internal int Dropped { get; private set; }
        internal volatile bool Limited, Unavailable, MemoryOnly;
        internal string Root { get { return root; } }
        readonly Queue<string> sessionEvents = new Queue<string>();
        string activeSession;
        long sessionStart;

        internal void BeginSession(string id)
        {
            lock (sync)
            {
                activeSession = id;
                sessionStart = clock.Now;
                sessionEvents.Clear();
            }
        }

        void ShareEvent(string session, string phase, string category, int code, int samples, int recovery = 0)
        {
            lock (sync)
            {
                if (closed || activeSession == null || session != activeSession) return;
                Remember(sessionEvents, String.Format(CultureInfo.InvariantCulture,
                    "+{0}s phase={1} category={2} code={3} samples={4} recovery={5}/2",
                    Math.Max(0, clock.Now - sessionStart) / 1000, phase, category, code, samples, recovery), 180);
            }
        }

        internal void Failure(string session, RouteException error)
        {
            ShareEvent(session, Phase(error.Stage), error.Fault.ToString(), error.Code, 0);
            Add(session, "tool", error.Stage, error.Fault.ToString(), error.Code);
        }

        internal static string Phase(string stage)
        {
            if (stage.StartsWith("front_", StringComparison.Ordinal)) return "front";
            if (stage.StartsWith("provider_", StringComparison.Ordinal) || stage.StartsWith("socks_", StringComparison.Ordinal)) return "provider";
            if (stage.StartsWith("exit_", StringComparison.Ordinal)) return "exit";
            if (stage.StartsWith("app_", StringComparison.Ordinal) || stage == "legacy_route") return "app";
            return "route";
        }

        sealed class Aggregate
        {
            internal DateTime First, Last;
            internal int Count;
        }

        internal Journal(string root, RouteClock clock = null, bool inline = false)
        {
            this.root = root;
            this.clock = clock ?? RouteClock.Live;
            this.inline = inline;
            MemoryOnly = root == null;
            if (root == null) return;
            try { Initialize(); }
            catch (Exception) { Unavailable = MemoryOnly = true; }
        }

        void Initialize()
        {
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, "events-v2.ring");
            long ordinaryBytes = new DirectoryInfo(root).GetFiles("log-????-??-??.txt").Sum(f => f.Length);
            if (ring == null)
            {
                ring = new EventRing(path, Total - ordinaryBytes);
                lock (sync) foreach (string line in ring.Records.Reverse().Take(20).Reverse()) history.Enqueue(line);
            }
            MemoryOnly = ring.Reserved == 0;
            total = ordinaryBytes + ring.Reserved;
            date = null;
        }

        static string Safe(string value)
        {
            if (String.IsNullOrEmpty(value)) return "-";
            if (value.Length > 120 || !Regex.IsMatch(value, @"\A[a-zA-Z0-9_./-]+\z")) return "omitted";
            return value;
        }

        static string Id(string value)
        { return value != null && Regex.IsMatch(value, @"\A[0-9a-f]{12}\z") ? value : "-"; }

        static string Stamp(DateTime value) { return value.ToString("o", CultureInfo.InvariantCulture); }

        internal void Add(string session, string role, string category, string state, int code)
        {
            if (category == "restricted_host") ShareEvent(session, "relay", "Restricted", code, 0);
            else if (category == "app" && state == "launched") ShareEvent(session, "app", "launched", code, 0);
            else if (category == "model" && state == "reply_confirmed") ShareEvent(session, "model", "reply_confirmed", code, 0);
            string key = Id(session) + " " + Safe(role) + " " + Safe(category) + " " + Safe(state);
            bool repeat = state == "connect_ok" || state == "closed" || state == "stream_ended" || category == "restricted_host" || state == "Stale/relay_gate";
            AddEntry(key, Stamp(clock.Utc) + " " + key + " " + code, repeat);
        }

        internal static string RouteLine(RouteConfig config, string source, string stage, string result, int count, RouteException error)
        {
            string mode = config.Kind == ProxyKind.Current ? "current" : config.Front == 0 ? "direct" : "front";
            return Stamp(DateTime.UtcNow) + " " + Id(config.Id) + " route " + config.Kind + " " + mode + " " +
                Safe(source) + " " + Safe(stage) + " " + Safe(result) + " " + count +
                (error == null ? "" : " code=" + error.Code + " reply=" + error.Progress +
                 " elapsed_ms=" + error.Elapsed + " stage_ms=" + error.StageElapsed + " attempt=" + error.Attempt + " deadline=" + Safe(error.Deadline));
        }

        internal void RouteEvent(RouteConfig config, string source, string stage, string result, int count, RouteException error = null)
        {
            if (error != null) ShareEvent(config.Id, Phase(stage), error.Fault.ToString(), error.Code, 0);
            else if (stage == "exit_compare")
            {
                ExitState state;
                if (Enum.TryParse(result, out state) && Enum.IsDefined(typeof(ExitState), state))
                    ShareEvent(config.Id, "exit", state.ToString(), 0, Math.Max(0, Math.Min(2, count)));
            }
            else if (stage == "route_selected") ShareEvent(config.Id, "route", "selected", 0, 0);
            string line = RouteLine(config, source, stage, result, count, error);
            bool repeat = error == null && ((stage == "front_owner" && result.StartsWith("verified/", StringComparison.Ordinal)) ||
                stage == "front_peer" || stage == "line_retry" || result == "sample" || (stage == "exit_compare" && result == "Match"));
            AddEntry(line.Substring(line.IndexOf(' ') + 1), line, repeat);
        }

        void AddEntry(string key, string line, bool repeat)
        {
            lock (sync)
            {
                if (closed) return;
                Rotate(false);
                if (repeat)
                {
                    Aggregate report;
                    if (!stats.TryGetValue(key, out report))
                    {
                        if (stats.Count >= 128) Rotate(true);
                        stats[key] = report = new Aggregate { First = clock.Utc };
                        Remember(recent, line, 250);
                    }
                    else Merged++;
                    report.Count++;
                    report.Last = clock.Utc;
                }
                else
                {
                    Remember(recent, line, 250);
                    Enqueue(ordinary, line, 512);
                }
                Schedule();
            }
        }

        void Rotate(bool flush)
        {
            long now = clock.Now / 300000;
            if (now == bucket && !flush) return;
            foreach (var item in stats)
                Enqueue(ordinary, Stamp(item.Value.First) + " " + item.Key + " n=" + item.Value.Count +
                    " until=" + item.Value.Last.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 512);
            stats.Clear();
            bucket = now;
        }

        void Enqueue(Queue<string> items, string line, int max)
        {
            if (root == null) return;
            if (items.Count >= max) { items.Dequeue(); Dropped++; }
            items.Enqueue(line);
        }

        static void Remember(Queue<string> items, string text, int max)
        { items.Enqueue(text); if (items.Count > max) items.Dequeue(); }

        internal void Critical(string session, GateEvent entry)
        {
            var state = entry.Status;
            ShareEvent(session, "relay", state.Mode.ToString(), state.Fault == null ? 0 : state.Fault.Code,
                state.Result == null ? 0 : state.Result.Count, state.Streak);
            string line = Stamp(entry.Time) + " " + Id(session) + " " + Safe(entry.Kind) + " " + Id(state.Incident) +
                " reason=" + Safe(state.Cause) + " detail=" + Safe(state.Detail) + " escalation=" + Safe(state.Escalation) +
                " since=" + Stamp(state.Since) + " last_at=" + Stamp(state.Last) + " age_ms=" + state.Age +
                " denied=" + state.Denials + " duration_ms=" + entry.Duration + " rounds=" + state.Streak +
                " samples=" + (state.Result == null ? 0 : state.Result.Count) +
                (state.Fault == null ? "" : " fault=" + state.Fault.Fault + " code=" + state.Fault.Code);
            lock (sync)
            {
                if (closed) return;
                Remember(history, line, 20);
                Enqueue(critical, line, 128);
                Schedule();
            }
        }

        void Schedule()
        {
            if (inline || root == null || running || (critical.Count == 0 && ordinary.Count == 0)) return;
            running = true;
            var worker = Task.Run((Action)FlushQueue);
            GC.KeepAlive(worker);
        }

        internal void FlushQueue()
        {
            lock (disk)
            {
                while (true)
                {
                    string line; bool key;
                    lock (sync)
                    {
                        key = critical.Count != 0;
                        if (!key && ordinary.Count == 0) { running = false; return; }
                        line = key ? critical.Dequeue() : ordinary.Dequeue();
                    }
                    try
                    {
                        if (ring == null) Initialize();
                        if (key) ring.Write(line);
                        else Append(line);
                        Unavailable = false;
                    }
                    catch (Exception)
                    {
                        Unavailable = true;
                        date = null;
                    }
                }
            }
        }

        void Append(string line)
        {
            string current = clock.Utc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string path = Path.Combine(root, "log-" + current + ".txt");
            if (date != current)
            {
                total = new DirectoryInfo(root).GetFiles("log-????-??-??.txt").Sum(f => f.Length) + ring.Reserved;
                dayBytes = File.Exists(path) ? new FileInfo(path).Length : 0;
                date = current;
            }
            int size = Encoding.UTF8.GetByteCount(line + "\r\n");
            Limited = dayBytes + size > Daily || total + size > Total;
            if (Limited) return;
            File.AppendAllText(path, line + "\r\n", new UTF8Encoding(false));
            dayBytes += size;
            total += size;
        }

        internal string LocalCause(string session, DateTime at)
        {
            lock (sync)
            {
                var hit = history.Reverse().Select(line => line.Split(' ')).Where(fields => fields.Length >= 9).GroupBy(fields => fields[3]).Select(group => group.First()).FirstOrDefault(fields =>
                {
                    DateTime begin, end;
                    if (fields.Length < 9 || fields[1] != Id(session) || fields[3] == "-" ||
                        !DateTime.TryParse(fields[7].Substring("since=".Length), out begin) ||
                        !DateTime.TryParse(fields[0], out end)) return false;
                    DateTime point = at.ToLocalTime();
                    bool active = fields[2] == "paused" || fields[2] == "recovering" || fields[2] == "locked" || fields[2] == "power_resume" || fields[2] == "checkpoint";
                    return point >= begin.ToLocalTime().AddSeconds(-1) && (active || point <= end.ToLocalTime().AddSeconds(1)) &&
                        (active || fields[2] == "recovered" || fields[2] == "stopped");
                });
                if (hit == null) return null;
                string reason = hit[4].Substring("reason=".Length);
                if (reason == "power_resume") return "系统唤醒";
                if (reason == "evidence_expired") return "出口证据过期";
                return reason == "-" ? null : reason;
            }
        }

        static string HumanEvent(string line)
        {
            string[] fields = line.Split(' ');
            if (fields.Length < 13) return line;
            var timestamp = DateTime.Parse(fields[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime();
            string caption;
            switch (fields[2])
            {
                case "started": caption = "会话开始"; break;
                case "paused": caption = "暂停新连接"; break;
                case "recovering": caption = "恢复核验"; break;
                case "recovered": caption = "恢复转发"; break;
                case "locked": caption = "安全锁定"; break;
                case "stopped": caption = "停止转发"; break;
                case "checkpoint": caption = "暂停摘要"; break;
                default: caption = fields[2]; break;
            }
            return timestamp.ToString("MM-dd HH:mm:ss") + " " + caption + (fields[3] == "-" ? "" : " · " + fields[3]) +
                Environment.NewLine + String.Join("  ", fields.Skip(4).Where(f => !f.EndsWith("=-", StringComparison.Ordinal)));
        }

        internal string Snapshot()
        {
            lock (sync) return activeSession == null ? "无当前会话。" : String.Join(Environment.NewLine, sessionEvents);
        }

        internal string LocalSnapshot()
        {
            lock (sync)
            {
                return "关键事件" + Environment.NewLine + String.Join(Environment.NewLine, history.Select(HumanEvent)) +
                    Environment.NewLine + "近期诊断" + Environment.NewLine + String.Join(Environment.NewLine, recent.ToArray());
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (closed) return;
                Rotate(true);
                closed = true;
                Schedule();
            }
            if (inline) FlushQueue();
            else if (root != null) Task.Run((Action)FlushQueue).Wait(600);
        }
    }
}
