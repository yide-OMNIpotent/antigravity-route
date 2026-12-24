using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AntigravityRoute
{
    enum FrontVerdict { Verified, Indeterminate, Rejected }

    sealed class FrontProof
    {
        internal int Pid, Parent, Session, ServicePid, ImageError;
        internal long Born, ServiceBorn;
        internal string Name, ImageStage, Source;
        internal bool ImageKnown, UserImageMatches, ServiceRunning, ServiceTopology, ServiceImageMatches, KernelImageMatches;
    }

    sealed class FrontSnapshot
    {
        internal readonly int Port;
        internal readonly FrontProof Proof;
        internal readonly FrontVerdict Verdict;
        internal readonly string Reason;
        internal readonly int Code;

        internal FrontSnapshot(int port, FrontProof proof, FrontVerdict verdict, string reason, int code = 0)
        { Port = port; Proof = proof; Verdict = verdict; Reason = reason; Code = code; }

        internal string Summary
        {
            get { return Verdict.ToString().ToLowerInvariant() + "/" + Reason + "/" + Code +
                (Proof == null ? "" : "/" + (Proof.Source ?? "none") + "/" + Proof.ImageStage + "/" + Proof.ImageError); }
        }

        internal bool Same(FrontSnapshot other)
        {
            return other.Verdict == FrontVerdict.Verified && Verdict == FrontVerdict.Verified && Port == other.Port &&
                Proof.Pid == other.Proof.Pid && Proof.Born == other.Proof.Born && Proof.Session == other.Proof.Session &&
                Proof.Parent == other.Proof.Parent && Proof.ServicePid == other.Proof.ServicePid &&
                Proof.ServiceBorn == other.Proof.ServiceBorn && Proof.Source == other.Proof.Source;
        }
    }

    interface IFrontEvidence
    {
        int[] Listeners(int port);
        FrontProof Inspect(int pid);
        int Peer(IPEndPoint server, IPEndPoint client);
    }

    sealed class FrontProxy
    {
        internal static readonly FrontProxy Live = new FrontProxy(new WindowsFrontEvidence());
        internal static readonly string[] Kernels = { "verge-mihomo.exe", "verge-mihomo-alpha.exe", "mihomo.exe", "clash.exe", "clash-meta.exe" };
        readonly IFrontEvidence evidence;
        internal FrontProxy(IFrontEvidence evidence) { this.evidence = evidence; }

        internal FrontSnapshot Inspect(int port)
        {
            var pids = evidence.Listeners(port);
            if (pids.Length == 0) return new FrontSnapshot(port, null, FrontVerdict.Rejected, "no_listener", 10061);
            if (pids.Length != 1) return new FrontSnapshot(port, null, FrontVerdict.Rejected, "ambiguous_listener");
            var proof = evidence.Inspect(pids[0]);
            if (proof == null || proof.Pid != pids[0] || proof.Born <= 0 || proof.Session < 0)
                return new FrontSnapshot(port, proof, FrontVerdict.Indeterminate, "process_epoch");
            if (!Kernels.Contains(proof.Name, StringComparer.OrdinalIgnoreCase))
                return new FrontSnapshot(port, proof, FrontVerdict.Rejected, "unexpected_kernel");
            if (!proof.ImageKnown)
                return new FrontSnapshot(port, proof, FrontVerdict.Indeterminate, "kernel_image", proof.ImageError);

            if (proof.Session != 0)
                return new FrontSnapshot(port, proof, proof.UserImageMatches ? FrontVerdict.Verified : FrontVerdict.Rejected,
                    proof.UserImageMatches ? "user_install" : "user_image_conflict");

            if (!proof.ServiceRunning) return new FrontSnapshot(port, proof, FrontVerdict.Rejected, "service_not_running");
            if (!proof.ServiceTopology || proof.Parent != proof.ServicePid || proof.ServiceBorn <= 0 || proof.ServiceBorn >= proof.Born)
                return new FrontSnapshot(port, proof, FrontVerdict.Rejected, "service_epoch");
            if (!proof.ServiceImageMatches || !proof.KernelImageMatches)
                return new FrontSnapshot(port, proof, FrontVerdict.Rejected, "service_image_conflict");
            return new FrontSnapshot(port, proof, FrontVerdict.Verified, "service_topology_and_image");
        }

        internal FrontSnapshot Verify(int port)
        {
            var snapshot = Inspect(port);
            if (snapshot.Verdict != FrontVerdict.Verified)
                throw new RouteException(snapshot.Code == 10061 ? Fault.Refused : Fault.FrontOwner, "front_owner/" + snapshot.Reason, snapshot.Code);
            return snapshot;
        }

        internal async Task VerifyConnected(TcpClient connection, FrontSnapshot snapshot, CancellationToken token)
        {
            var server = (IPEndPoint)connection.Client.RemoteEndPoint;
            var client = (IPEndPoint)connection.Client.LocalEndPoint;
            int pid = 0;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                token.ThrowIfCancellationRequested();
                pid = evidence.Peer(server, client);
                if (pid != 0) break;
                await Task.Delay(35, token).ConfigureAwait(false);
            }
            if (pid != snapshot.Proof.Pid)
                throw new RouteException(Fault.FrontOwner, "front_peer_changed") { IdentityChanged = pid != 0 };
            var latest = Inspect(snapshot.Port);
            if (!snapshot.Same(latest))
                throw new RouteException(Fault.FrontOwner, "front_peer_changed")
                    { IdentityChanged = latest.Verdict != FrontVerdict.Indeterminate };
        }

    }

    // One row of the kernel's process list. Unlike a process handle, it also covers
    // services that run under other accounts. All fields describe the same moment.
    sealed class ProcessRow
    {
        internal int Pid, Parent, Session;
        internal long Born;
        internal string Name;

        [DllImport("ntdll.dll")]
        static extern int NtQuerySystemInformation(int kind, IntPtr buffer, int length, out int used);

        // Null means there is no such process. An unreadable list throws, so callers fail closed.
        internal static ProcessRow Find(int pid)
        {
            int size = 2 * 1024 * 1024;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                IntPtr list = Marshal.AllocHGlobal(size);
                try
                {
                    int used;
                    int status = NtQuerySystemInformation(5, list, size, out used);
                    if (status == 0) return Scan(list, Math.Min(used, size), pid);
                    if (status != unchecked((int)0xC0000004) || used > 64 * 1024 * 1024) throw new Win32Exception(status);
                    // Threads can start before the next call.
                    size = Math.Max(size, used) + 512 * 1024;
                }
                finally { Marshal.FreeHGlobal(list); }
            }
            throw new Win32Exception(24); // ERROR_BAD_LENGTH
        }

        // x64 layout of SYSTEM_PROCESS_INFORMATION. This program is built for x64 only.
        static ProcessRow Scan(IntPtr list, int length, int pid)
        {
            for (int offset = 0; ;)
            {
                if (offset < 0 || offset > length - 256) throw new Win32Exception(13); // ERROR_INVALID_DATA
                IntPtr row = IntPtr.Add(list, offset);
                if (Marshal.ReadInt64(row, 80) == pid)
                {
                    long created = Marshal.ReadInt64(row, 32), name = Marshal.ReadInt64(row, 64) - list.ToInt64();
                    int bytes = (ushort)Marshal.ReadInt16(row, 56);
                    if (created <= 0 || name < 0 || name > length - bytes) throw new Win32Exception(13);
                    return new ProcessRow { Pid = pid, Parent = (int)Marshal.ReadInt64(row, 88), Session = Marshal.ReadInt32(row, 100),
                        Born = DateTime.FromFileTimeUtc(created).Ticks, Name = Marshal.PtrToStringUni(IntPtr.Add(list, (int)name), bytes / 2) };
                }
                int next = Marshal.ReadInt32(row, 0);
                if (next == 0) return null;
                offset += next;
            }
        }
    }

    // The service manager's own record of one service.
    sealed class ServiceRow
    {
        internal bool Running;
        internal int Pid;
        internal string Account, Path;

        [StructLayout(LayoutKind.Sequential)]
        struct Status { internal uint Type, State, Controls, ExitCode, SpecificCode, CheckPoint, WaitHint, Pid, Flags; }
        [StructLayout(LayoutKind.Sequential)]
        struct Registration
        {
            internal uint Type, Start, ErrorControl;
            internal IntPtr Path, Group;
            internal uint Tag;
            internal IntPtr Dependencies, Account, DisplayName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr OpenSCManager(string machine, string database, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr OpenService(IntPtr manager, string name, uint access);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool QueryServiceStatusEx(IntPtr service, int level, out Status status, int size, out int needed);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryServiceConfig(IntPtr service, IntPtr buffer, int size, out int needed);
        [DllImport("advapi32.dll")]
        static extern bool CloseServiceHandle(IntPtr handle);

        // Null means the service is not installed. An unreadable one throws, so callers fail closed.
        internal static ServiceRow Find(string name)
        {
            IntPtr manager = OpenSCManager(null, null, 1); // connect
            if (manager == IntPtr.Zero) throw new Win32Exception();
            try
            {
                IntPtr service = OpenService(manager, name, 5); // query configuration and status
                if (service == IntPtr.Zero)
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code == 1060) return null; // ERROR_SERVICE_DOES_NOT_EXIST
                    throw new Win32Exception(code);
                }
                try { return Read(service); }
                finally { CloseServiceHandle(service); }
            }
            finally { CloseServiceHandle(manager); }
        }

        static ServiceRow Read(IntPtr service)
        {
            const int capacity = 8192; // documented maximum
            Status status;
            int needed;
            if (!QueryServiceStatusEx(service, 0, out status, Marshal.SizeOf(typeof(Status)), out needed)) throw new Win32Exception();
            IntPtr buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                if (!QueryServiceConfig(service, buffer, capacity, out needed)) throw new Win32Exception();
                var registration = (Registration)Marshal.PtrToStructure(buffer, typeof(Registration));
                return new ServiceRow { Running = status.State == 4, Pid = (int)status.Pid,
                    Account = Marshal.PtrToStringUni(registration.Account) ?? "", Path = Marshal.PtrToStringUni(registration.Path) ?? "" };
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    sealed class WindowsFrontEvidence : IFrontEvidence
    {
        static readonly string ServiceRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "clash-verge-service");
        static readonly string ServiceImage = Path.Combine(ServiceRoot, "bin", "clash-verge-service.exe");

        public int[] Listeners(int port)
        {
            return TcpTable.Rows(false).Where(r => r.State == 2 && r.LocalPort == port &&
                (r.Local.Equals(IPAddress.Loopback) || r.Local.Equals(IPAddress.Any)))
                .Select(r => r.Pid).Distinct().ToArray();
        }

        public int Peer(IPEndPoint server, IPEndPoint client) { return TcpTable.Owner(server, client); }

        public FrontProof Inspect(int pid)
        {
            var proof = new FrontProof { Pid = pid, Session = -1 };
            try
            {
                var core = ProcessRow.Find(pid);
                if (core == null) return proof;
                proof.Name = core.Name;
                proof.Parent = core.Parent;
                proof.Session = core.Session;
                proof.Born = core.Born;
                if (!FrontProxy.Kernels.Contains(proof.Name, StringComparer.OrdinalIgnoreCase)) return proof;
                string image = ProcInfo.TryGetImage(pid, out proof.ImageStage, out proof.ImageError);
                bool native = image == null && proof.Session == 0;
                if (native) image = KernelImage.Read(pid);
                proof.ImageKnown = !String.IsNullOrEmpty(image);
                proof.Source = image == null ? "process_topology" : native ? "kernel_nt_image" : "win32_image";
                if (proof.Session == 0) InspectService(proof, image, native);
                else proof.UserImageMatches = UserInstall(pid, image, proof.Name, proof.Session);
                var current = ProcessRow.Find(pid);
                if (current == null || current.Born != proof.Born || current.Parent != proof.Parent ||
                    current.Session != proof.Session || current.Name != proof.Name) proof.Born = 0;
            }
            catch (Win32Exception) { proof.Born = 0; }
            catch (UnauthorizedAccessException) { proof.Born = 0; }
            return proof;
        }

        static bool UserInstall(int pid, string image, string name, int session)
        {
            if (image == null || !SamePath(Path.GetFileName(image), name) || !File.Exists(image)) return false;
            try
            {
                using (var core = Process.GetProcessById(pid))
                using (var current = Process.GetCurrentProcess())
                    if (session != current.SessionId || ProcInfo.User(core) != ProcInfo.CurrentUser) return false;
                foreach (var gui in Process.GetProcessesByName("clash-verge"))
                using (gui)
                {
                    string frontend = ProcInfo.Image(gui.Id);
                    if (frontend != null && gui.SessionId == session && ProcInfo.User(gui) == ProcInfo.CurrentUser &&
                        SamePath(Path.GetDirectoryName(frontend), Path.GetDirectoryName(image))) return true;
                }
            }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            return false;
        }

        static void InspectService(FrontProof proof, string coreImage, bool native)
        {
            var service = ServiceRow.Find("clash_verge_service");
            if (service == null || !service.Running) return;
            proof.ServiceRunning = true;
            proof.ServicePid = service.Pid;
            if (proof.ServicePid <= 0 || proof.Parent != proof.ServicePid) return;
            var parent = ProcessRow.Find(proof.ServicePid);
            if (parent == null) return;
            proof.ServiceBorn = parent.Born;
            proof.ServiceTopology = parent.Session == 0 &&
                SamePath(parent.Name, "clash-verge-service.exe") && SamePath(service.Account, "LocalSystem");
            // The exact LocalSystem registration anchors the install root. Kernel-reported
            // image paths tie both running images to that root even when READ_CONTROL is denied.
            string registered = service.Path.Trim();
            if (registered.StartsWith("\"", StringComparison.Ordinal) && registered.EndsWith("\"", StringComparison.Ordinal))
                registered = registered.Substring(1, registered.Length - 2);
            string parentImage = ProcInfo.Image(proof.ServicePid);
            proof.ServiceImageMatches = SamePath(registered, ServiceImage) && RootIsDirectory() &&
                (parentImage == null ? KernelImage.Matches(KernelImage.Read(proof.ServicePid), ServiceImage) : SamePath(parentImage, ServiceImage));
            string expected = Path.Combine(ServiceRoot, "cores", proof.Name);
            proof.KernelImageMatches = native ? KernelImage.Matches(coreImage, expected) : SamePath(coreImage, expected);
        }

        static bool RootIsDirectory()
        {
            try
            {
                var attributes = File.GetAttributes(ServiceRoot);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        static bool SamePath(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    static class KernelImage
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Image { internal ushort Length, Maximum; internal IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)]
        struct Request { internal IntPtr Pid; internal Image Name; }
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate int Query(int kind, ref Request request, int length, out int read);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint QueryDosDevice(string name, StringBuilder target, int size);

        internal static string Read(int pid)
        {
            var module = GetModuleHandle("ntdll.dll");
            var function = module == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(module, "NtQuerySystemInformation");
            if (function == IntPtr.Zero) return null;
            var query = (Query)Marshal.GetDelegateForFunctionPointer(function, typeof(Query));
            const int capacity = 32768;
            IntPtr buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                var request = new Request { Pid = new IntPtr(pid), Name = new Image { Maximum = capacity, Buffer = buffer } };
                int returned;
                // SystemProcessIdInformation is optional on Windows. Every invalid result fails closed.
                int status = query(88, ref request, Marshal.SizeOf(typeof(Request)), out returned);
                return status == 0 && request.Name.Buffer == buffer && request.Name.Length > 0 &&
                    request.Name.Length <= capacity && request.Name.Length % 2 == 0
                    ? Marshal.PtrToStringUni(buffer, request.Name.Length / 2) : null;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        internal static bool Matches(string image, string expected)
        {
            if (image == null || expected.Length < 3 || expected[1] != ':') return false;
            var target = new StringBuilder(2048);
            if (QueryDosDevice(expected.Substring(0, 2), target, target.Capacity) == 0) return false;
            string drive = target.ToString().Split('\0')[0];
            return String.Equals(image, drive + expected.Substring(2), StringComparison.OrdinalIgnoreCase);
        }
    }

    sealed class FrontDiscovery
    {
        internal int Port;
        internal string Source;
        internal bool Conflict;

        internal static FrontDiscovery Read()
        {
            try { return ReadLocal(); }
            catch (IOException) { return new FrontDiscovery { Conflict = true, Source = "unavailable" }; }
            catch (UnauthorizedAccessException) { return new FrontDiscovery { Conflict = true, Source = "unavailable" }; }
            catch (System.Security.SecurityException) { return new FrontDiscovery { Conflict = true, Source = "unavailable" }; }
        }

        static FrontDiscovery ReadLocal()
        {
            var configured = new List<int>();
            foreach (var folder in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
            foreach (string location in new[] { "io.github.clash-verge-rev.clash-verge-rev", "io.github.clash-verge-rev.clash-verge" })
            {
                string file = Path.Combine(Environment.GetFolderPath(folder), location, "clash-verge.yaml");
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 4 * 1024 * 1024) return new FrontDiscovery { Conflict = true, Source = "unavailable" };
                    foreach (int port in File.ReadLines(file).Select(ParseMixedPort).Where(value => value > 0)) configured.Add(port);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            int system = 0;
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                if (key != null && Object.Equals(key.GetValue("ProxyEnable"), 1))
                {
                    var match = Regex.Match(Convert.ToString(key.GetValue("ProxyServer")), @"\A(?:127\.0\.0\.1|localhost):([0-9]{1,5})\z", RegexOptions.IgnoreCase);
                    if (match.Success) system = PortNumber(match.Groups[1].Value);
                }
            }
            return Merge(configured, system);
        }

        internal static FrontDiscovery Merge(IEnumerable<int> proposed, int system)
        {
            int[] ports = proposed.Distinct().ToArray();
            if (ports.Length > 1 || (ports.Length == 1 && system != 0 && ports[0] != system))
                return new FrontDiscovery { Conflict = true, Source = "conflict" };
            if (ports.Length == 1) return new FrontDiscovery { Port = ports[0], Source = system == 0 ? "clash_config" : "clash_and_system" };
            return new FrontDiscovery { Port = system, Source = system == 0 ? "none" : "system_proxy" };
        }

        internal static int ParseMixedPort(string line)
        {
            var match = Regex.Match(line, @"\Amixed-port[ \t]*:[ \t]*([0-9]{1,5})[ \t]*(?:#.*)?\z", RegexOptions.CultureInvariant);
            return match.Success ? PortNumber(match.Groups[1].Value) : 0;
        }

        static int PortNumber(string raw)
        {
            int value;
            return Int32.TryParse(raw, out value) && value > 0 && value <= 65535 ? value : 0;
        }
    }
}
