using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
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
            if (pid != snapshot.Proof.Pid || !snapshot.Same(Inspect(snapshot.Port)))
                throw new RouteException(Fault.FrontOwner, "front_peer_changed");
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
                using (var core = ProcessRow(pid))
                {
                    if (core == null) return proof;
                    proof.Name = Text(core, "Name");
                    proof.Parent = Number(core, "ParentProcessId");
                    proof.Session = Number(core, "SessionId");
                    proof.Born = Born(core);
                }
                if (!FrontProxy.Kernels.Contains(proof.Name, StringComparer.OrdinalIgnoreCase)) return proof;
                string image = ProcInfo.TryGetImage(pid, out proof.ImageStage, out proof.ImageError);
                bool native = image == null && proof.Session == 0;
                if (native) image = KernelImage.Read(pid);
                proof.ImageKnown = !String.IsNullOrEmpty(image);
                proof.Source = image == null ? "wmi_topology" : native ? "kernel_nt_image" : "win32_image";
                if (proof.Session == 0) InspectService(proof, image, native);
                else proof.UserImageMatches = UserInstall(pid, image, proof.Name, proof.Session);
                using (var current = ProcessRow(pid))
                    if (current == null || Born(current) != proof.Born || Number(current, "ParentProcessId") != proof.Parent ||
                        Number(current, "SessionId") != proof.Session || Text(current, "Name") != proof.Name) proof.Born = 0;
            }
            catch (ManagementException) { proof.Born = 0; }
            catch (UnauthorizedAccessException) { proof.Born = 0; }
            catch (System.Runtime.InteropServices.COMException) { proof.Born = 0; }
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
            using (var service = Query("SELECT State, StartName, ProcessId, PathName FROM Win32_Service WHERE Name='clash_verge_service'"))
            {
                if (service == null || Text(service, "State") != "Running") return;
                proof.ServiceRunning = true;
                proof.ServicePid = Number(service, "ProcessId");
                if (proof.ServicePid <= 0 || proof.Parent != proof.ServicePid) return;
                using (var parent = ProcessRow(proof.ServicePid))
                {
                    if (parent == null) return;
                    proof.ServiceBorn = Born(parent);
                    proof.ServiceTopology = Number(parent, "SessionId") == 0 &&
                        SamePath(Text(parent, "Name"), "clash-verge-service.exe") && SamePath(Text(service, "StartName"), "LocalSystem");
                    // The exact LocalSystem registration anchors the install root. Kernel-reported
                    // image paths tie both running images to that root even when READ_CONTROL is denied.
                    string registered = Text(service, "PathName").Trim();
                    if (registered.StartsWith("\"", StringComparison.Ordinal) && registered.EndsWith("\"", StringComparison.Ordinal))
                        registered = registered.Substring(1, registered.Length - 2);
                    string parentImage = ProcInfo.Image(proof.ServicePid);
                    proof.ServiceImageMatches = SamePath(registered, ServiceImage) && RootIsDirectory() &&
                        (parentImage == null ? KernelImage.Matches(KernelImage.Read(proof.ServicePid), ServiceImage) : SamePath(parentImage, ServiceImage));
                    string expected = Path.Combine(ServiceRoot, "cores", proof.Name);
                    proof.KernelImageMatches = native ? KernelImage.Matches(coreImage, expected) : SamePath(coreImage, expected);
                }
            }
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
        static string Text(ManagementBaseObject row, string key) { return Convert.ToString(row[key]); }
        static int Number(ManagementBaseObject row, string key) { return Convert.ToInt32(row[key]); }
        static long Born(ManagementBaseObject row)
        {
            string value = Text(row, "CreationDate");
            return String.IsNullOrEmpty(value) ? 0 : ManagementDateTimeConverter.ToDateTime(value).ToUniversalTime().Ticks;
        }

        static ManagementObject ProcessRow(int pid)
        {
            return Query("SELECT Name, ParentProcessId, SessionId, CreationDate FROM Win32_Process WHERE ProcessId=" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        static ManagementObject Query(string statement)
        {
            using (var search = new ManagementObjectSearcher(statement))
            using (var rows = search.Get())
                return rows.Cast<ManagementObject>().FirstOrDefault();
        }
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
