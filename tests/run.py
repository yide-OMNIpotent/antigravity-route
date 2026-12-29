from argparse import ArgumentParser
from pathlib import Path
from subprocess import run
from tempfile import mkdtemp

parser = ArgumentParser()
parser.add_argument("--binary", type=Path, required=True)
parser.add_argument("--long-flow", action="store_true")
options = parser.parse_args()
mode = "--long-flow" if options.long_flow else "--offline"
folder = Path(mkdtemp(prefix="AntigravityRoute-QA-测试 "))
report = folder / "self-test.txt"

process = run(
    [str(options.binary.resolve(strict=True)), "--self-test", mode, "--report", str(report)],
    cwd=folder,
    timeout=300,
    check=False,
)
if not report.exists():
    raise SystemExit(f"Self-test report missing; exit code {process.returncode}")
rows = report.read_text(encoding="utf-8").splitlines()
print("\n".join(rows))
passed = {row.removeprefix("pass|") for row in rows if row.startswith("pass|")}

offline = {
    "loopback", "http_auth_and_payload", "http_407_single_attempt", "socks_auth",
    "socks_refuses_downgrade", "certificate_reject", "clash_connect_layer",
    "unrelated_listener_refused", "disconnect_retry_once", "connection_cancelled",
    "winsock_codes", "exit_decisions_and_recovery", "relay_owner_deny_pause_stop",
    "service_attempt_and_redaction", "dpapi_and_masking",
    "handshake_reply_stages", "official_process_lineage", "front_identity_and_discovery", "paste_and_structured_redaction",
    "pause_safety_and_scheduling", "pause_live_relay", "pause_precommit", "pause_service_classification", "journal_pressure_and_ring",
    "winforms_import_and_invalidation", "production_front_tls_dual_exit", "front_changed_and_407_stop",
    "consent_blocks_http_socks_dial", "automatic_mode_restart_and_current",
    "fixed_front_conflict_and_epoch", "forget_cancels_late_save", "session_export_and_share_masking",
    "r1_failed_import_blocks_old_route", "r1_failed_import_invalidates_late_results",
    "r2_resume_during_consent_and_ready", "r2_resume_during_probe_and_save", "r2_resume_during_launch_and_transfer",
    "r3_recheck_automatic_after_consent",
    "d01_diagnostics_preserve_relay_policy", "d02_web_owner_attribution", "d03_periodic_background_and_exit",
    "d04_exact_wechat_and_resource_targets", "d05_web_window_epochs", "d06_bounded_observation_under_burst",
    "d07_web_preview_and_export_privacy", "d08_web_history_session_isolation",
    "w01_reading_opt_in_and_protocol",
    "w02_fixed_isp_core_matrix",
    "w03_reading_tunnel_half_close",
    "w04_reading_credential_isolation",
    "w05_reading_process_authorization",
    "w06_strict_connect_targets",
    "w07_current_verified_front_only",
    "w08_reading_fault_isolation",
    "w09_revoke_pending_connections",
    "w10_independent_exit_evidence",
    "w11_reading_diagnostics_isolation",
    "w12_new_connect_policy",
    "w13_prior_route_protections",
    "w14_reading_capacity_core_reserve",
    "w15_relay_cleanup_across_sessions",
    "c01_strict_and_wechat_ncbi_denied",
    "c02_session_intent_and_ui",
    "c03_ncbi_duplex_targets",
    "c04_generic_redirect_targets",
    "c05_core_matrix_four_modes",
    "c06_reserved_and_probe_isolation",
    "c07_verified_desktop_only",
    "c08_connect_authority_validation",
    "c09_independent_wechat_browser",
    "c10_pinned_listener_and_peer",
    "c11_shared_front_credential_isolation",
    "c12_front_errors_do_not_lock_core",
    "c13_browser_revoke_and_committed_flow",
    "c14_wake_expiry_and_recovery",
    "c15_bounded_web_capacity_and_core_benchmark",
    "c16_binary_half_close_and_new_targets",
    "c17_relative_stage_statistics",
    "c18_web_privacy_and_session_reset",
    "c19_launch_isolation_and_electron",
    "n01_process_rows_match_wmi",
    "n02_service_rows_match_wmi",
    "n03_identity_queries_under_load",
    "n04_full_web_cap_recycles_idle",
    "n05_conclusion_per_group",
    "n06_unfinished_is_not_a_gap",
    "n07_first_connection_is_earliest",
    "n08_electron_proxy_default",
    "n09_bypass_message",
    "n10_refused_request_costs_no_tunnel",
    "n11_fresh_tunnel_is_not_idle",
    "n12_core_reserve_survives_web_burst",
    "n13_unassociated_client_does_not_lock",
    "n14_unreadable_client_does_not_stop_the_check",
    "n15_one_matching_source_keeps_the_route",
    "n16_evidence_counts_from_the_match",
    "n17_probe_survives_dropped_connections",
    "n18_core_tunnel_survives_drops",
    "n19_new_request_waits_for_recovery",
    "n20_pause_restarts_unanswered_request",
}
expected = {"long_sse_soft_pause_65s"} if options.long_flow else offline
missing = expected - passed
if missing:
    print("Missing checks:", ", ".join(sorted(missing)))
if process.returncode or missing or any(row.startswith("fail|") for row in rows):
    raise SystemExit(1)
