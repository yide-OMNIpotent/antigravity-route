using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;

namespace AntigravityRoute
{
    sealed class TcpRow
    {
        internal IPAddress Local, Remote;
        internal int LocalPort, RemotePort, Pid, State;
    }

    static class TcpTable
    {
        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr buffer, ref int size, bool sort, int family, int table, uint reserved);

        internal static IEnumerable<TcpRow> Rows(bool ipv6 = true)
        {
            var rows = Read(2, 24);
            if (ipv6) rows.AddRange(Read(23, 56));
            return rows;
        }

        static List<TcpRow> Read(int family, int width)
        {
            int size = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 5, 0);
                if (result != 122 || size < 4 || size > 32 * 1024 * 1024) throw new RouteException(Fault.Owner, "tcp_table", (int)result);
                IntPtr memory = Marshal.AllocHGlobal(size);
                try
                {
                    result = GetExtendedTcpTable(memory, ref size, false, family, 5, 0);
                    if (result == 122) continue;
                    if (result != 0) throw new RouteException(Fault.Owner, "tcp_table", (int)result);
                    int count = Marshal.ReadInt32(memory);
                    if (count < 0 || count > (size - 4) / width) throw new RouteException(Fault.Owner, "tcp_table_layout");
                    var list = new List<TcpRow>(count);
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(memory, 4 + i * width);
                        list.Add(family == 2
                            ? Row(row, 4, 8, 12, 16, 0, 20, 4)
                            : Row(row, 0, 20, 24, 44, 48, 52, 16));
                    }
                    return list;
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
            throw new RouteException(Fault.Owner, "tcp_table_busy");
        }

        static TcpRow Row(IntPtr p, int local, int lp, int remote, int rp, int state, int pid, int size)
        {
            return new TcpRow { Local = Address(p, local, size), Remote = Address(p, remote, size),
                LocalPort = Port(p, lp), RemotePort = Port(p, rp), Pid = Marshal.ReadInt32(p, pid), State = Marshal.ReadInt32(p, state) };
        }

        static int Port(IntPtr p, int offset) { return Marshal.ReadByte(p, offset) * 256 + Marshal.ReadByte(p, offset + 1); }

        static IPAddress Address(IntPtr p, int offset, int size)
        {
            byte[] bytes = new byte[size];
            Marshal.Copy(IntPtr.Add(p, offset), bytes, 0, size);
            return new IPAddress(bytes);
        }

        internal static int Owner(IPEndPoint local, IPEndPoint remote)
        {
            return Rows(false).Where(r => r.Pid > 0 && r.LocalPort == local.Port && r.RemotePort == remote.Port &&
                r.Local.Equals(local.Address) && r.Remote.Equals(remote.Address)).Select(r => r.Pid).Distinct().SingleOrDefault();
        }
    }

    sealed class ProcInfo
    {
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr process, int cls, [Out] IntPtr[] info, int length, out int written);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int size);

        internal static string Image(int pid)
        { string stage; int code; return TryGetImage(pid, out stage, out code); }

        internal static string TryGetImage(int pid, out string stage, out int code)
        {
            code = 0;
            stage = "open_process";
            IntPtr handle = OpenProcess(0x1000, false, pid);
            if (handle == IntPtr.Zero) { code = Marshal.GetLastWin32Error(); return null; }
            try
            {
                stage = "query_image";
                int size = 32768;
                var name = new System.Text.StringBuilder(size);
                if (QueryFullProcessImageName(handle, 0, name, ref size)) return name.ToString();
                code = Marshal.GetLastWin32Error();
                return null;
            }
            finally { CloseHandle(handle); }
        }

        internal static readonly string CurrentUser = CurrentSid();
        static string CurrentSid() { using (var identity = WindowsIdentity.GetCurrent()) return identity.User.Value; }
        internal static string User(Process process)
        {
            IntPtr token;
            if (!OpenProcessToken(process.Handle, 8, out token)) return null;
            try { using (var identity = new WindowsIdentity(token)) return identity.User.Value; }
            finally { CloseHandle(token); }
        }

        internal readonly int Pid, Parent, Role;
        internal readonly long Born;
        internal ProcInfo(int pid, int parent, long born, int role)
        { Pid = pid; Parent = parent; Born = born; Role = role; }

        internal ProcInfo(Process process, int role)
        {
            Pid = process.Id;
            Born = process.StartTime.ToUniversalTime().Ticks;
            Role = role;
            var info = new IntPtr[6];
            int written;
            if (NtQueryInformationProcess(process.Handle, 0, info, IntPtr.Size * info.Length, out written) == 0)
                Parent = info[5].ToInt32();
        }
    }

    static class Signature
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FileData
        {
            internal int Size;
            [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
            internal IntPtr File, Subject;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct TrustData
        {
            internal int Size;
            internal IntPtr Policy, Sip;
            internal uint UI, Revocation, Choice;
            internal IntPtr File;
            internal uint StateAction;
            internal IntPtr State, Url;
            internal uint Flags, UIContext;
            internal IntPtr SignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true)]
        static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

        internal static bool Google(string path)
        {
            var file = new FileData { Size = Marshal.SizeOf(typeof(FileData)), Path = path };
            IntPtr memory = Marshal.AllocHGlobal(file.Size);
            try
            {
                Marshal.StructureToPtr(file, memory, false);
                var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
                var data = new TrustData { Size = Marshal.SizeOf(typeof(TrustData)), UI = 2, Choice = 1,
                    File = memory, Flags = 0x1010 };
                if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) return false;
                using (var embedded = X509Certificate.CreateFromSignedFile(path))
                using (var cert = new X509Certificate2(embedded))
                    return cert.GetNameInfo(X509NameType.SimpleName, false) == "Google LLC";
            }
            catch (Exception) { return false; }
            finally { Marshal.DestroyStructure(memory, typeof(FileData)); Marshal.FreeHGlobal(memory); }
        }
    }

    sealed class AppSession : IDisposable
    {
        internal static readonly string Install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "antigravity");
        internal static readonly string[] Names = { "Antigravity", "language_server", "agy-desktop-helper", "agy-desktop-rtc" };
        internal static readonly string[] Display = { "桌面", "Go 后台", "辅助进程", "RTC" };
        readonly string[] paths = Names.Select((name, i) => Path.Combine(Install, i == 0 ? "" : @"resources\bin", name + ".exe")).ToArray();
        readonly string[] fingerprint = new string[Names.Length];
        readonly int[] counts = new int[Names.Length];
        readonly Dictionary<int, ProcInfo> members = new Dictionary<int, ProcInfo>();
        readonly object sync = new object();
        Process root;
        static readonly string SystemCommand = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        ProcInfo rootIdentity;
        int session;
        bool disposed;
        internal string Version { get; private set; }
        internal int RootId { get { return root == null ? 0 : root.Id; } }

        internal void Verify()
        {
            for (int i = 0; i < paths.Length; i++)
            {
                if (!File.Exists(paths[i]) && i > 1) continue;
                fingerprint[i] = Stamp(paths[i]);
                if (fingerprint[i] == null || !Signature.Google(paths[i]) || fingerprint[i] != Stamp(paths[i]))
                    throw new RouteException(Fault.Signature, "google_component", i);
            }
            Version = FileVersionInfo.GetVersionInfo(paths[0]).FileVersion;
        }

        internal static ProcessStartInfo BuildLaunchInfo(string executable, string install, string loopbackProxy, bool electron)
        {
            return new ProcessStartInfo(executable) { WorkingDirectory = install, UseShellExecute = false,
                CreateNoWindow = true, Arguments = electron ?
                    "--proxy-server=" + loopbackProxy + " --proxy-bypass-list=localhost;127.0.0.1;[::1]" : "" };
        }

        internal void Launch(int port, bool electron, Action beforeStart)
        {
            lock (sync)
            {
                if (disposed) throw new OperationCanceledException();
                Updated();
                CheckExisting();
                string proxy = "http://127.0.0.1:" + port;
                var start = BuildLaunchInfo(paths[0], Install, proxy, electron);
                foreach (string key in start.EnvironmentVariables.Keys.Cast<string>().ToArray())
                    if (new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" }.Contains(key, StringComparer.OrdinalIgnoreCase))
                        start.EnvironmentVariables.Remove(key);
                start.EnvironmentVariables["HTTP_PROXY"] = proxy;
                start.EnvironmentVariables["HTTPS_PROXY"] = proxy;
                start.EnvironmentVariables["NO_PROXY"] = "localhost,127.0.0.1,::1";
                // The executable is GUI-subsystem and inherits no output pipe from this WinExe.
                beforeStart();
                root = Process.Start(start);
                rootIdentity = new ProcInfo(root, 0);
                session = root.SessionId;
                members[rootIdentity.Pid] = rootIdentity;
            }
        }

        internal void CheckExisting()
        {
        for (int role = 0; role < Names.Length; role++)
        {
            foreach (var process in Process.GetProcessesByName(Names[role]))
            using (process)
            {
                try
                {
                    string path = process.MainModule.FileName;
                    if (String.Equals(path, paths[role], StringComparison.OrdinalIgnoreCase))
                        throw new RouteException(Fault.AppActive, "existing_app", role);
                }
                catch (System.ComponentModel.Win32Exception)
                { if (role == 0) throw new RouteException(Fault.Owner, "check_existing"); }
                catch (InvalidOperationException) { }
            }
        }
        }

        internal void Updated()
        {
            for (int i = 0; i < paths.Length; i++)
                if (Stamp(paths[i]) != fingerprint[i]) throw new RouteException(Fault.Update, "component_changed", i);
        }

        static string Stamp(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length + "/" + info.LastWriteTimeUtc.Ticks + "/" + info.CreationTimeUtc.Ticks : null;
        }

        internal ProcInfo Resolve(int pid, bool relayed)
        {
            lock (sync)
            {
                if (disposed || root == null || root.HasExited) return null;
                var owner = ResolveLineage(pid, rootIdentity, members, Examine);
                if (owner == null) return null;
                if (relayed) Updated();
                members[pid] = owner;
                return owner;
            }
        }

        internal WebRole ObserveOwner(int pid, CancellationToken token)
        {
            ProcInfo rootSnapshot;
            int sessionSnapshot;
            Dictionary<int, ProcInfo> known;
            if (!Monitor.TryEnter(sync)) return WebRole.NotChecked;
            try
            {
                if (token.IsCancellationRequested || disposed || root == null || root.HasExited || members.Count > 256)
                    return WebRole.NotChecked;
                rootSnapshot = rootIdentity;
                sessionSnapshot = session;
                known = new Dictionary<int, ProcInfo>(members);
            }
            finally { Monitor.Exit(sync); }

            using (var process = Process.GetProcessById(pid))
            {
                // Hold the client process open across observation. A stale PID alone
                // cannot produce a verified identity; the relay also rechecks its live socket.
                long born = process.StartTime.ToUniversalTime().Ticks;
                string image = ProcInfo.Image(pid);
                if (image == null || process.HasExited || token.IsCancellationRequested) return WebRole.Unknown;
                int role = Array.FindIndex(paths, p => String.Equals(p, image, StringComparison.OrdinalIgnoreCase));
                if (role < 0) return WebRole.Untrusted;
                int edges = 0;
                var owner = ResolveLineage(pid, rootSnapshot, known, ancestor =>
                    token.IsCancellationRequested || ++edges > 12 ? null : Inspect(ancestor, sessionSnapshot, rootSnapshot.Born));
                if (owner == null || owner.Born != born || process.HasExited || token.IsCancellationRequested)
                    return WebRole.Unknown;
                Updated();
                if (token.IsCancellationRequested || process.HasExited) return WebRole.Unknown;
                return (WebRole)((int)WebRole.Desktop + owner.Role);
            }
        }

        internal static ProcInfo ResolveLineage(int pid, ProcInfo root, IDictionary<int, ProcInfo> known, Func<int, ProcInfo> inspect)
        {
            ProcInfo first = inspect(pid);
            if (first == null || first.Pid != pid || first.Role < 0 || first.Born < root.Born) return null;
            var seen = new HashSet<int>();
            for (ProcInfo current = first; current != null && seen.Add(current.Pid);)
            {
                ProcInfo registered;
                if (SameIdentity(current, root) || (current.Role >= 0 && known.TryGetValue(current.Pid, out registered) &&
                    SameIdentity(current, registered))) return first;
                var parent = inspect(current.Parent);
                if (parent == null || parent.Pid != current.Parent || parent.Born > current.Born || parent.Born < root.Born)
                    return null;
                current = parent;
            }
            return null;
        }

        static bool SameIdentity(ProcInfo a, ProcInfo b)
        { return a.Pid == b.Pid && a.Born == b.Born && a.Role == b.Role; }

        ProcInfo Examine(int pid)
        { return Inspect(pid, session, rootIdentity.Born); }

        ProcInfo Inspect(int pid, int sessionId, long rootBorn)
        {
            if (pid <= 0) return null;
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    string path = ProcInfo.Image(pid);
                    int role = Array.FindIndex(paths, p => String.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                    if (role < 0 && !String.Equals(path, SystemCommand, StringComparison.OrdinalIgnoreCase)) return null;
                    if (role >= 0 && (fingerprint[role] == null || Stamp(path) != fingerprint[role])) return null;
                    if (process.SessionId != sessionId || ProcInfo.User(process) != ProcInfo.CurrentUser) return null;
                    // System32 cmd.exe can prove a parent edge. A negative role can never own a relay connection.
                    var info = new ProcInfo(process, role);
                    return info.Born >= rootBorn ? info : null;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (ArgumentException) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal void CountRelay(int role)
        {
            lock (sync) counts[role]++;
        }

        // Applies the bypass rules to one role from a fixed snapshot, and returns its count of local client connections.
        // Strangers run the official program but have no lineage to this session, such as a script the client started
        // through PowerShell. The relay refuses them, so on their own they are no reason to cut every connection.
        // Their traffic is held to the same rules, and one that leaves the route still locks it.
        internal static int CheckTraffic(int role, TcpRow[] all, HashSet<int> verified, HashSet<int>[] strangers,
            Func<int, bool> resolves, int proxyPort, int frontPort)
        {
            var listening = all.Where(r => r.State == 2 && r.Pid != 0).ToLookup(r => r.LocalPort);
            int ipc = 0;
            foreach (TcpRow row in all.Where(r => (verified.Contains(r.Pid) || strangers[role].Contains(r.Pid)) && r.State >= 3 && r.State <= 8 &&
                r.RemotePort != 0 && !listening[r.LocalPort].Any(l => l.Pid == r.Pid)))
            {
                if (!AddressRules.Loopback(row.Remote)) throw new RouteException(Fault.Bypass, "external_tcp", role) { Evidence = "role" + role + "/tcp" + row.State + "/external" };
                if (row.RemotePort == proxyPort) continue;
                var remoteOwners = listening[row.RemotePort].Where(l => l.Local.Equals(row.Remote) ||
                    l.Local.Equals(IPAddress.Any) || l.Local.Equals(IPAddress.IPv6Any)).ToArray();
                if (remoteOwners.Any(l => resolves(l.Pid) || strangers.Any(s => s.Contains(l.Pid)))) ipc++;
                else if (remoteOwners.Length > 0) throw new RouteException(Fault.Bypass, "other_loopback_listener", role) { Evidence = "role" + role + "/tcp" + row.State + (row.RemotePort == frontPort && frontPort != 0 ? "/configured_front" : "/other_listener") };
            }
            return ipc;
        }

        // A process that cannot be read is reported after every other one has been checked, so it cannot hide a bypass.
        internal static bool IsStranger(Func<string> image, Func<long> started, Func<bool> exited, string official, long rootBorn,
            ref Exception unreadable)
        {
            try { return String.Equals(image(), official, StringComparison.OrdinalIgnoreCase) && started() >= rootBorn; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception e)
            {
                try { if (exited()) return false; }
                catch (System.ComponentModel.Win32Exception) { }
                unreadable = e;
                return false;
            }
        }

        internal int BackendPid { get; private set; }
        internal long BackendBorn { get; private set; }

        internal string Observe(int proxyPort, int frontPort)
        {
            lock (sync)
            {
                if (disposed || root == null) return "";
                if (root.HasExited) throw new RouteException(Fault.Update, "app_exited");
                Updated();
                var all = TcpTable.Rows().ToArray();
                Exception unreadable = null;
                var verified = new List<ProcInfo>[Names.Length];
                var strangers = new HashSet<int>[Names.Length];
                for (int role = 0; role < Names.Length; role++)
                {
                    verified[role] = new List<ProcInfo>();
                    strangers[role] = new HashSet<int>();
                    foreach (var process in Process.GetProcessesByName(Names[role]))
                    using (process)
                    {
                        var identity = Resolve(process.Id, false);
                        if (identity != null) verified[role].Add(identity);
                        else
                        {
                            if (IsStranger(() => process.MainModule.FileName, () => process.StartTime.ToUniversalTime().Ticks,
                                () => process.HasExited, paths[role], rootIdentity.Born, ref unreadable)) strangers[role].Add(process.Id);
                        }
                    }
                }

                var lines = new List<string>();
                for (int role = 0; role < Names.Length; role++)
                {
                    var processes = verified[role];
                    if (role == 1 && processes.Count > 0)
                    {
                        var backend = processes.OrderByDescending(p => p.Born).First();
                        BackendPid = backend.Pid;
                        BackendBorn = backend.Born;
                    }
                    int ipc = CheckTraffic(role, all, new HashSet<int>(processes.Select(p => p.Pid)), strangers,
                        pid => Resolve(pid, false) != null, proxyPort, frontPort);
                    string ids = processes.Count == 0 ? "未观测到进程" : "已核验 " + processes.Count + " 个进程";
                    if (strangers[role].Count > 0) ids += "，另有 " + strangers[role].Count + " 个来源未核验，不予转发";
                    lines.Add(Display[role] + " " + ids + "  |  转发 " + counts[role] + "  |  IPC " + ipc);
                }
                if (unreadable != null) throw unreadable;
                return String.Join(Environment.NewLine, lines);
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                disposed = true;
                if (root != null) { root.Dispose(); root = null; }
            }
        }
    }
}
