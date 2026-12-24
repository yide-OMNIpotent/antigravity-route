using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AntigravityRoute
{
    // This namespace-local substitute is compiled only into the offline test target.
    static class Clipboard
    {
        [ThreadStatic] internal static Func<string> FixtureRead;
        internal static string GetText(TextDataFormat format)
        {
            if (FixtureRead == null) throw new InvalidOperationException("Set test input");
            return FixtureRead();
        }
    }

    static partial class SelfTest
    {
        const string Entry = "https://8.8.4.4:443";

        static Task ImportFailure()
        {
            return OnWindow(async form =>
            {
                form.ShowFixture();
                int probes = 0, launches = 0;
                string invalid = Marker();
                form.TestInspect = p => Proof(p);
                form.TestConfirm = (request, review) => ConnectionChoice.Connect;
                form.TestProbe = (request, token) => { probes++; return Task.FromResult(Matched(request.Config)); };
                form.TestVerifyLaunch = () => Task.FromResult(0);
                form.TestStartLaunch = () => launches++;
                form.ImportFixture(Entry, ConnectionMode.FixedFront, false);
                var cases = new Func<string>[] { () => "", () => " \t ", () => Entry + "\nhttps://other.example:443",
                    () => invalid, () => { throw new ExternalException(); } };
                foreach (var read in cases)
                {
                    await form.DetectFixture();
                    Require(form.FixtureCanStart && form.FixtureHasEvidence, "r1_positive_prior_ready");
                    int before = probes;
                    form.PasteFixture(() =>
                    {
                        Require(!form.FixtureHasEvidence, "r1_invalidate_before_clipboard");
                        return read();
                    });
                    form.GoHomeFixture();
                    Require(form.FixtureImportBlocked && form.FixtureClearedHome && !form.FixtureNotice.Contains(invalid),
                        "r1_failed_input_clears_view_and_state");
                    form.ToggleIrrelevantFixture();
                    await form.DetectFixture();
                    await form.LaunchFixture();
                    Require(probes == before && launches == 0 && !form.FixtureCanStart && form.FixtureImportBlocked,
                        "r1_core_detection_and_launch_blocked");
                    form.AcceptFixture();
                    Require(!form.FixtureCanStart && !form.FixtureImportBlocked, "r1_restore_needs_fresh_probe");
                }
                form.PasteFixture(() => invalid);
                form.EditHostFixture("corrected.example");
                await form.DetectFixture();
                Require(form.FixtureImportBlocked, "r1_edit_requires_confirm");
                form.AcceptFixture();
                ConnectionRequest verified = null;
                form.TestProbe = (request, token) => { verified = request; return Task.FromResult(Matched(request.Config)); };
                await form.DetectFixture();
                Require(verified != null && verified.Config.Host == "corrected.example" && form.FixtureCanStart, "r1_manual_correction");
            });
        }

        static Task ImportLateResults()
        {
            var store = new MemoryProfile();
            store.Save(new SavedRoute(Http, ConnectionMode.Direct));
            var saved = store.Data;
            return OnWindow(async form =>
            {
                form.ShowFixture();
                form.TestConfirm = (request, review) => ConnectionChoice.Connect;
                foreach (bool lateFailure in new[] { false, true })
                {
                    form.ImportFixture(Entry, ConnectionMode.FixedFront, true);
                    form.TestInspect = p => Proof(p);
                    var returnOld = new TaskCompletionSource<ExitResult>();
                    var entered = new TaskCompletionSource<ConnectionRequest>();
                    form.TestProbe = (request, token) => { entered.SetResult(request); return returnOld.Task; };
                    Task pending = form.DetectFixture();
                    Require(await Task.WhenAny(entered.Task, pending) == entered.Task, "r1_reaches_probe");
                    var old = await entered.Task;
                    form.PasteFixture(() => Marker());
                    Require(form.FixtureImportBlocked, "r1_error_during_probe");
                    if (!lateFailure)
                    {
                        string warning = form.FixtureNotice;
                        returnOld.SetResult(Matched(old.Config));
                        await pending;
                        Require(form.FixtureNotice == warning && !form.FixtureHasEvidence && store.Data == saved && store.Writes == 1,
                            "r1_late_success_cannot_save");
                    }
                    form.PasteFixture(() => "https://fresh.example:443");
                    form.SetExpectedFixture();
                    string provider = null;
                    form.TestProbe = (request, token) =>
                    {
                        provider = request.Config.Host;
                        return Task.FromResult(Matched(request.Config));
                    };
                    await form.DetectFixture();
                    string diagnostic = form.FixtureDiagnostic;
                    Require(provider == "fresh.example" && form.FixtureCanStart && diagnostic.Contains("samples=2"), "r1_fresh_route_only");
                    if (lateFailure)
                    {
                        returnOld.SetException(new RouteException(Fault.Tls, "provider_tls"));
                        await pending;
                        Require(form.FixtureCanStart && form.FixtureDiagnostic == diagnostic && form.FixtureNotice == null &&
                            store.Data == saved && store.Writes == 1, "r1_late_failure_cannot_replace_new_session");
                    }
                }
            }, store);
        }

        static Task WakeDuringConsentAndReady()
        {
            var store = new MemoryProfile();
            return OnWindow(async form =>
            {
                form.ShowFixture();
                int probes = 0, launches = 0, confirmations = 0;
                form.ImportFixture(Entry, ConnectionMode.Direct, true);
                form.TestProbe = (request, token) => { probes++; return Task.FromResult(Matched(request.Config)); };
                form.TestVerifyLaunch = () => Task.FromResult(0);
                form.TestStartLaunch = () => launches++;
                form.TestConfirm = (request, review) =>
                {
                    confirmations++;
                    form.ResumeOffUiFixture();
                    form.ResumeOffUiFixture();
                    return ConnectionChoice.Connect;
                };
                await form.DetectFixture();
                Require(confirmations == 1 && probes == 0 && store.Writes == 0 && form.FixtureWakeNotice,
                    "r2_confirm_generation_invalidated");

                form.TestConfirm = (request, review) => ConnectionChoice.Connect;
                await form.DetectFixture();
                Require(probes == 1 && store.Writes == 1 && form.FixtureCanStart, "r2_recheck_after_consent_resume");
                form.ResumeOffUiFixture();
                await form.LaunchFixture();
                Require(launches == 0 && form.FixtureWakeNotice && !form.FixtureHasEvidence,
                    "r2_ready_launch_guard_before_ui_dispatch");
                await form.DetectFixture();
                await form.LaunchFixture();
                Require(probes == 2 && launches == 1, "r2_fresh_launch_allowed");
            }, store);
        }

        static Task WakeDuringProbeAndSave()
        {
            var store = new MemoryProfile();
            return OnWindow(async form =>
            {
                form.ShowFixture();
                form.ImportFixture(Entry, ConnectionMode.Direct, true);
                form.TestConfirm = (request, review) => ConnectionChoice.Connect;
                var entered = new TaskCompletionSource<ConnectionRequest>();
                var deferred = new TaskCompletionSource<ExitResult>();
                int probes = 0;
                CancellationToken probeToken = CancellationToken.None;
                form.TestProbe = (request, token) =>
                {
                    probes++;
                    probeToken = token;
                    entered.SetResult(request);
                    return deferred.Task;
                };
                var pending = form.DetectFixture();
                var original = await entered.Task;
                await form.DetectFixture();
                Require(probes == 1, "r2_repeat_click_keeps_single_probe");
                form.ResumeOffUiFixture();
                Require(probeToken.IsCancellationRequested, "r2_off_ui_cancels_pending_probe");
                deferred.SetResult(Matched(original.Config));
                await pending;
                Require(form.FixtureWakeNotice && store.Writes == 0 && !form.FixtureHasEvidence, "r2_late_probe_cannot_save");

                store.BeforeWrite = form.ResumeOffUiFixture;
                form.TestProbe = (request, token) => { probes++; return Task.FromResult(Matched(request.Config)); };
                await form.DetectFixture();
                Require(probes == 2 && store.Writes == 0 && form.FixtureWakeNotice && !form.FixtureHasEvidence,
                    "r2_power_before_storage_commit");
                store.BeforeWrite = null;
                await form.DetectFixture();
                Require(probes == 3 && store.Writes == 1 && form.FixtureCanStart, "r2_fresh_result_can_save");
            }, store);
        }

        static Task WakeDuringLaunchAndActiveRoute()
        {
            return OnWindow(async form =>
            {
                form.ShowFixture();
                form.ImportFixture(Entry, ConnectionMode.Direct, false);
                form.TestProbe = (request, token) => Task.FromResult(Matched(request.Config));
                form.TestConfirm = (request, review) => ConnectionChoice.Connect;
                await form.DetectFixture();
                var verify = new TaskCompletionSource<bool>();
                int verifications = 0, starts = 0;
                form.TestVerifyLaunch = () => { verifications++; return verify.Task; };
                form.TestStartLaunch = () => starts++;
                var pending = form.LaunchFixture();
                await form.LaunchFixture();
                Require(verifications == 1 && starts == 0, "r2_single_launch_preparation");
                form.ResumeOffUiFixture();
                form.ResumeOffUiFixture();
                verify.SetResult(true);
                await pending;
                Require(verifications == 1 && starts == 0 && form.FixtureWakeNotice && !form.FixtureHasEvidence,
                    "r2_power_during_signature_blocks_actual_start");

                await form.DetectFixture();
                form.TestVerifyLaunch = () => Task.FromResult(0);
                await form.LaunchFixture();
                Require(starts == 1, "r2_recheck_allows_launch_commit");
                form.ActiveResumeFixture();
            });
        }

        static FrontSnapshot Proof(int port, bool changed = false, bool rejected = false)
        {
            var proof = VerifiedService();
            if (changed) proof.Born++;
            return new FrontSnapshot(port, proof, rejected ? FrontVerdict.Rejected : FrontVerdict.Verified, "fixture");
        }

        static async Task AutomaticPathReauthorization()
        {
            // Stable paths use a real local test receiver. No DNS or supplier endpoint is used.
            foreach (string mode in new[] { "appears", "vanishes", "port", "conflict", "process", "rejected",
                "cancel", "close", "edit", "stable", "stable-front" })
            using (var receiver = new Fixture())
            {
                var store = new MemoryProfile();
                await OnWindow(async form =>
                {
                    form.ShowFixture();
                    int notices = 0, discoveries = 0, inspections = 0, probes = 0, dials = 0, bytes = 0, starts = 0;
                    bool afterConsent = false;
                    string fakeSecret = Marker();
                    bool firstFront = new[] {"vanishes", "port", "process", "rejected", "stable-front"}.Contains(mode);
                    form.ImportFixture(Entry, ConnectionMode.Automatic, true);
                    form.TestDiscovery = () =>
                    {
                        Interlocked.Increment(ref discoveries);
                        int port = firstFront ? 7897 : 0;
                        if (afterConsent && mode == "appears") port = 7897;
                        if (afterConsent && mode == "vanishes") port = 0;
                        if (afterConsent && mode == "port") port = 7898;
                        return new FrontDiscovery { Port = port, Conflict = afterConsent && mode == "conflict" };
                    };
                    form.TestInspect = port =>
                    {
                        Interlocked.Increment(ref inspections);
                        return Proof(port, afterConsent && mode == "process", afterConsent && mode == "rejected");
                    };
                    form.TestConfirm = (request, review) =>
                    {
                        notices++;
                        afterConsent = true;
                        if (mode == "cancel") return ConnectionChoice.Cancel;
                        if (mode == "close") return (ConnectionChoice)(-1);
                        if (mode == "edit") form.ImportFixture(Entry, ConnectionMode.Direct, true);
                        return ConnectionChoice.Connect;
                    };
                    form.TestVerifyLaunch = () => Task.FromResult(0);
                    form.TestStartLaunch = () => starts++;
                    form.TestProbe = async (request, token) =>
                    {
                        probes++;
                        using (var client = new TcpClient())
                        {
                            dials++;
                            await receiver.Dial(client, "", 0);
                            await Wire.Connect(client.GetStream(), "test.example", 443, "fixture_user", fakeSecret,
                                "provider_connect_reply", token);
                        }
                        return Matched(request.Config);
                    };
                    bool stable = mode == "stable" || mode == "stable-front";
                    Task server = stable ? receiver.ServeOwned(System.Diagnostics.Process.GetCurrentProcess().Id, async stream =>
                    {
                        var data = await Wire.Header(stream, 1024, None);
                        string auth = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("fixture_user:" + fakeSecret));
                        Require(data.Contains("Proxy-Authorization: Basic " + auth), "r3_positive_auth_bytes");
                        bytes = auth.Length;
                        await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    }, () => { }) : null;
                    await form.DetectFixture();
                    Require(notices == 1, "r3_single_consent");
                    if (stable)
                    {
                        await server;
                        Require(probes == 1 && dials == 1 && bytes > 0 && store.Writes == 1 && form.FixtureCanStart && discoveries == 2 &&
                            inspections == (firstFront ? 2 : 0), "r3_stable_same_path");
                    }
                    else
                    {
                        await form.LaunchFixture();
                        bool cancelled = mode == "cancel" || mode == "close" || mode == "edit";
                        Require(probes == 0 && dials == 0 && bytes == 0 && !receiver.PendingFromThisProcess && store.Writes == 0 && starts == 0 &&
                            !form.FixtureCanStart && discoveries == (cancelled ? 1 : 2), "r3_zero_external_" + mode);
                        if (!cancelled)
                            Require(form.FixtureNotice != null && form.FixtureNotice.Contains("重新选择线路"), "r3_reselect_notice");
                    }
                }, store);
            }
        }
    }

    sealed partial class MainForm
    {
        internal void ShowFixture()
        {
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new System.Drawing.Point(-16000, -16000);
            Show();
        }

        internal void PasteFixture(Func<string> read)
        {
            SelectPage(1);
            Clipboard.FixtureRead = read;
            try { Paste(); }
            finally { Clipboard.FixtureRead = null; }
        }

        internal void AcceptFixture() { SelectPage(1); acceptInputs.PerformClick(); }
        internal void GoHomeFixture() { SelectPage(0); }
        internal void EditHostFixture(string text) { host.Text = text; }
        internal void SetExpectedFixture() { expected.Text = "8.8.4.4"; }
        internal Task LaunchFixture() { return Launch(); }
        internal bool FixtureHasEvidence { get { return verified != null || last != null || measured != null; } }
        internal bool FixtureImportBlocked { get { return importBlocked; } }
        internal bool FixtureClearedHome { get { return !headline.Text.Contains("就绪") && !exitValue.Text.Contains("2/2") && !launch.Enabled; } }
        internal bool FixtureWakeNotice { get { return startup == ResumeNotice; } }
        internal string FixtureDiagnostic { get { return DiagnosticText(); } }
        internal void ToggleIrrelevantFixture()
        {
            remember.Checked = !remember.Checked;
            electron.Checked = !electron.Checked;
            SetSharing(true);
            SetSharing(false);
            SelectPage(1);
            SelectPage(0);
        }

        internal void ResumeOffUiFixture()
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try { OnPower(this, new PowerModeChangedEventArgs(PowerModes.Resume)); }
                catch (Exception error) { failure = error; }
            }) { IsBackground = true };
            thread.Start();
            SelfTest.Require(thread.Join(5000), "r2_worker_event_completed");
            if (failure != null) throw failure;
        }

        internal void ActiveResumeFixture()
        {
            var clock = new FixtureClock();
            var config = new RouteConfig(ProxyKind.Https, "local.example", 443, "", "", 0, "8.8.4.4");
            Func<ExitResult> match = () => new ExitResult(config.Expected, new[] {config.Expected, config.Expected},
                new RouteException[2], clock);
            using (var active = new ManagedRoute(new ConnectionRequest(config, ConnectionMode.Direct, null),
                match(), journal, (route, state) => { }, (route, result) => { }, clock))
            {
                managedWake = Interlocked.Read(ref wakeGeneration);
                managed = active;
                try
                {
                    active.Open();
                    SelfTest.Require(active.Gate.Trigger(), "r2_running_probe_due");
                    var oldRound = active.Gate.TryStart();
                    ResumeOffUiFixture();
                    SelfTest.Require(active.Gate.Status().Mode == RouteMode.Paused && active.Gate.TryStart() == null &&
                        !active.Gate.Apply(oldRound, match()), "r2_running_resume_invalidates_old_round");
                    var first = active.Gate.TryStart();
                    SelfTest.Require(active.Gate.Apply(first, match()) && active.Gate.Status().Mode == RouteMode.Recovering,
                        "r2_one_round_is_not_enough");
                    clock.Millis += 5000;
                    var second = active.Gate.TryStart();
                    SelfTest.Require(active.Gate.Apply(second, match()) && active.Gate.Status().Mode == RouteMode.Running,
                        "r2_two_fresh_rounds_resume");
                    active.Halt(new RouteException(Fault.Authentication, "provider_connect_reply"));
                    ResumeOffUiFixture();
                    SelfTest.Require(active.Gate.Status().Mode == RouteMode.Locked, "r2_wake_keeps_hard_lock");
                }
                finally { managed = null; }
            }
        }
    }
}
