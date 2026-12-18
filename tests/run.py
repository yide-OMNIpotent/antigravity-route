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
    timeout=180,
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
}
expected = {"long_sse_soft_pause_65s"} if options.long_flow else offline
missing = expected - passed
if missing:
    print("Missing checks:", ", ".join(sorted(missing)))
if process.returncode or missing or any(row.startswith("fail|") for row in rows):
    raise SystemExit(1)
