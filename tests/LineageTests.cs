using System;
using System.Collections.Generic;
using System.Net;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        static void OfficialProcessLineage()
        {
            var root = new ProcInfo(10, 1, 100, 0);
            var backend = new ProcInfo(20, 10, 200, 1);
            var cmd = new ProcInfo(30, 20, 300, -1);
            var desktopChild = new ProcInfo(40, 30, 400, 0);
            var snapshot = new Dictionary<int, ProcInfo> {
                {10, root}, {20, backend}, {30, cmd}, {40, desktopChild}
            };
            var verified = new Dictionary<int, ProcInfo>();
            System.Func<int, ProcInfo> inspect = pid => { ProcInfo result; return snapshot.TryGetValue(pid, out result) ? result : null; };

            Require(AppSession.ResolveLineage(40, root, verified, inspect) == desktopChild, "official_cmd_child");
            Require(AppSession.ResolveLineage(30, root, verified, inspect) == null, "shell_cannot_relay");
            snapshot.Remove(30);
            Require(AppSession.ResolveLineage(40, root, verified, inspect) == null, "unknown_parent");
            snapshot[30] = new ProcInfo(30, 20, 500, -1);
            Require(AppSession.ResolveLineage(40, root, verified, inspect) == null, "reused_parent_pid");
            snapshot[30] = new ProcInfo(30, 1, 300, -1);
            Require(AppSession.ResolveLineage(40, root, verified, inspect) == null, "unrelated_shell");
            verified[40] = desktopChild;
            snapshot[40] = new ProcInfo(40, 99, 500, 0);
            Require(AppSession.ResolveLineage(40, root, verified, inspect) == null, "reused_cached_pid");
        }

        // The client also runs scripts with its own program. Started through PowerShell, or left behind by a
        // parent that already ended, such a process has no lineage to this session.
        static void N13UnassociatedClient()
        {
            const int app = 10, backend = 20, script = 40, other = 60, proxy = 8088, front = 7897, ipcPort = 50100, scriptPort = 50200;
            var outside = IPAddress.Parse("203.0.113.5");
            int strangerRole = 0;
            Func<int, int, IPAddress, int, TcpRow> open = (pid, local, remote, port) =>
                new TcpRow { Local = IPAddress.Loopback, LocalPort = local, Remote = remote, RemotePort = port, Pid = pid, State = 5 };
            Func<int, int, TcpRow> listen = (pid, port) =>
                new TcpRow { Local = IPAddress.Loopback, LocalPort = port, Remote = IPAddress.Any, Pid = pid, State = 2 };
            Func<int, TcpRow[], string> check = (role, extra) =>
            {
                var rows = new List<TcpRow> { listen(99, proxy), listen(98, front), listen(97, 3000), listen(backend, ipcPort), listen(script, scriptPort),
                    open(app, 51000, IPAddress.Loopback, proxy), open(app, 51001, IPAddress.Loopback, ipcPort) };
                rows.AddRange(extra);
                var strangers = new[] { new HashSet<int>(), new HashSet<int>(), new HashSet<int>(), new HashSet<int>() };
                strangers[strangerRole].Add(script);
                var verified = role == 0 ? new HashSet<int> { app } : role == 1 ? new HashSet<int> { backend } : new HashSet<int>();
                try
                {
                    return "ipc=" + AppSession.CheckTraffic(role, rows.ToArray(), verified, strangers,
                        pid => pid == app || pid == backend, proxy, front);
                }
                catch (RouteException error) { return error.Fault + "/" + error.Stage + "/" + error.Evidence; }
            };
            var none = new TcpRow[0];
            Require(check(0, none) == "ipc=1", "quiet_script_keeps_the_route_open");
            Require(check(0, new[] { open(script, 52000, IPAddress.Loopback, proxy) }) == "ipc=1", "script_through_route");
            Require(check(0, new[] { open(script, 52000, IPAddress.Loopback, ipcPort) }) == "ipc=2", "script_to_backend");
            Require(check(1, new[] { open(backend, 52000, IPAddress.Loopback, scriptPort) }) == "ipc=1", "backend_to_script");
            // Everything that leaves the route still locks it at once, whoever owns the connection.
            Require(check(0, new[] { open(script, 52000, outside, 443) }) == "Bypass/external_tcp/role0/tcp5/external", "script_bypass");
            Require(check(0, new[] { open(script, 52000, IPAddress.Loopback, front) }) ==
                "Bypass/other_loopback_listener/role0/tcp5/configured_front", "script_to_clash");
            Require(check(0, new[] { open(script, 52000, IPAddress.Loopback, 3000) }) ==
                "Bypass/other_loopback_listener/role0/tcp5/other_listener", "script_to_other_program");
            strangerRole = 1;
            Require(check(1, new[] { open(script, 52000, outside, 443) }) == "Bypass/external_tcp/role1/tcp5/external", "backend_script_bypass");
            strangerRole = 0;
            Require(check(0, new[] { open(app, 52000, outside, 443) }) == "Bypass/external_tcp/role0/tcp5/external", "client_bypass");
            Require(check(1, new[] { open(backend, 52000, IPAddress.Loopback, front) }) ==
                "Bypass/other_loopback_listener/role1/tcp5/configured_front", "backend_to_clash");
            Require(check(0, new[] { open(other, 52000, outside, 443) }) == "ipc=1", "other_programs_are_not_ours");
        }

        // One client process that cannot be read must not stop the check of all the others.
        static void N14UnreadableClient()
        {
            const string official = "official.exe";
            Exception unreadable = null;
            Func<string> denied = () => { throw new System.ComponentModel.Win32Exception(5); };
            Func<string> gone = () => { throw new InvalidOperationException(); };
            Func<bool> yes = () => true, no = () => false, refused = () => { throw new System.ComponentModel.Win32Exception(5); };
            Require(AppSession.IsStranger(() => official.ToUpperInvariant(), () => 200, no, official, 100, ref unreadable), "same_program_after_launch");
            Require(!AppSession.IsStranger(() => official, () => 50, no, official, 100, ref unreadable), "started_before_launch");
            Require(!AppSession.IsStranger(() => "other.exe", () => 200, no, official, 100, ref unreadable), "other_program");
            Require(!AppSession.IsStranger(gone, () => 200, yes, official, 100, ref unreadable), "ended_process");
            Require(!AppSession.IsStranger(denied, () => 200, yes, official, 100, ref unreadable) && unreadable == null, "ended_while_reading");
            foreach (var exited in new[] { no, refused })
            {
                unreadable = null;
                bool stranger = true;
                try { stranger = AppSession.IsStranger(denied, () => 200, exited, official, 100, ref unreadable); }
                catch (System.ComponentModel.Win32Exception) { throw new RouteException(Fault.Protocol, "unreadable_process_stops_the_check"); }
                Require(!stranger && unreadable != null, "unreadable_process_is_reported");
            }
        }
    }
}
