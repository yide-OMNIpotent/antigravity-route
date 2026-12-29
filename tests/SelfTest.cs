using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        static readonly RouteConfig Http = new RouteConfig(ProxyKind.Http, "provider.example", 4128, "fixture_user", "fixture_secret", 0, "8.8.4.4");
        static readonly RouteConfig Socks = new RouteConfig(ProxyKind.Socks5, "provider.example", 1080, "fixture_user", "fixture_secret", 0, "8.8.4.4");
        static readonly CancellationToken None = CancellationToken.None;

        internal static async Task<bool> RunCases(string mode, string report)
        {
            var results = new List<string>();
            var watch = Stopwatch.StartNew();
            await Check(results, "loopback", async () => Require(await Run(true) == "ok", "echo"));
            if (mode == "--long-flow")
            {
                await Check(results, "long_sse_soft_pause_65s", () => SoftPauseLiveRelay(65000), 85000);
            }
            else if (mode == "--offline")
            {
                await Check(results, "handshake_reply_stages", HandshakeReplyStages);
                await Check(results, "official_process_lineage", () => Sync(OfficialProcessLineage));
                await Check(results, "front_identity_and_discovery", FrontIdentityCases);
                await Check(results, "paste_and_structured_redaction", () => Sync(ImportAndDiagnostics));
                await Check(results, "winforms_import_and_invalidation", UiImport);
                await Check(results, "production_front_tls_dual_exit", FrontProductionPath);
                await Check(results, "front_changed_and_407_stop", FrontStopsBeforeWriting);
                await Check(results, "http_auth_and_payload", HttpPayload);
                await Check(results, "http_407_single_attempt", Http407);
                await Check(results, "socks_auth", SocksAuth);
                await Check(results, "socks_refuses_downgrade", SocksReject);
                await Check(results, "certificate_reject", InvalidCertificate);
                await Check(results, "clash_connect_layer", FrontConnect);
                await Check(results, "unrelated_listener_refused", WrongFrontOwner);
                await Check(results, "disconnect_retry_once", Retry);
                await Check(results, "connection_cancelled", Cancelled);
                await Check(results, "winsock_codes", () => Sync(Winsock));
                await Check(results, "exit_decisions_and_recovery", () => Sync(ExitDecisions));
                await Check(results, "pause_safety_and_scheduling", () => Sync(SafetyAndScheduling));
                await Check(results, "pause_live_relay", SoftPauseLiveRelay);
                await Check(results, "pause_precommit", PauseBeforeCommit);
                await Check(results, "pause_service_classification", () => Sync(ServicePause));
                await Check(results, "journal_pressure_and_ring", () => Sync(() => JournalPressure(results)));
                await Check(results, "relay_owner_deny_pause_stop", Relay);
                await Check(results, "service_attempt_and_redaction", () => Sync(LogFields));
                await Check(results, "dpapi_and_masking", () => Sync(ProtectedConfig));
                await Check(results, "consent_blocks_http_socks_dial", ConsentOnWire);
                await Check(results, "automatic_mode_restart_and_current", AutomaticAndCurrent);
                await Check(results, "fixed_front_conflict_and_epoch", FixedAndPinned);
                await Check(results, "forget_cancels_late_save", ForgetAndLateSave);
                await Check(results, "session_export_and_share_masking", PrivacyExport);
                await Check(results, "r1_failed_import_blocks_old_route", ImportFailure);
                await Check(results, "r1_failed_import_invalidates_late_results", ImportLateResults);
                await Check(results, "r2_resume_during_consent_and_ready", WakeDuringConsentAndReady);
                await Check(results, "r2_resume_during_probe_and_save", WakeDuringProbeAndSave);
                await Check(results, "r2_resume_during_launch_and_transfer", WakeDuringLaunchAndActiveRoute);
                await Check(results, "r3_recheck_automatic_after_consent", AutomaticPathReauthorization);
                await Check(results, "d01_diagnostics_preserve_relay_policy", DiagPolicy);
                await Check(results, "d02_web_owner_attribution", DiagOwner);
                await Check(results, "d03_periodic_background_and_exit", DiagPeriodic);
                await Check(results, "d04_exact_wechat_and_resource_targets", DiagTarget);
                await Check(results, "d05_web_window_epochs", DiagEpochs);
                await Check(results, "d06_bounded_observation_under_burst", () => DiagBurst(results));
                await Check(results, "d07_web_preview_and_export_privacy", DiagPrivacy);
                await Check(results, "d08_web_history_session_isolation", DiagSession);
                await Check(results, "w01_reading_opt_in_and_protocol", W01ModeAndProtocol);
                await Check(results, "w02_fixed_isp_core_matrix", W02CoreMatrix);
                await Check(results, "w03_reading_tunnel_half_close", W03HalfClose);
                await Check(results, "w04_reading_credential_isolation", W04Secrets);
                await Check(results, "w05_reading_process_authorization", W05Owners);
                await Check(results, "w06_strict_connect_targets", W06Headers);
                await Check(results, "w07_current_verified_front_only", W07BoundFront);
                await Check(results, "w08_reading_fault_isolation", W08FaultIsolation);
                await Check(results, "w09_revoke_pending_connections", W09Leases);
                await Check(results, "w10_independent_exit_evidence", W10ExitIsolation);
                await Check(results, "w11_reading_diagnostics_isolation", W11WebEvidence);
                await Check(results, "w12_new_connect_policy", W12NewTargets);
                await Check(results, "w13_prior_route_protections", W13Protection);
                await Check(results, "w14_reading_capacity_core_reserve", () => W14Quotas(results));
                await Check(results, "w15_relay_cleanup_across_sessions", W15Release);
                await Check(results, "c01_strict_and_wechat_ncbi_denied", C01Strict);
                await Check(results, "c02_session_intent_and_ui", C02Options);
                await Check(results, "c03_ncbi_duplex_targets", C03Ncbi);
                await Check(results, "c04_generic_redirect_targets", C04Redirects);
                await Check(results, "c05_core_matrix_four_modes", C05Core);
                await Check(results, "c06_reserved_and_probe_isolation", C06Reserved);
                await Check(results, "c07_verified_desktop_only", C07Owners);
                await Check(results, "c08_connect_authority_validation", C08Authority);
                await Check(results, "c09_independent_wechat_browser", C09Independent);
                await Check(results, "c10_pinned_listener_and_peer", C10Front);
                await Check(results, "c11_shared_front_credential_isolation", C11Credentials);
                await Check(results, "c12_front_errors_do_not_lock_core", C12Failures);
                await Check(results, "c13_browser_revoke_and_committed_flow", C13Revoke);
                await Check(results, "c14_wake_expiry_and_recovery", C14Wake);
                await Check(results, "c15_bounded_web_capacity_and_core_benchmark", () => C15Capacity(results), 65000);
                await Check(results, "c16_binary_half_close_and_new_targets", C16Payload);
                await Check(results, "c17_relative_stage_statistics", () => Sync(C17Timing));
                await Check(results, "c18_web_privacy_and_session_reset", C18Privacy);
                await Check(results, "c19_launch_isolation_and_electron", () => Sync(C19Launch));
                await Check(results, "n01_process_rows_match_wmi", () => Sync(N01ProcessRows));
                await Check(results, "n02_service_rows_match_wmi", () => Sync(N02ServiceRows));
                await Check(results, "n03_identity_queries_under_load", () => N03IdentityLoad(results));
                await Check(results, "n04_full_web_cap_recycles_idle", N04Recycle);
                await Check(results, "n05_conclusion_per_group", () => Sync(N05Conclusions));
                await Check(results, "n06_unfinished_is_not_a_gap", () => Sync(N06Pending));
                await Check(results, "n07_first_connection_is_earliest", () => Sync(N07FirstArrival));
                await Check(results, "n08_electron_proxy_default", N08ElectronDefault);
                await Check(results, "n09_bypass_message", () => Sync(N09BypassMessage));
                await Check(results, "n10_refused_request_costs_no_tunnel", N10RefusedRequests);
                await Check(results, "n11_fresh_tunnel_is_not_idle", N11FreshTunnel);
                await Check(results, "n12_core_reserve_survives_web_burst", N12CoreReserve);
                await Check(results, "n13_unassociated_client_does_not_lock", () => Sync(N13UnassociatedClient));
                await Check(results, "n14_unreadable_client_does_not_stop_the_check", () => Sync(N14UnreadableClient));
                await Check(results, "n15_one_matching_source_keeps_the_route", () => Sync(N15OneSource));
                await Check(results, "n16_evidence_counts_from_the_match", () => Sync(N16EvidenceTime));
                await Check(results, "n17_probe_survives_dropped_connections", N17ProbeRetries);
                await Check(results, "n18_core_tunnel_survives_drops", N18DialRetries);
                await Check(results, "n19_new_request_waits_for_recovery", N19HeldRequests);
                await Check(results, "n20_pause_restarts_unanswered_request", N20CutShort);
            }
            else return false;

            if (report != null)
            {
                results.Add("info|duration_ms|" + watch.ElapsedMilliseconds);
                using (var stream = new FileStream(report, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    foreach (string result in results) writer.WriteLine(result);
            }
            return results.All(r => !r.StartsWith("fail|", StringComparison.Ordinal));
        }

        static async Task Check(List<string> results, string name, Func<Task> action, int limit = 25000)
        {
            try
            {
                var task = action();
                if (await Task.WhenAny(task, Task.Delay(limit)) != task) throw new RouteException(Fault.Timeout, "test");
                await task;
                results.Add("pass|" + name);
            }
            catch (RouteException e) { results.Add("fail|" + name + "|" + e.Fault + "/" + e.Stage + "/" + e.Code); }
            catch (Exception e) { results.Add("fail|" + name + "|" + e.GetType().Name); }
        }

        static Task Sync(Action action) { action(); return Task.FromResult(0); }

        internal static void Require(bool yes, string stage)
        { if (!yes) throw new RouteException(Fault.Protocol, stage); }

        static async Task Expect(Fault fault, Func<Task> action)
        {
            try { await action(); }
            catch (RouteException e) { Require(e.Fault == fault, "unexpected_" + e.Fault); return; }
            throw new RouteException(Fault.Protocol, "expected_" + fault);
        }

        sealed class Fixture : IDisposable
        {
            readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            internal int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
            internal bool Pending { get { return listener.Pending(); } }
            internal bool PendingFromThisProcess
            {
                get
                {
                    if (!listener.Pending()) return false;
                    int owner = Process.GetCurrentProcess().Id;
                    return TcpTable.Rows(false).Any(row => row.Pid == owner && row.RemotePort == Port &&
                        row.Local.Equals(IPAddress.Loopback) && row.Remote.Equals(IPAddress.Loopback));
                }
            }
            internal Fixture() { listener.Start(); }
            internal Task Dial(TcpClient c, string host, int port) { return c.ConnectAsync(IPAddress.Loopback, Port); }
            internal async Task Serve(Func<Stream, Task> server)
            {
                using (var peer = await listener.AcceptTcpClientAsync()) await server(peer.GetStream());
            }
            internal async Task ServeOwned(int process, Func<Stream, Task> server, Action rejected)
            {
                while (true)
                {
                    using (var peer = await listener.AcceptTcpClientAsync().ConfigureAwait(false))
                    {
                        var local = (IPEndPoint)peer.Client.LocalEndPoint;
                        var remote = (IPEndPoint)peer.Client.RemoteEndPoint;
                        int owner = 0;
                        for (int attempt = 0; attempt < 5 && owner == 0; attempt++)
                        {
                            owner = TcpTable.Owner(remote, local);
                            if (owner == 0) await Task.Delay(30).ConfigureAwait(false);
                        }
                        if (owner == process)
                        {
                            await server(peer.GetStream()).ConfigureAwait(false);
                            return;
                        }
                        rejected();
                    }
                }
            }
            public void Dispose() { listener.Stop(); }
        }

        static async Task HttpPayload()
        {
            using (var service = new Fixture())
            {
                var server = service.Serve(async stream =>
                {
                    string head = await Wire.Header(stream, 8192, None);
                    Require(head.StartsWith("CONNECT test.example:443 HTTP/1.1\r\n", StringComparison.Ordinal), "target");
                    string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture_user:fixture_secret"));
                    Require(head.Contains("Proxy-Authorization: Basic " + auth + "\r\n"), "basic");
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\nx", None);
                    Require((await Wire.Read(stream, 1, None))[0] == 42, "body");
                });
                using (var tunnel = await new Upstream(Http, service.Dial).OpenTunnelAsync("test.example", 443, None))
                {
                    Require((await Wire.Read(tunnel.Stream, 1, None))[0] == 'x', "buffered");
                    await Wire.Write(tunnel.Stream, new byte[] { 42 }, None);
                }
                await server;
            }
        }

        static async Task Http407()
        {
            int attempts = 0;
            using (var service = new Fixture())
            {
                var server = service.Serve(async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    await Wire.Write(stream, "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n", None);
                });
                var provider = new Upstream(Http, (c, h, p) => { attempts++; return service.Dial(c, h, p); });
                await Expect(Fault.Authentication, () => provider.OpenTunnelAsync("test.example", 443, None, true));
                await server;
                Require(attempts == 1, "attempts");
            }
        }

        static async Task SocksAuth()
        {
            using (var service = new Fixture())
            {
                var server = service.Serve(async stream =>
                {
                    Require((await Wire.Read(stream, 3, None)).SequenceEqual(new byte[] { 5, 1, 2 }), "socks_greeting");
                    await Wire.Write(stream, new byte[] { 5, 2 }, None);
                    var auth = await Wire.Read(stream, 2, None);
                    Require(auth[0] == 1 && Encoding.ASCII.GetString(await Wire.Read(stream, auth[1], None)) == "fixture_user", "socks_user");
                    int length = (await Wire.Read(stream, 1, None))[0];
                    Require(Encoding.ASCII.GetString(await Wire.Read(stream, length, None)) == "fixture_secret", "socks_secret");
                    await Wire.Write(stream, new byte[] { 1, 0 }, None);
                    var request = await Wire.Read(stream, 5, None);
                    Require(request.Take(4).SequenceEqual(new byte[] { 5, 1, 0, 3 }), "socks_request");
                    Require(Encoding.ASCII.GetString(await Wire.Read(stream, request[4], None)) == "test.example", "socks_dns");
                    Require((await Wire.Read(stream, 2, None)).SequenceEqual(new byte[] { 1, 187 }), "socks_port");
                    await Wire.Write(stream, new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0, 42 }, None);
                });
                using (var tunnel = await new Upstream(Socks, service.Dial).OpenTunnelAsync("test.example", 443, None))
                    Require((await Wire.Read(tunnel.Stream, 1, None))[0] == 42, "socks_payload");
                await server;
            }
        }

        static async Task SocksReject()
        {
            using (var service = new Fixture())
            {
                var server = service.Serve(async stream =>
                {
                    await Wire.Read(stream, 3, None);
                    await Wire.Write(stream, new byte[] { 5, 0 }, None);
                    Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "no_credentials");
                });
                await Expect(Fault.Authentication, () => new Upstream(Socks, service.Dial).OpenTunnelAsync("test.example", 443, None));
                await server;
            }
        }

        static async Task InvalidCertificate()
        {
            using (var rsa = RSA.Create())
            using (var service = new Fixture())
            {
                rsa.KeySize = 2048;
                var request = new CertificateRequest("CN=wrong.fixture.example", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(15)))
                using (var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx), (string)null, X509KeyStorageFlags.UserKeySet))
                {
                    var server = service.Serve(async stream =>
                    {
                        using (var ssl = new SslStream(stream))
                        {
                            try
                            {
                                await ssl.AuthenticateAsServerAsync(certificate, false, System.Security.Authentication.SslProtocols.Tls12, false);
                                int read = await ssl.ReadAsync(new byte[1], 0, 1);
                                Require(read == 0, "credentials_before_tls");
                            }
                            catch (IOException) { }
                            catch (System.Security.Authentication.AuthenticationException) { }
                        }
                    });
                    var cfg = new RouteConfig(ProxyKind.Https, "provider.example", 443, "fixture_user", "fixture_secret", 0, "");
                    int attempts = 0;
                    var upstream = new Upstream(cfg, (client, host, port) =>
                    {
                        attempts++;
                        return service.Dial(client, host, port);
                    });
                    await Expect(Fault.Tls, () => upstream.OpenTunnelAsync("test.example", 443, None, true));
                    await server;
                    Require(attempts == 1 && !service.PendingFromThisProcess, "tls_failure_no_downgrade");
                }
            }
        }

        static async Task FrontConnect()
        {
            using (var service = new Fixture())
            using (var client = new TcpClient())
            {
                var server = service.Serve(async stream =>
                {
                    var first = await Wire.Header(stream, 8192, None);
                    Require(first.StartsWith("CONNECT provider.example:4128 HTTP/1.1") && !first.Contains("Proxy-Authorization"), "front_credentials");
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    var second = await Wire.Header(stream, 8192, None);
                    Require(second.StartsWith("CONNECT test.example:443 HTTP/1.1") && second.Contains("Proxy-Authorization"), "supplier_credentials");
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                });
                await service.Dial(client, "", 0);
                var wire = client.GetStream();
                await Wire.Connect(wire, "provider.example", 4128, "", "", "front_connect", None);
                await Wire.Connect(wire, "test.example", 443, Http.User, Http.Password, "provider_handshake", None);
                await server;
            }
        }

        static async Task WrongFrontOwner()
        {
            using (var fixture = new Fixture())
            {
                var cfg = new RouteConfig(ProxyKind.Http, "provider.example", 4128, Http.User, Http.Password, fixture.Port, "");
                await Expect(Fault.FrontOwner, () => new Upstream(cfg).OpenTunnelAsync("test.example", 443, None));
            }
        }

        static async Task Retry()
        {
            using (var service = new Fixture())
            {
                var server = service.Serve(async stream => { await Wire.Header(stream, 8192, None); });
                await Expect(Fault.Io, () => new Upstream(Http, service.Dial).OpenTunnelAsync("test.example", 443, None));
                await server;
                var serveAgain = Task.Run(async () =>
                {
                    await service.Serve(async stream => { await Wire.Header(stream, 8192, None); });
                    await service.Serve(async stream =>
                    {
                        await Wire.Header(stream, 8192, None);
                        await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    });
                });
                int attempts = 0;
                var provider = new Upstream(Http, (c, h, p) => { attempts++; return service.Dial(c, h, p); });
                using (await provider.OpenTunnelAsync("test.example", 443, None, true))
                { Require(attempts == 2, "retry_count"); }
                await serveAgain;
            }
        }

        static async Task Cancelled()
        {
            using (var service = new Fixture())
            using (var token = new CancellationTokenSource(250))
            {
                var server = service.Serve(async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "closed_on_cancel");
                });
                bool cancelled = false;
                try { using (await new Upstream(Http, service.Dial).OpenTunnelAsync("test.example", 443, token.Token)) { } }
                catch (OperationCanceledException) { cancelled = true; }
                Require(cancelled, "expected_cancel");
                await server;
            }
        }

        static void Winsock()
        {
            foreach (var input in new[] { 10013, 10061, 10060 })
            {
                var seen = Wire.Error(new SocketException(input), "fixture", None, None) as RouteException;
                Require(seen != null && seen.Code == input, "winerror");
                Require(seen.Fault == (input == 10013 ? Fault.Permission : input == 10061 ? Fault.Refused : Fault.Timeout), "category");
            }
        }

        static void ExitDecisions()
        {
            var ok = IPAddress.Parse("8.8.4.4");
            var other = IPAddress.Parse("1.0.0.1");
            var v6 = IPAddress.Parse("2606:4700:4700::1111");
            Func<IPAddress, IPAddress, ExitResult> measure = (a, b) => new ExitResult(ok, new[] { a, b }, new RouteException[2]);
            Require(measure(ok, null).State == ExitState.Insufficient, "one_source");
            Require(measure(ok, other).HardFailure, "mismatch");
            Require(measure(ok, v6).State == ExitState.Family, "address_family");
            Require(ExitMonitor.ParseAddress("8.8.4.4\n").Equals(ok), "exit_format");
            TimingAndRecovery();
        }

        static async Task Relay()
        {
            bool allowed = false;
            int pid = Process.GetCurrentProcess().Id;
            using (var service = new Fixture())
            using (var relay = new ConnectRelay(new Upstream(Http, service.Dial), p => p == pid && allowed ? "test" : null,
                (role, target, state, code) => { }, e => { }))
            {
                Require((await RelayRequest(relay, "127.0.0.1")).Contains("403"), "private_rejected");
                Require((await RelayRequest(relay, "api.ipify.org")).Contains("403"), "probe_domain_rejected");
                Require((await RelayRequest(relay, "aicode.googleapis.com")).Contains("403"), "unknown_owner");
                allowed = true;
                Require((await RelayRequest(relay, "aicode.googleapis.com")).Contains("503 Antigravity Route Paused"), "unverified_gate");
                relay.Gate(true, false);
                var server = service.Serve(async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    await Wire.Write(stream, "HTTP/1.1 200 OK\r\n\r\n", None);
                    Require((await Wire.Read(stream, 1, None))[0] == 42, "relay_upload");
                    Require(await stream.ReadAsync(new byte[1], 0, 1) == 0, "relay_half_close");
                    await Wire.Write(stream, new byte[] { 43 }, None);
                });
                using (var client = new TcpClient())
                {
                    await client.ConnectAsync(IPAddress.Loopback, relay.Port);
                    var wire = client.GetStream();
                    await Wire.Write(wire, "CONNECT aicode.googleapis.com:443 HTTP/1.1\r\n\r\n", None);
                    Require((await Wire.Header(wire, 8192, None)).Contains("200"), "relay_open");
                    await Wire.Write(wire, new byte[] { 42 }, None);
                    client.Client.Shutdown(SocketShutdown.Send);
                    Require((await Wire.Read(wire, 1, None))[0] == 43, "relay_download_after_half_close");
                }
                await server;
                relay.Dispose();
                await relay.Completed;
                Require(!TcpTable.Rows().Any(r => r.State == 2 && r.LocalPort == relay.Port), "listener_cleanup");
            }
        }

        static async Task<string> RelayRequest(ConnectRelay relay, string host)
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, relay.Port);
                var wire = client.GetStream();
                await Wire.Write(wire, "CONNECT " + host + ":443 HTTP/1.1\r\n\r\n", None);
                return await Wire.Header(wire, 8192, None);
            }
        }

        static void LogFields()
        {
            var log = new ServiceLog(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            DateTime now = DateTime.Now;
            string prefix = now.ToString("yyyy-MM-dd HH:mm:ss") + " ";
            log.Parse(now.AddMinutes(-10).ToString("yyyy-MM-dd HH:mm:ss") + " outcome=success valid=true", now);
            Require(log.Snapshot().Length == 0, "old_log");
            log.Parse(prefix + "callback_received attempt=tt1 https://login.example/?code=fixture_token", now);
            log.Parse(prefix + "code_exchanged attempt=tt1", now);
            log.Parse(prefix + "outcome=failure attempt=tt1 EOF", now);
            Require(!log.Summary().Contains("本轮有效"), "exchange_is_not_success");
            log.Parse(prefix + "outcome=success valid=true attempt=tt1", now);
            log.Parse(prefix + "loadCodeAssist enterprise EOF attempt=tt1", now);
            log.Parse(prefix + "generateContent HTTP 400 FAILED_PRECONDITION", now);
            log.Parse(prefix + "HTTP 403 Detected location: XX", now);
            string result = log.Summary();
            Require(result.Contains("本轮有效") && result.Contains("企业套餐支路") && result.Contains("FAILED_PRECONDITION") &&
                result.Contains("配置服务"), "separate_diagnostics");
            Require(!log.Snapshot().Contains("fixture_token") && !log.Snapshot().Contains("login.example"), "redaction");
        }

        static void ProtectedConfig()
        {
            var encoded = ProfileStore.Build(new SavedRoute(Http, ConnectionMode.Direct));
            Require(!Encoding.UTF8.GetString(encoded).Contains("fixture_secret"), "encrypted");
            var roundtrip = ProfileStore.Decode(encoded).Config;
            Require(roundtrip.Identity == Http.Identity && roundtrip.Password == Http.Password && roundtrip.Expected.Equals(Http.Expected), "profile_compatible");
            Require(ExitResult.Mask(Http.Expected) == "8.8.*.*", "masked");
        }
    }
}
