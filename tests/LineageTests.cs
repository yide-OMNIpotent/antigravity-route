using System.Collections.Generic;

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
    }
}
