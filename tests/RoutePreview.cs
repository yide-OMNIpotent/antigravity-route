using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace AntigravityRoute
{
    sealed class RoutePreview : IDisposable
    {
        internal readonly Journal Journal;
        internal readonly ServiceLog Service;
        internal readonly FixtureClock Clock = new FixtureClock();
        internal RoutePreview(string root)
        {
            Journal = new Journal(Path.Combine(root, "journal"), Clock, true);
            Service = new ServiceLog(Path.Combine(root, "synthetic-official.log"), Clock);
            Service.Parse(Clock.Utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + " HTTP 503 Antigravity Route Paused streamGenerateContent",
                Clock.Utc.ToLocalTime());
        }

        internal RouteStatus Make(string state)
        {
            Clock.Millis = 0;
            var expected = IPAddress.Parse("8.8.4.4");
            Func<int, ExitResult> sample = count => new ExitResult(expected,
                new[] { expected, count == 2 ? expected : null },
                new[] { null, count == 2 ? null : new RouteException(Fault.Timeout, "exit_http") }, Clock);
            var gate = new ExitGate(sample(2), Clock);
            if (state != "ready") gate.Start();
            if (state == "fluctuating")
            {
                Clock.Millis = 30000;
                var round = gate.TryStart();
                Clock.Millis = 40000;
                gate.Apply(round, sample(1));
            }
            if (state == "paused" || state == "recovering")
            {
                Clock.Millis = 93000;
                gate.Status();
                if (state == "recovering") gate.Apply(gate.TryStart(), sample(2));
            }
            if (state == "locked")
            {
                Clock.Millis = 30000;
                gate.Apply(gate.TryStart(), new ExitResult(expected, new[] { IPAddress.Parse("1.0.0.1"), null },
                    new RouteException[2], Clock));
            }
            if (state == "stopped") gate.Stop();
            Journal.BeginSession("123456789abc");
            foreach (var entry in gate.Drain()) Journal.Critical("123456789abc", entry);
            Journal.FlushQueue();
            return gate.Status();
        }

        internal static int Run(string directory)
        {
            string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (!String.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(root).StartsWith("AntigravityRoute-QA-", StringComparison.Ordinal)) return 2;
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
                Directory.Exists(Path.Combine(root, "journal"))) return 2;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var presentation = new RoutePreview(root))
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset))
            {
                foreach (int scale in new[] { 100, 125, 150 })
                using (var window = new MainForm(signal, presentation))
                {
                    window.StartPosition = FormStartPosition.Manual;
                    window.Location = new Point(-16000, -16000);
                    window.ShowInTaskbar = false;
                    window.Show();
                    if (scale != 100)
                    {
                        float factor = scale / 100F;
                        window.Scale(new SizeF(factor, factor));
                        window.ClientSize = new Size((int)(464 * factor), Math.Min(704, (int)(632 * factor)));
                        ScaleFonts(window, factor);
                    }
                    var modes = scale == 100 ? new[] { "ready", "running", "fluctuating", "paused", "recovering", "locked", "stopped", "empty" } :
                        new[] { "ready", "paused", "locked" };
                    foreach (string state in modes)
                    {
                        window.ShowSynthetic(state, 0);
                        if (!window.PreviewLayout(0)) return 1;
                        Capture(window, root, scale + "-" + state);
                    }
                    window.ShowSynthetic("recovering", 0);
                    if (!window.PreviewLayout(0)) return 1;
                    if (scale != 100) Capture(window, root, scale + "-recovering");
                    window.ShowSynthetic("ready", 1);
                    if (!window.PreviewLayout(1)) return 1;
                    Capture(window, root, scale + "-settings");
                    window.PreviewSettings(true, false);
                    Capture(window, root, scale + "-settings-edit");
                    window.PreviewSettings(true, true);
                    Capture(window, root, scale + "-settings-share");
                    window.ShowSynthetic("paused", 2);
                    if (!window.PreviewLayout(2)) return 1;
                    Capture(window, root, scale + "-diagnostics-share");
                    window.ShowStartupScenario(false);
                    if (!window.PreviewLayout(0)) return 1;
                    Capture(window, root, scale + "-import-error");
                    window.SelectPage(1);
                    if (!window.PreviewLayout(1)) return 1;
                    Capture(window, root, scale + "-import-recovery");
                    window.ShowStartupScenario(true);
                    if (!window.PreviewLayout(0)) return 1;
                    Capture(window, root, scale + "-resume");
                    if (!window.PreviewIsolated(root) || signal.WaitOne(0)) return 1;
                    window.Close();
                }
            }
            File.WriteAllText(Path.Combine(root, "preview-ok.txt"), "Isolated WinForms preview complete");
            return 0;
        }

        static void ScaleFonts(Control parent, float factor)
        {
            var fonts = new System.Collections.Generic.List<Tuple<Control, Font>>();
            ReadFonts(parent, fonts);
            foreach (var item in fonts)
                item.Item1.Font = new Font(item.Item2.FontFamily, item.Item2.SizeInPoints * factor, item.Item2.Style);
        }

        static void ReadFonts(Control parent, System.Collections.Generic.List<Tuple<Control, Font>> fonts)
        {
            foreach (Control child in parent.Controls)
            {
                fonts.Add(Tuple.Create(child, child.Font));
                ReadFonts(child, fonts);
            }
        }

        static void Capture(MainForm shell, string directory, string file)
        {
            Application.DoEvents();
            shell.PerformLayout();
            Application.DoEvents();
            using (var shot = new Bitmap(shell.Width, shell.Height))
            {
                shell.DrawToBitmap(shot, new Rectangle(0, 0, shot.Width, shot.Height));
                string path = Path.Combine(directory, file + ".png");
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                    shot.Save(output, ImageFormat.Png);
            }
        }

        public void Dispose() { Journal.Dispose(); }
    }

    sealed partial class MainForm
    {
        internal void ShowSynthetic(string state, int target)
        {
            batchEdit = true;
            if (state == "empty")
            {
                previewStatus = null;
                verified = null;
                measured = null;
                last = null;
                protocol.SelectedIndex = UnconfirmedProtocol;
                host.Clear(); username.Clear(); password.Clear(); expected.Clear();
            }
            else
            {
                protocol.SelectedIndex = (int)ProxyKind.Socks5;
                host.Text = "proxy.example";
                username.Text = "invalid-fixture";
                password.Text = "invalid-demo-password";
                port.Value = 443;
                expected.Text = "8.8.4.4";
                frontPort.Value = 7897;
                measured = new RouteConfig(ProxyKind.Socks5, host.Text, 443, "", "", 7897, expected.Text);
                previewStatus = preview.Make(state);
                last = previewStatus.Result;
            }
            batchEdit = false;
            SelectPage(target);
            if (target == 2)
            {
                googleStatus.Text = preview.Service.Summary();
                diagnostic.Text = DiagnosticText() + Environment.NewLine + preview.Service.Snapshot();
                status.SelectedIndex = 3;
            }
        }

        internal void PreviewSettings(bool reveal, bool shareMode)
        {
            SetSharing(shareMode);
            if (reveal && !shareMode) editPrivate.PerformClick();
            if (shareMode && (host.Visible || port.Visible || username.Visible || expected.Visible || password.Visible))
                throw new InvalidOperationException("share_masking");
            if (reveal && !shareMode && (!host.Visible || !username.Visible || !password.UseSystemPasswordChar))
                throw new InvalidOperationException("edit_masking");
        }

        internal void ShowStartupScenario(bool resume)
        {
            importBlocked = importEdited = false;
            startup = null;
            SetSharing(false);
            ShowSynthetic("ready", 0);
            previewStatus = null;
            if (resume)
                OnPower(this, new Microsoft.Win32.PowerModeChangedEventArgs(Microsoft.Win32.PowerModes.Resume));
            else
            {
                importBlocked = true;
                InvalidateDetection();
                ShowImportFailure("请粘贴单条有效代理资料。");
            }
            if (last != null || launch.Enabled || !exitValue.Text.Contains("尚无样本"))
                throw new InvalidOperationException("old_preview_evidence");
            if (resume && startup != ResumeNotice) throw new InvalidOperationException("resume_preview_notice");
        }

        internal bool PreviewLayout(int target)
        {
            PerformLayout();
            Control[] controls = target == 0
                ? new Control[] { advanced, details, share[0], launch, detect, stop, recheck, homeDetect }
                : target == 1
                    ? (importBlocked ? new Control[] { paste, editPrivate, forget, share[1], settingsDetect, acceptInputs } :
                        new Control[] { paste, editPrivate, forget, share[1], settingsDetect })
                    : new Control[] { export, confirmReply, share[2] };
            foreach (var control in controls)
            {
                if (!control.Visible && target == 0 && control != advanced && control != details && control != share[0]) continue;
                Rectangle bounds = RectangleToClient(control.RectangleToScreen(control.ClientRectangle));
                if (!control.Visible || bounds.Width <= 0 || bounds.Height <= 0 || !ClientRectangle.Contains(bounds)) return false;
            }
            return true;
        }

        internal bool PreviewIsolated(string root)
        {
            return !liveWindow && preview != null && !tray.Visible && managed == null &&
                journal.Root.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                WindowState != FormWindowState.Minimized;
        }
    }
}
