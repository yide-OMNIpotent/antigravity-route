using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion("2.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("2.0.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion(AntigravityRoute.Program.Version)]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace AntigravityRoute
{
    static class Program
    {
        internal const string Version = "2.0";
        internal const string WindowMutex = @"Local\AntigravityRoute.Browser.Window";
        internal const string ReadingReleaseMutex = @"Local\AntigravityRoute.Reading.Window";
        internal const string DiagnosticMutex = @"Local\AntigravityRoute.WebDiagnostics.Window";
        internal const string CurrentReleaseMutex = @"Local\AntigravityRoute.RC.Window";
        internal const string StableReleaseMutex = @"Local\AntigravityRoute.Window";

        internal sealed class VersionGuards : IDisposable
        {
            readonly List<Mutex> handles = new List<Mutex>();

            internal static VersionGuards Acquire(params string[] names)
            {
                var guards = new VersionGuards();
                try
                {
                    foreach (string name in names)
                    {
                        bool exclusive;
                        var handle = new Mutex(false, name, out exclusive);
                        guards.handles.Add(handle);
                        if (!exclusive) throw new RouteException(Fault.AppActive, "legacy_route");
                    }
                    return guards;
                }
                catch { guards.Dispose(); throw; }
            }

            public void Dispose()
            {
                foreach (var handle in handles) handle.Dispose();
                handles.Clear();
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--version") { Console.WriteLine(Version); return 0; }
            AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
            AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false);
#if ROUTE_TEST
            if (args.Length != 4 || args[0] != "--self-test" || args[2] != "--report" ||
                (args[1] != "--offline" && args[1] != "--long-flow")) return 2;
            try { return SelfTest.RunCases(args[1], args[3]).GetAwaiter().GetResult() ? 0 : 1; }
            catch (Exception) { return 1; }
#elif ROUTE_PREVIEW
            if (args.Length != 2 || args[0] != "--preview") return 2;
            try { return RoutePreview.Run(args[1]); }
            catch (Exception) { return 1; }
#else
            if (args.Length != 0) return 2;
            bool first;
            using (var mutex = new Mutex(true, WindowMutex, out first))
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\AntigravityRoute.Browser.Activate"))
            {
                if (!first) { signal.Set(); return 0; }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(signal));
                return 0;
            }
#endif
        }
    }
}
