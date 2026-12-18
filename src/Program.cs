using System;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion("0.1.4.0")]
[assembly: System.Reflection.AssemblyFileVersion("0.1.4.0")]
[assembly: System.Reflection.AssemblyInformationalVersion(AntigravityRoute.Program.Version)]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace AntigravityRoute
{
    static class Program
    {
        internal const string Version = "0.1.4-rc.2";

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
            using (var mutex = new Mutex(true, "Local\\AntigravityRoute.RC.Window", out first))
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\AntigravityRoute.RC.Activate"))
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
