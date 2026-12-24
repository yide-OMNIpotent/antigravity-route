using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AntigravityRoute
{
    enum ConnectionMode { Automatic, Direct, FixedFront }

    sealed class SavedRoute
    {
        internal readonly RouteConfig Config;
        internal readonly ConnectionMode Mode;

        internal SavedRoute(RouteConfig config, ConnectionMode mode)
        {
            if (!Enum.IsDefined(typeof(ConnectionMode), mode) || config.Kind == ProxyKind.Current ||
                config.Expected == null || (mode == ConnectionMode.FixedFront && config.Front <= 1))
                throw new RouteException(Fault.Storage, "profile");
            Config = config;
            Mode = mode;
        }
    }

    abstract class ProfileStore
    {
        internal SavedRoute Load()
        {
            var data = ReadBytes();
            return data == null ? null : Decode(data);
        }

        internal void Save(SavedRoute route, Action beforeCommit = null) { WriteBytes(Build(route), beforeCommit); }
        internal void Forget() { WriteBytes(Build(null), null); }

        protected abstract byte[] ReadBytes();
        protected abstract void WriteBytes(byte[] data, Action beforeCommit);

        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Antigravity Route RC current-user profile v1");

        internal static SavedRoute Decode(byte[] encoded)
        {
            if (encoded.Length > 16384) throw new RouteException(Fault.Storage, "profile");
            byte[] plain = ProtectedData.Unprotect(encoded, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(plain), Encoding.UTF8))
                {
                    int mode = reader.ReadInt32();
                    if (mode == -1 && plain.Length == sizeof(int)) return null;
                    var kind = (ProxyKind)reader.ReadInt32();
                    if (!Enum.IsDefined(typeof(ProxyKind), kind)) throw new RouteException(Fault.Storage, "profile");
                    string host = reader.ReadString();
                    int port = reader.ReadInt32(), front = reader.ReadInt32();
                    string ip = reader.ReadString();
                    var config = new RouteConfig(kind, host, port, reader.ReadString(), reader.ReadString(), front, ip);
                    if (reader.BaseStream.Position != plain.Length || (mode != (int)ConnectionMode.FixedFront && front != 0))
                        throw new RouteException(Fault.Storage, "profile");
                    return new SavedRoute(config, (ConnectionMode)mode);
                }
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        internal static byte[] Build(SavedRoute saved)
        {
            using (var bytes = new MemoryStream())
            using (var writer = new BinaryWriter(bytes, Encoding.UTF8))
            {
                writer.Write(saved == null ? -1 : (int)saved.Mode);
                if (saved != null)
                {
                    var config = saved.Config;
                    writer.Write((int)config.Kind);
                    writer.Write(config.Host);
                    writer.Write(config.Port);
                    writer.Write(saved.Mode == ConnectionMode.FixedFront ? config.Front : 0);
                    writer.Write(config.Expected.ToString());
                    writer.Write(config.User);
                    writer.Write(config.Password);
                }
                writer.Flush();
                try { return ProtectedData.Protect(bytes.ToArray(), Entropy, DataProtectionScope.CurrentUser); }
                finally { Array.Clear(bytes.GetBuffer(), 0, (int)bytes.Length); }
            }
        }
    }

    sealed class DiskProfile : ProfileStore
    {
        internal static readonly string DirectoryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntigravityRoute-Browser");
        static readonly string Pathname = Path.Combine(DirectoryPath, "route.dat");

        protected override byte[] ReadBytes()
        {
            try
            {
                using (var file = new FileStream(Pathname, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(file))
                {
                    if (file.Length > 16384) throw new RouteException(Fault.Storage, "profile");
                    return reader.ReadBytes((int)file.Length);
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        protected override void WriteBytes(byte[] encoded, Action beforeCommit)
        {
            if (beforeCommit != null) beforeCommit();
            Directory.CreateDirectory(DirectoryPath);
            string temp = Path.Combine(DirectoryPath, "route-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encoded, 0, encoded.Length);
                file.Flush(true);
            }
            bool existing = File.Exists(Pathname);
            if (beforeCommit != null) beforeCommit();
            if (existing) File.Replace(temp, Pathname, null);
            else File.Move(temp, Pathname);
        }
    }

    sealed class ServiceLog
    {
        [StructLayout(LayoutKind.Sequential)]
        struct FileInfoNative
        {
            internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
                Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);

        internal static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Antigravity", "logs", "language_server.log");
        static readonly Regex Glog = new Regex(@"(?:^|\s)[IWEF](?<date>\d{4}) (?<time>\d{2}:\d{2}:\d{2})(?:\.\d+)?", RegexOptions.CultureInvariant);
        static readonly Regex Iso = new Regex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})?", RegexOptions.CultureInvariant);
        static readonly Regex Attempt = new Regex(@"\battempt(?:_id)?\s*[:=]\s*[""']?([A-Za-z0-9_-]{1,80})", RegexOptions.IgnoreCase);
        readonly Dictionary<string, string> entries = new Dictionary<string, string>();
        readonly Queue<string> history = new Queue<string>();
        readonly Dictionary<string, DateTime> stageTime = new Dictionary<string, DateTime>();
        readonly MemoryStream partial = new MemoryStream();
        readonly string file;
        string fileKey, attempt;
        long offset;
        bool skipLine, loginSuccess, valid;
        internal DateTime Start { get; private set; }
        internal string Status { get; private set; }
        internal string ModelCorrelation { get; private set; }
        internal Func<DateTime, string> PauseCause;

        readonly RouteClock clock;
        internal ServiceLog(string file, RouteClock clock = null)
        {
            this.file = file;
            // Align the start to the time resolution of the logs.
            this.clock = clock ?? RouteClock.Live;
            var now = this.clock.Utc.ToLocalTime();
            Start = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
            Read(true);
        }

        internal void BackendChanged(long born)
        {
            var next = new DateTime(born, DateTimeKind.Utc).ToLocalTime();
            if (next <= Start) return;
            Start = next.AddTicks(-(next.Ticks % TimeSpan.TicksPerSecond));
            entries.Clear();
            stageTime.Clear();
            attempt = null;
            loginSuccess = valid = false;
            ModelCorrelation = null;
        }

        internal string Read(bool baseline = false)
        {
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    FileInfoNative info;
                    if (!GetFileInformationByHandle(stream.SafeFileHandle, out info))
                        return Status = "无法识别日志文件";
                    string key = info.Volume + "/" + info.IndexHigh + "/" + info.IndexLow;
                    if (baseline) { fileKey = key; offset = stream.Length; return ""; }
                    if (key != fileKey || offset > stream.Length)
                    {
                        fileKey = key;
                        offset = 0;
                        partial.SetLength(0);
                        skipLine = false;
                    }
                    stream.Seek(offset, SeekOrigin.Begin);
                    byte[] buffer = new byte[8192];
                    int remaining = 256 * 1024, n;
                    while (remaining > 0 && (n = stream.Read(buffer, 0, Math.Min(buffer.Length, remaining))) > 0)
                    {
                        offset += n;
                        remaining -= n;
                        for (int i = 0; i < n; i++)
                        {
                            if (buffer[i] == 10)
                            {
                                if (!skipLine) Parse(Encoding.UTF8.GetString(partial.GetBuffer(), 0, (int)partial.Length), clock.Utc.ToLocalTime());
                                partial.SetLength(0);
                                skipLine = false;
                            }
                            else if (partial.Length >= 32768) skipLine = true;
                            else if (!skipLine) partial.WriteByte(buffer[i]);
                        }
                    }
                }
                return Status = "";
            }
            catch (FileNotFoundException) { return Status = "未找到后台日志"; }
            catch (DirectoryNotFoundException) { return Status = "未找到后台日志"; }
            catch (IOException) { return Status = "日志暂不可读"; }
            catch (UnauthorizedAccessException) { return Status = "无法读取后台日志权限"; }
        }

        internal void Parse(string line, DateTime now)
        {
            DateTime time;
            if (!Timestamp(line, now, out time) || time < Start || time > now.AddMinutes(1)) return;
            string text = line.ToLowerInvariant();
            bool enterprise = text.Contains("enterprise") || text.Contains("businessaicode.googleapis.com");
            bool failed = text.Contains(" eof") || text.Contains("failed") || text.Contains("error=") ||
                text.Contains("outcome=failure") || text.Contains("outcome=error") || text.Contains("valid=false");
            var match = Attempt.Match(line);
            if (text.Contains("callback_received") && (!match.Success || attempt != match.Groups[1].Value))
            {
                attempt = match.Success ? match.Groups[1].Value : null;
                loginSuccess = valid = false;
                entries.Remove("登录");
            }
            if (match.Success && attempt == null)
            {
                if (attempt != match.Groups[1].Value) { loginSuccess = false; valid = false; }
                attempt = match.Groups[1].Value;
            }
            bool same = !match.Success || attempt == match.Groups[1].Value;

            Record(text.Contains("callback_received"), "浏览器回调", failed ? "失败" : "已收到", time);
            Record(text.Contains("code_exchanged"), "授权码交换", failed ? "失败" : "已交换", time);
            Record(text.Contains("scope_unified_token"), "令牌阶段", failed ? "失败" : "已观测", time);
            Record(text.Contains("loadcodeassist"), enterprise ? "企业套餐支路" : "套餐加载",
                failed ? "失败" : "已观测", time);
            Record(text.Contains("validated"), "桌面校验", failed ? "失败" : "已观测", time);
            if (same && !enterprise)
            {
                if (text.Contains("outcome=success") && !failed) loginSuccess = true;
                if (text.Contains("valid=true") && !failed) valid = true;
                if (text.Contains("valid=false") || text.Contains("outcome=failure") || text.Contains("outcome=error")) { loginSuccess = false; valid = false; }
                Record(text.Contains("valid=true") || text.Contains("valid=false") || text.Contains("outcome="),
                    "登录", text.Contains("valid=false") && text.Contains("transient") ? "会话校验暂时失败" : valid && loginSuccess ? "本轮有效" : valid ? "已有会话有效，重新登录未验" : "尚无有效证据", time);
            }
            Record(text.Contains("fetchavailablemodels"), "模型目录", failed || text.Contains("403") ? "失败" :
                text.Contains("success") ? "已加载" : "请求已观测", time);
            bool model = text.Contains("generatecontent") || text.Contains("streamgenerate") ||
                text.Contains("model generation") || text.Contains("model request");
            bool localPause = text.Contains("antigravity route paused");
            bool remote503 = !localPause && Regex.IsMatch(text, @"\b(?:http[ :]+503|503 service unavailable|code[ :=]+503)\b");
            if (localPause)
            {
                string cause = PauseCause == null ? null : PauseCause(time);
                Record(true, "本机转发", "本机 Route 暂停，当前请求未完成 · " + (cause ?? "原因未记录"), time);
                if (model) ModelCorrelation = time.ToString("HH:mm:ss") + " 本机 Route 暂停";
                return;
            }
            if (remote503)
            {
                Record(true, model ? "模型请求" : "服务请求（阶段未识别）", "HTTP 503，来源未核实", time);
                if (model) ModelCorrelation = time.ToString("HH:mm:ss") + " HTTP 503";
                return;
            }
            bool rejected = text.Contains("failed_precondition") || text.Contains("detected location") ||
                text.Contains("http 403") || text.Contains("http 400");
            if (rejected)
            {
                string error = text.Contains("failed_precondition") ? "FAILED_PRECONDITION" :
                    text.Contains("detected location") ? "地区资格拒绝" : text.Contains("http 403") ? "HTTP 403" : "HTTP 400";
                Record(true, model ? "模型请求" : text.Contains("detected location") ? "配置服务" : "服务请求（阶段未识别）", error, time);
            }
            if (model)
            {
                ModelCorrelation = time.ToString("HH:mm:ss") + (rejected || failed ? " 失败" : " 已观测");
                if (!rejected) Record(true, "模型请求", failed ? "失败" : "已观测", time);
            }
        }

        static bool Timestamp(string line, DateTime now, out DateTime time)
        {
            var m = Glog.Match(line);
            if (m.Success)
            {
                if (DateTime.TryParseExact(now.Year + m.Groups["date"].Value + " " + m.Groups["time"].Value,
                    "yyyyMMdd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
                {
                    if (time > now.AddMonths(6)) time = time.AddYears(-1);
                    return true;
                }
            }
            m = Iso.Match(line);
            return DateTime.TryParse(m.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out time);
        }

        void Record(bool present, string stage, string state, DateTime time)
        {
            DateTime old;
            if (!present || stageTime.TryGetValue(stage, out old) && old > time) return;
            stageTime[stage] = time;
            string value = stage + "  " + state + "  " + time.ToString("HH:mm:ss");
            string existing;
            if (entries.TryGetValue(stage, out existing) && existing == value) return;
            entries[stage] = value;
            string safeState = state.StartsWith("本机 Route 暂停", StringComparison.Ordinal) ? "本机 Route 暂停" : state;
            int code = safeState.Contains("503") ? 503 : safeState == "HTTP 403" ? 403 : safeState == "HTTP 400" ? 400 : 0;
            history.Enqueue("+" + Math.Max(0, (long)(time - Start).TotalSeconds) + "s 阶段=" + stage + " 分类=" + safeState + " 错误码=" + code);
            if (history.Count > 100) history.Dequeue();
        }

        internal string Summary()
        {
            return entries.Count == 0 ? (String.IsNullOrEmpty(Status) ? "尚无本轮官方日志证据" : Status) :
                String.Join(Environment.NewLine, entries.Values.ToArray());
        }

        internal string Snapshot() { return String.Join(Environment.NewLine, history.ToArray()); }
    }
}
