using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        static Task OnWindow(Func<MainForm, Task> check, MemoryProfile store = null)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset))
                    using (var form = new MainForm(signal, false, store))
                    {
                        Task pending = check(form);
                        while (!pending.IsCompleted)
                        {
                            Application.DoEvents();
                            Thread.Sleep(5);
                        }
                        pending.GetAwaiter().GetResult();
                    }
                    done.SetResult(true);
                }
                catch (Exception e) { done.SetException(e); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return done.Task;
        }

        static string Marker() { return "invalid-fixture-" + Guid.NewGuid().ToString("N"); }

        static ExitResult Matched(RouteConfig c)
        {
            var observed = IPAddress.Parse("8.8.4.4");
            return new ExitResult(c.Expected, new[] { observed, observed }, new RouteException[2]);
        }

        static async Task ConsentOnWire()
        {
            foreach (string scheme in new[] { "http", "socks5" })
            using (var peer = new Fixture())
            {
                string secret = Marker();
                await OnWindow(async form =>
                {
                    form.ImportFixture(scheme + "://sample_user:" + secret + "@8.8.4.4:443", ConnectionMode.Direct, true);
                    int received = 0, dials = 0;
                    form.TestProbe = async (req, token) =>
                    {
                        var upstream = new Upstream(req.Config, (client, host, port) =>
                        {
                            dials++;
                            return peer.Dial(client, host, port);
                        });
                        using (await upstream.OpenTunnelAsync("test.example", 443, token)) { }
                        return Matched(req.Config);
                    };
                    form.TestConfirm = (req, review) =>
                    {
                        var notice = req.Notice(review);
                        Require(notice.Contains("直接连接供应商") && notice.Contains("不加密") && !notice.Contains(secret), "combined_notice");
                        return ConnectionChoice.Cancel;
                    };
                    await form.DetectFixture();
                    Require(dials == 0 && !peer.PendingFromThisProcess && !form.FixtureCanStart, "no_tcp_on_cancel");
                    form.TestConfirm = (req, review) => (ConnectionChoice)(-1);
                    await form.DetectFixture();
                    Require(dials == 0 && !peer.PendingFromThisProcess && !form.FixtureCanStart, "no_tcp_on_close");
                    form.TestConfirm = (req, review) =>
                    {
                        form.ImportFixture("https://changed.example:443", ConnectionMode.Direct, false);
                        return ConnectionChoice.Connect;
                    };
                    await form.DetectFixture();
                    Require(dials == 0 && !peer.PendingFromThisProcess && !form.FixtureCanStart, "edit_during_consent");
                    form.ImportFixture(scheme + "://sample_user:" + secret + "@8.8.4.4:443", ConnectionMode.Direct, true);
                    form.TestConfirm = (req, review) => ConnectionChoice.Connect;
                    var server = peer.Serve(async stream =>
                    {
                        if (scheme == "http")
                        {
                            string request = await Wire.Header(stream, 8192, None);
                            string auth = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("sample_user:" + secret));
                            Require(request.Contains("Proxy-Authorization: Basic " + auth), "http_positive_auth");
                            await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                        }
                        else
                        {
                            Require((await Wire.Read(stream, 3, None)).SequenceEqual(new byte[] { 5, 1, 2 }), "socks_auth_method");
                            await Wire.Write(stream, new byte[] { 5, 2 }, None);
                            var head = await Wire.Read(stream, 2, None);
                            await Wire.Read(stream, head[1], None);
                            int size = (await Wire.Read(stream, 1, None))[0];
                            Require(System.Text.Encoding.UTF8.GetString(await Wire.Read(stream, size, None)) == secret, "socks_positive_auth");
                            await Wire.Write(stream, new byte[] { 1, 0 }, None);
                            var target = await Wire.Read(stream, 5, None);
                            await Wire.Read(stream, target[4] + 2, None);
                            await Wire.Write(stream, new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, None);
                        }
                        received++;
                    });
                    await form.DetectFixture();
                    await server;
                    Require(dials == 1 && received == 1 && form.FixtureCanStart, "positive_after_consent");
                });
            }
        }

        static async Task AutomaticAndCurrent()
        {
            var store = new MemoryProfile();
            int dials = 0;
            await OnWindow(async form =>
            {
                form.ImportFixture("https://8.8.4.4:443", ConnectionMode.Automatic, true);
                form.TestDiscovery = () => new FrontDiscovery();
                form.TestConfirm = (req, review) => ConnectionChoice.Cancel;
                form.TestProbe = (req, token) => { dials++; return Task.FromResult(Matched(req.Config)); };
                await form.DetectFixture();
                Require(dials == 0 && store.Data == null, "auto_cancel_no_dial_no_save");
                form.TestConfirm = (req, review) => req.CanRediscover ? ConnectionChoice.Connect : ConnectionChoice.Cancel;
                await form.DetectFixture();
                Require(dials == 1 && store.Load().Mode == ConnectionMode.Automatic && form.FixturePath.Contains("直连供应商"), "auto_mode_persist");
            }, store);

            await OnWindow(async form =>
            {
                const int port = 7897;
                Require(form.FixtureMode == ConnectionMode.Automatic, "reload_automatic");
                form.TestDiscovery = () => new FrontDiscovery { Port = port };
                form.TestInspect = p => new FrontSnapshot(p, VerifiedService(), FrontVerdict.Verified, "fixture");
                form.TestConfirm = (req, review) =>
                {
                    Require(!req.CanRediscover && req.Config.Front == port && req.Front != null, "different_path_confirmation");
                    return ConnectionChoice.Connect;
                };
                form.TestProbe = (req, token) => { dials++; return Task.FromResult(Matched(req.Config)); };
                await form.DetectFixture();
                Require(dials == 2 && form.FixtureCanStart && form.FixturePath.Contains("本机前置"), "automatic_uses_front_after_restart");
                form.ImportFixture(null, ConnectionMode.Automatic, true);
                form.TestConfirm = (req, review) =>
                {
                    Require(req.Notice(review).Contains("api.ipify.org") && req.Notice(review).Contains("checkip.amazonaws.com"), "current_notice");
                    return ConnectionChoice.Cancel;
                };
                await form.DetectFixture();
                Require(dials == 2 && !form.FixtureCanStart, "current_cancel");
                form.TestConfirm = (req, review) => ConnectionChoice.Connect;
                await form.DetectFixture();
                Require(dials == 3 && !form.FixtureCanStart && form.FixturePath.Contains("当前网络"), "current_never_launches");
            }, store);
        }

        static async Task FixedAndPinned()
        {
            await OnWindow(async form =>
            {
                int checks = 0;
                form.ImportFixture("https://8.8.4.4:443", ConnectionMode.FixedFront, true);
                form.TestDiscovery = () => { throw new InvalidOperationException("fixed_must_not_discover"); };
                form.TestInspect = p =>
                {
                    Require(p == 7897, "fixed_port_preserved");
                    return new FrontSnapshot(p, null, FrontVerdict.Rejected, "no_listener", 10061);
                };
                form.TestProbe = (req, token) => { checks++; return Task.FromResult(Matched(req.Config)); };
                await form.DetectFixture();
                Require(checks == 0 && !form.FixtureCanStart, "fixed_no_fallback");
                form.ImportFixture("https://8.8.4.4:443", ConnectionMode.Automatic, true);
                form.TestDiscovery = () => new FrontDiscovery { Conflict = true };
                await form.DetectFixture();
                Require(checks == 0 && !form.FixtureCanStart, "conflict_no_fallback");
            });

            using (var peer = new Fixture())
            {
                var evidence = new FixtureEvidence();
                var front = new FrontProxy(evidence);
                var proof = front.Verify(peer.Port);
                evidence.Proof = VerifiedService();
                evidence.Proof.Born++;
                var config = new RouteConfig(ProxyKind.Http, Http.Host, Http.Port, Http.User, Http.Password, peer.Port, "");
                await Expect(Fault.FrontOwner, () => new Upstream(config, front: front, pinned: proof)
                    .OpenTunnelAsync("test.example", 443, None));
                Require(!peer.PendingFromThisProcess, "new_trusted_epoch_no_connect");
            }
        }

        static async Task ForgetAndLateSave()
        {
            var store = new MemoryProfile();
            store.Save(new SavedRoute(Http, ConnectionMode.Direct));
            byte[] saved = store.Data;
            await OnWindow(async form =>
            {
                form.ImportFixture("https://8.8.4.4:443", ConnectionMode.Direct, false);
                form.TestConfirm = (req, review) => ConnectionChoice.Connect;
                form.TestProbe = (req, token) => Task.FromResult(Matched(req.Config));
                await form.DetectFixture();
                Require(Object.ReferenceEquals(saved, store.Data), "no_save_preserves_old");
                form.ForgetFixture(false);
                Require(Object.ReferenceEquals(saved, store.Data), "cancel_keeps_old");
                store.Fail = true;
                form.ForgetFixture(true);
                Require(Object.ReferenceEquals(saved, store.Data) && form.FixtureNotice.Contains("无法清除"), "write_failure_reported");
                store.Fail = false;
                form.ImportFixture("https://8.8.4.4:443", ConnectionMode.Direct, true);
                var late = new TaskCompletionSource<ExitResult>();
                RouteConfig request = null;
                form.TestProbe = (req, token) => { request = req.Config; return late.Task; };
                var run = form.DetectFixture();
                Require(request != null, "late_probe_started");
                form.ForgetFixture(true);
                late.SetResult(Matched(request));
                await run;
                Require(store.Load() == null && !form.FixtureCanStart, "late_no_backfill");
            }, store);
            await OnWindow(form =>
            {
                Require(form.FixtureEmpty && !form.FixtureCanStart, "forgotten_reopen");
                return Task.FromResult(0);
            }, store);
        }

        static async Task PrivacyExport()
        {
            var mark = Marker();
            var first = new RouteConfig(ProxyKind.Http, mark + ".example", 8345, mark, mark, 0, Http.Expected.ToString());
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            using (var old = new Journal(root, inline: true))
            {
                old.BeginSession(first.Id);
                old.Critical(first.Id, new GateEvent { Kind = "paused", Time = DateTime.UtcNow,
                    Status = new RouteStatus { Mode = RouteMode.Paused, Cause = "evidence_expired" } });
                old.FlushQueue();
            }
            using (var current = new Journal(root, inline: true))
            {
                Require(current.LocalSnapshot().Contains("evidence_expired") && current.Snapshot().Contains("无当前会话"), "history_observed_isolated");
                current.BeginSession(Http.Id);
                current.Failure(first.Id, new RouteException(Fault.Authentication, "provider_" + mark, 499));
                current.RouteEvent(Http, "both", "exit_compare", "Match", 2);
                var data = current.Snapshot();
                Require(data.Contains("samples=2") && !data.Contains("499") && !data.Contains(mark) &&
                    !data.Contains("evidence_expired"), "only_structured_current");
            }
            var log = new ServiceLog(Path.Combine(root, "synthetic-official.log"));
            DateTime now = DateTime.Now;
            log.Parse(now.ToString("yyyy-MM-dd HH:mm:ss") + " callback_received attempt=" + mark + " https://" + mark + ".example", now);
            Require(log.Snapshot().Contains("浏览器回调") && !log.Snapshot().Contains(mark), "parsed_positive_no_marker");

            await OnWindow(form =>
            {
                Require(form.PrivacyFixture(mark), "share_masks_fields");
                return Task.FromResult(0);
            });
        }

        internal sealed class MemoryProfile : ProfileStore
        {
            internal byte[] Data;
            internal bool Fail;
            protected override byte[] ReadBytes() { return Data; }
            internal int Writes;
            internal Action BeforeWrite;
            protected override void WriteBytes(byte[] encoded, Action beforeCommit)
            {
                if (Fail) throw new IOException();
                if (BeforeWrite != null) BeforeWrite();
                if (beforeCommit != null) beforeCommit();
                Data = encoded;
                Writes++;
            }
        }
    }

    sealed partial class MainForm
    {
        internal void ImportFixture(string entry, ConnectionMode mode, bool save)
        {
            connection.SelectedIndex = (int)mode;
            if (mode == ConnectionMode.FixedFront) frontPort.Value = 7897;
            if (entry == null) protocol.SelectedIndex = (int)ProxyKind.Current;
            else ApplyImport(ProxyImport.Parse(entry));
            remember.Checked = save;
        }
        internal Task DetectFixture() { return Detect(); }
        internal string FixturePath { get { return pathValue.Text; } }
        internal bool FixtureCanStart { get { return launch.Enabled; } }
        internal ConnectionMode FixtureMode { get { return (ConnectionMode)connection.SelectedIndex; } }
        internal bool FixtureEmpty { get { return host.TextLength == 0 && password.TextLength == 0; } }
        internal string FixtureNotice { get { return startup; } }
        internal void ForgetFixture(bool confirmed) { ForgetSaved(confirmed); }

        internal bool PrivacyFixture(string mark)
        {
            ApplyImport(ProxyImport.Parse("https://" + mark + ":dummy@" + mark + ".example:443"));
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new System.Drawing.Point(-16000, -16000);
            Show();
            SelectPage(1);
            bool startsHidden = !host.Visible && !username.Visible;
            editPrivate.PerformClick();
            bool revealed = host.Visible && username.Visible;
            SelectPage(0);
            SelectPage(1);
            bool rehidden = !host.Visible && !username.Visible;
            editPrivate.PerformClick();
            SetSharing(true);
            bool shared = !editPrivate.Enabled && !paste.Enabled && !host.Visible && !username.Visible &&
                !expected.Visible && !port.Visible && !frontPort.Visible;
            SelectPage(2);
            return startsHidden && revealed && rehidden && shared && !DiagnosticText().Contains(mark) && !localHistory.Enabled;
        }

        internal bool ImportSmoke()
        {
            bool rootControls = paste.Enabled && !detect.Enabled && !launch.Enabled && !advancedFields.Visible;
            ApplyImport(ProxyImport.Parse("http://existing:sample@other.example:443"));
            remember.Checked = true;
            var secret = "invalid-fixture-" + Guid.NewGuid().ToString("N");
            ApplyImport(ProxyImport.Parse("8.8.4.4:443:fixture_user:" + secret));
            bool filled = host.Text == "8.8.4.4" && port.Value == 443 && username.Text == "fixture_user" &&
                password.Text == secret && password.UseSystemPasswordChar && expected.Text == "8.8.4.4" &&
                protocol.SelectedIndex == UnconfirmedProtocol && !remember.Checked && !launch.Enabled;
            protocol.SelectedIndex = (int)ProxyKind.Http;
            bool keptFresh = password.Text == secret;
            protocol.SelectedIndex = (int)ProxyKind.Socks5;
            bool clearedOnChange = password.TextLength == 0 && username.TextLength == 0;
            ApplyImport(ProxyImport.Parse("socks5://existing:sample@other.example:1080"));
            host.Text = "changed.example";
            clearedOnChange &= password.TextLength == 0 && username.TextLength == 0;
            expected.Text = "1.0.0.1";
            ApplyImport(ProxyImport.Parse("https://someone:sample@last.example:443"));
            bool preservedManual = expected.Text == "1.0.0.1" && expectedNeedsReview &&
                protocol.SelectedIndex == (int)ProxyKind.Https && !launch.Enabled;
            SelectPage(1);
            return rootControls && filled && keptFresh && clearedOnChange && preservedManual && page == 1;
        }
    }
}
