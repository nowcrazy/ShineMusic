"""Loopback-only recovery regression tests; requires Windows PowerShell 5.1 and Python 3.

Run from any directory: python scripts/Test-RecoverFailedSourceDownloads.py
All generated files live under PI_SCRATCH_DIR, --temp-directory, or the system temp
folder, and are removed on exit. No service credentials or production API are used.
"""

import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import unittest
import uuid
from collections import deque
from contextlib import contextmanager
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


STAMP = "2026-12-05T01:00:00.0000000Z"
SENSITIVE_HOST = "sensitive.invalid"
TOKEN = "recovery_fake_admin_" + uuid.uuid4().hex
SCRIPT = Path(__file__).resolve().with_name("Recover-FailedSourceDownloads.ps1")
POWERSHELL = Path(os.environ.get("SystemRoot", r"C:\Windows")) / (
    "System32/WindowsPowerShell/v1.0/powershell.exe"
)
TEMP_ROOT = None
CONFIG_HASH = hashlib.sha256(b"loopback-effective-config").hexdigest()
RUNTIME_HASH = hashlib.sha256(b"loopback-deployed-artifact").hexdigest()


def utc_stamp(value):
    return value.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


def event(status=None, code="resolver_http_error", candidate_count=0, resolver_id=None):
    result = dict(stage="official_resolver", code=code, httpStatus=status,
                candidateCount=candidate_count,
                body=TOKEN, headers={"Authorization": "Bearer " + TOKEN},
                url="https://" + SENSITIVE_HOST + "/signed?token=" + TOKEN)
    if resolver_id is not None:
        result["resolverId"] = resolver_id
    return result


def attempt(status=503, reason="official_empty_url", events=None):
    return dict(provider="netease", attemptIndex=-1, errorCode="source_unavailable",
                reasonCode=reason, stage="resolve", fallbackDiscoveryOutcome="no_match",
                message=TOKEN + " https://" + SENSITIVE_HOST,
                diagnostics=dict(resolution=[event(status)] if events is None else events,
                                 responseBody=TOKEN))


class FakeApi:
    def __init__(self):
        self.ids = [str(uuid.uuid4()) for _ in range(3)]
        self.calls = []
        self.errors = []
        self.submitted = set()
        self.reply = {}
        self.followups = {}
        self.current = {}
        self.lock = threading.Lock()
        self.http_get = {}
        self.http_post = {}
        self.drop_after_post = set()
        self.before_post = None
        self.version = 0
        self.post_bodies = {}
        self.candidates = {}
        self.imports = {}
        self.import_calls = []
        self.http_import = {}
        self.before_get = None
        for task_id in self.ids:
            self.current[task_id] = dict(
                id=task_id, status="failed", provider="netease",
                errorCode="source_unavailable", errorMessage=TOKEN,
                autoRetryCount=0, importItemId=None, createdAtUtc=STAMP,
                updatedAtUtc=STAMP, attemptErrors=[attempt()],
                sourcePageUrl="https://" + SENSITIVE_HOST + "/" + TOKEN)
            self.plan(task_id, self.snapshot(task_id, "completed"))

    def snapshot(self, task_id, status, error=None, count=0, attempts=None):
        self.version += 1
        stamp = datetime(2026, 12, 5, 1, tzinfo=timezone.utc) + timedelta(seconds=self.version)
        return dict(id=task_id, status=status, provider="netease", errorCode=error,
                    autoRetryCount=count, importItemId=None, createdAtUtc=STAMP,
                    updatedAtUtc=stamp.strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
                    attemptErrors=[] if attempts is None else attempts,
                    errorMessage=TOKEN, coverUrl="https://" + SENSITIVE_HOST)

    def plan(self, task_id, reply, followups=()):
        self.reply[task_id] = reply
        self.followups[task_id] = deque(followups)

    def post_ids(self):
        return [task_id for method, task_id in self.calls if method == "POST"]


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_args):
        pass

    def do_GET(self):
        self.handle_api(False)

    def do_POST(self):
        self.handle_api(True)

    def handle_api(self, post):
        api = self.server.api
        if self.headers.get("Authorization") != "Bearer " + TOKEN:
            self.send_error(401)
            return
        import_prefix = "/api/v1/admin/library/import-items/"
        if not post and self.path.startswith(import_prefix):
            item_id = self.path[len(import_prefix):]
            with api.lock:
                api.import_calls.append(item_id)
                if item_id in api.http_import:
                    self.send_error(api.http_import[item_id])
                    return
                if item_id not in api.imports:
                    self.send_error(404)
                    return
                payload = json.dumps(api.imports[item_id]).encode("utf-8")
            self.write_payload(payload)
            return
        prefix = "/api/v1/admin/source-downloads/tasks/"
        suffix = "/retry" if post else ""
        task_id = self.path[len(prefix):]
        if suffix and task_id.endswith(suffix):
            task_id = task_id[:-len(suffix)]
        expected = prefix + task_id + suffix
        if self.path != expected or task_id not in api.ids:
            self.send_error(404)
            return
        body = None
        if post:
            raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
            if raw:
                try:
                    body = json.loads(raw)
                except (ValueError, UnicodeError):
                    api.errors.append("invalid_retry_json")
                    self.send_error(400)
                    return
        with api.lock:
            api.calls.append(("POST" if post else "GET", task_id))
            if not post and api.before_get is not None:
                api.before_get(task_id)
            status = (api.http_post if post else api.http_get).get(task_id)
            if post:
                api.post_bodies[task_id] = body
            if status:
                self.send_error(status)
                return
            if post:
                if task_id in api.submitted:
                    api.errors.append("duplicate_post")
                    self.send_error(409)
                    return
                if api.before_post is not None:
                    try:
                        api.before_post(task_id)
                    except Exception:
                        api.errors.append("post_evidence_check_failed")
                        self.send_error(500)
                        return
                if task_id in api.candidates:
                    if (not isinstance(body, dict) or set(body) != {"expectedUpdatedAtUtc", "candidate"}
                            or body["candidate"] != api.candidates[task_id]):
                        api.errors.append("candidate_contract_mismatch")
                        self.send_error(400)
                        return
                    expected_stamp = api.current[task_id]["updatedAtUtc"].replace("+00:00", "Z")
                    if not expected_stamp.endswith("Z"):
                        expected_stamp += "Z"
                    if body["expectedUpdatedAtUtc"] != expected_stamp:
                        self.send_error(409)
                        return
                elif body is not None:
                    api.errors.append("legacy_retry_body_changed")
                    self.send_error(400)
                    return
                api.submitted.add(task_id)
                api.current[task_id] = api.reply[task_id]
            elif task_id in api.submitted and api.followups[task_id]:
                api.current[task_id] = api.followups[task_id].popleft()
            if post and task_id in api.drop_after_post:
                self.close_connection = True
                return
            payload = json.dumps(api.current[task_id]).encode("utf-8")
        self.write_payload(payload)

    def write_payload(self, payload):
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


class Server(ThreadingHTTPServer):
    daemon_threads = True

    def handle_error(self, _request, _client_address):
        # Never let a handler traceback render HTTP payloads or the fake credential.
        self.api.errors.append("handler_failure")


class Case:
    def __init__(self, root):
        self.folder = Path(root) / uuid.uuid4().hex
        self.folder.mkdir()
        self.api = FakeApi()
        self.server = Server(("127.0.0.1", 0), Handler)
        self.server.api = self.api
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.manifest = self.folder / "manifest.json"
        self.state_path = self.folder / "state.json"
        self.last_output = ""
        self.manifest.write_text(json.dumps(dict(tasks=[
            dict(id=task_id, updatedAtUtc=STAMP, category="resolver_503") for task_id in self.api.ids
        ])), encoding="utf-8")

    def close(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)

    def state(self):
        return json.loads(self.state_path.read_text(encoding="utf-8-sig"))

    def health(self, age_seconds=0):
        now = datetime.now(timezone.utc) - timedelta(seconds=age_seconds)
        target = "http://127.0.0.1:" + str(self.server.server_port) + "/api/v1/admin/source-downloads/tasks"
        target_hash = hashlib.sha256(target.encode("utf-8")).hexdigest()
        manifest = json.loads(self.manifest.read_text(encoding="utf-8"))
        canonical = "\n".join(sorted(item["id"] + "|" + item["updatedAtUtc"] for item in manifest["tasks"]))
        return dict(
            schemaVersion=1, probeKind="source-download-recovery-health", targetHash=target_hash,
            manifestHash=hashlib.sha256(canonical.encode("utf-8")).hexdigest(),
            manifestSha256=hashlib.sha256(self.manifest.read_bytes()).hexdigest(),
            configurationHash=CONFIG_HASH, runtimeArtifactHash=RUNTIME_HASH, generatedAtUtc=utc_stamp(now),
            rounds=[dict(
                round=index + 1, startedAtUtc=utc_stamp(now - timedelta(seconds=20 - index * 10)),
                completedAtUtc=utc_stamp(now - timedelta(seconds=15 - index * 10)),
                samples=[dict(taskId=task_id, prior503=True, provider="netease", status="accepted",
                              identityAccepted=True, resolutionAccepted=True, downloadAccepted=True,
                              durationAccepted=True, qualityAccepted=True, decodeIntegrity="passed",
                              sha256=hashlib.sha256(task_id.encode("ascii")).hexdigest(), downloadedBytes=12345678)
                         for task_id in self.api.ids[:2]]) for index in range(2)])

    def write_health(self, document=None):
        path = self.folder / "health.json"
        path.write_text(json.dumps(self.health() if document is None else document), encoding="utf-8")
        return path

    def write_submission_audit(self):
        health = self.health()
        path = self.folder / "submission-audit.json"
        path.write_text(json.dumps(dict(
            schemaVersion=1, targetHash=health["targetHash"], manifestHash=health["manifestHash"],
            manifestSha256=health["manifestSha256"],
            checkpointSha256=hashlib.sha256(self.state_path.read_bytes()).hexdigest(),
            verifiedAtUtc=utc_stamp(datetime.now(timezone.utc)), reviewer="test_operator",
            records=[dict(taskId=record["taskId"], outcome="submission_confirmed", adminAuditVerified=True,
                          outboxVerified=True, adminAuditEvidenceSha256=hashlib.sha256(b"fake-admin-audit").hexdigest(),
                          outboxEvidenceSha256=hashlib.sha256(b"fake-outbox").hexdigest())
                     for record in self.state()["records"] if record["phase"] == "prepared"])), encoding="utf-8")
        return path

    def open_circuit(self, status=503, pending=False):
        first = self.api.ids[0]
        self.api.plan(first, self.api.snapshot(
            first, "queued" if pending else "failed", "source_unavailable", 1, [attempt(status)]))
        if self.run() != 1 or not self.state()["circuitOpen"]:
            raise AssertionError("Could not prepare the isolated open circuit fixture")

    def prepare_candidates(self, ids=None, lanes=None):
        ids = self.api.ids if ids is None else ids
        self.parent_manifest = self.folder / "parent-manifest.json"
        self.parent_path = self.folder / "parent-state.json"
        self.parent_manifest.write_bytes(self.manifest.read_bytes())
        binding = self.health()
        self.parent_path.write_bytes(b"\xef\xbb\xbf" + json.dumps(dict(
            schemaVersion=1, manifestHash=binding["manifestHash"], manifestSha256=binding["manifestSha256"],
            targetHash=binding["targetHash"], records=[], failureStreak=1, lastFailure="source_unavailable",
            circuitOpen=True, circuitReason="service_unavailable_stop", stopReason="service_unavailable_stop",
            createdAtUtc=STAMP, updatedAtUtc=STAMP)).encode("utf-8"))
        refreshed = json.loads(self.manifest.read_text(encoding="utf-8"))
        refreshed["candidateRound"] = "explicit-reviewed-round"
        for item in refreshed["tasks"]:
            item["updatedAtUtc"] = self.api.current[item["id"]]["updatedAtUtc"].replace("+00:00", "Z")
            item["category"] = "no_match"  # Candidate mode has no historical prior503 requirement.
        self.manifest.write_text(json.dumps(refreshed), encoding="utf-8")
        self.candidate_specs = {}
        for index, task_id in enumerate(ids):
            provider, resolver = (lanes[index] if lanes else
                                  (("migu", "migu:official") if index < 2 else ("netease", "netease:official")))
            candidate = dict(provider=provider, providerTrackId="candidate-" + task_id[:8])
            self.candidate_specs[task_id] = dict(taskId=task_id, resolverId=resolver, **candidate)
            self.api.candidates[task_id] = candidate
            reply = self.api.snapshot(task_id, "completed")
            reply.update(candidate)
            item_id = str(uuid.uuid4())
            reply["importItemId"] = item_id
            self.api.imports[item_id] = dict(id=item_id, status="published", metadata={"sensitive": TOKEN})
            self.api.plan(task_id, reply)
        self.candidate_health_path = self.folder / "candidate-health.json"
        self.write_candidate_health()

    def candidate_health(self, age_seconds=0):
        document = self.health(age_seconds)
        document["probeKind"] = "source-download-candidate-health"
        for round_ in document["rounds"]:
            template = dict(round_["samples"][0])
            template.pop("prior503")
            round_["samples"] = [dict(template, **candidate) for candidate in self.candidate_specs.values()]
        return document

    def write_candidate_health(self, document=None):
        self.candidate_health_path.write_text(json.dumps(
            self.candidate_health() if document is None else document), encoding="utf-8")
        return self.candidate_health_path

    def parent_record(self, task_id, phase="terminal"):
        parent = json.loads(self.parent_path.read_text(encoding="utf-8-sig"))
        dto = self.api.current[task_id]
        snapshot = dict(taskId=task_id, status=dto["status"], provider=dto["provider"], error=dto["errorCode"],
                        attempts=[], autoRetryCount=dto["autoRetryCount"], importItemId=dto["importItemId"],
                        createdAtUtc=dto["createdAtUtc"], updatedAtUtc=dto["updatedAtUtc"], observedAtUtc=STAMP)
        parent["records"].append(dict(taskId=task_id, manifestUpdatedAtUtc=STAMP, phase=phase,
                                      original=snapshot, latest=snapshot, submittedAtUtc=STAMP,
                                      finishedAtUtc=STAMP if phase == "terminal" else None))
        self.parent_path.write_bytes(b"\xef\xbb\xbf" + json.dumps(parent).encode("utf-8"))

    def candidate_failure(self, task_id, status=503, queued=False, resolver_id=None, provider=None):
        candidate = self.candidate_specs[task_id]
        diagnostic = attempt(status, events=[event(status, resolver_id=(
            candidate["resolverId"] if resolver_id is None else resolver_id))])
        diagnostic["provider"] = candidate["provider"] if provider is None else provider
        reply = self.api.snapshot(task_id, "queued" if queued else "failed", "source_unavailable", 1, [diagnostic])
        reply.update(self.api.candidates[task_id])
        self.api.plan(task_id, reply)

    def interrupt_candidate_pending(self):
        self.prepare_candidates()
        first = self.api.ids[0]
        completed = copy.deepcopy(self.api.reply[first])
        queued = self.api.snapshot(first, "queued", attempts=[attempt()])
        queued.update(self.api.candidates[first])
        self.api.plan(first, queued)
        if self.run(self.api.ids, candidate=True, max_requests=5) != 1 or self.state()["records"][0]["phase"] != "pending":
            raise AssertionError("Could not prepare the isolated candidate pending fixture")
        completed["updatedAtUtc"] = "2026-12-05T01:00:30.0000000Z"
        return completed

    def age_bound_candidate_health(self, seconds=1200):
        # Test-only simulated elapsed time: fabricate a consistently clock-aged, already-bound checkpoint.
        # The recovery script never rebases a digest; every Observe assertion freezes these fixture bytes.
        state = self.state()
        document = json.loads(self.candidate_health_path.read_text(encoding="utf-8"))
        if state["healthSha256"] != hashlib.sha256(self.candidate_health_path.read_bytes()).hexdigest():
            raise AssertionError("Candidate fixture must start with its original pinned health digest")

        def aged(value):
            parsed = datetime.fromisoformat(value.replace("Z", "+00:00")) - timedelta(seconds=seconds)
            return parsed.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f") + "0Z"

        document["generatedAtUtc"] = aged(document["generatedAtUtc"])
        for round_ in document["rounds"]:
            round_["startedAtUtc"] = aged(round_["startedAtUtc"])
            round_["completedAtUtc"] = aged(round_["completedAtUtc"])
        self.write_candidate_health(document)
        state["healthSha256"] = hashlib.sha256(self.candidate_health_path.read_bytes()).hexdigest()
        state["healthGeneratedAtUtc"] = aged(state["healthGeneratedAtUtc"])
        for round_ in state["healthRounds"]:
            round_["startedAtUtc"] = aged(round_["startedAtUtc"])
            round_["completedAtUtc"] = aged(round_["completedAtUtc"])
        self.state_path.write_text(json.dumps(state), encoding="utf-8")

    def run(self, ids=None, execute=True, max_requests=30, observe=False, resume=False,
            health_path=None, submission_audit=None, config_hash=CONFIG_HASH,
            runtime_artifact_hash=RUNTIME_HASH, candidate=False, candidate_health=None,
            parent_checkpoint=None, parent_manifest=None, state_path=None, omit_selection=False, hold_lock=None):
        ids = self.api.ids[:2] if ids is None else ids
        quote = lambda value: "'" + str(value).replace("'", "''") + "'"
        extra = "    ObserveOnly = $" + str(observe).lower() + "\n    ResumeAfterHealthCheck = $" + str(resume).lower() + "\n"
        if resume or candidate:
            extra += "    ExpectedConfigurationHash = " + quote(config_hash) + "\n"
            if runtime_artifact_hash is not None:
                extra += "    ExpectedRuntimeArtifactHash = " + quote(runtime_artifact_hash) + "\n"
        if resume:
            extra += "    ResumeReason = 'resolver_health_verified'\n"
        if candidate:
            for name, value in (("CandidateHealthPath", self.candidate_health_path if candidate_health is None else candidate_health),
                                ("ParentCheckpointPath", self.parent_path if parent_checkpoint is None else parent_checkpoint),
                                ("ParentManifestPath", self.parent_manifest if parent_manifest is None else parent_manifest)):
                extra += "    " + name + " = " + quote(value) + "\n"
        if health_path is not None:
            extra += "    HealthReportPath = " + quote(health_path) + "\n"
        if submission_audit is not None:
            extra += "    SubmissionAuditPath = " + quote(submission_audit) + "\n"
        selection = "" if omit_selection else "    TaskIds = @(" + ",".join(quote(task_id) for task_id in ids) + ")\n"
        prelude = "" if hold_lock is None else (
            "$heldLock = [IO.File]::Open(" + quote(hold_lock) +
            ", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)\n")
        # Use a .ps1 wrapper so PowerShell receives a true TaskIds array on Windows.
        runner = self.folder / ("run-" + uuid.uuid4().hex + ".ps1")
        runner.write_text(
            "$ErrorActionPreference = 'Stop'\n"
            "if ($PSVersionTable.PSVersion.Major -ne 5 -or $PSVersionTable.PSVersion.Minor -lt 1) { exit 90 }\n"
            "$parameters = @{\n"
            "    ManifestPath = " + quote(self.manifest) + "\n"
            "    StatePath = " + quote(self.state_path if state_path is None else state_path) + "\n"
            "    BaseUri = " + quote("http://127.0.0.1:" + str(self.server.server_port)) + "\n"
            + selection +
            "    BatchSize = 3\n    BudgetSeconds = 15\n    TaskTimeoutSeconds = 10\n"
            "    PollSeconds = 1\n    RequestTimeoutSeconds = 3\n"
            "    MaxRequests = " + str(max_requests) + "\n"
            "    Execute = $" + str(execute).lower() + "\n" + extra + "}\n"
            + prelude + "& " + quote(SCRIPT) + " @parameters\nexit $LASTEXITCODE\n",
            encoding="utf-8-sig")
        env = dict(os.environ, SHINEMUSIC_RECOVERY_TOKEN=TOKEN)
        # Ensure even the loopback child cannot inherit a real recovery credential.
        result = subprocess.run(
            [str(POWERSHELL), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
             "-File", str(runner)], env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
            timeout=35, check=False)
        self.assert_safe(result.stdout)
        self.last_output = result.stdout.decode("utf-8", errors="replace")
        for path in [self.state_path, Path(str(self.state_path) + ".tmp"),
                     *self.folder.glob("state.json.resume-*"), *self.folder.glob("state.json.observe-*"),
                     *self.folder.glob("state.json.parent-*")]:
            if path.is_file():
                self.assert_safe(path.read_bytes())
        if self.api.errors:
            raise AssertionError("Loopback API rejected a duplicate POST or encountered a handler error")
        return result.returncode

    @staticmethod
    def assert_safe(content):
        for sensitive in (TOKEN, SENSITIVE_HOST):
            if sensitive.encode("ascii") in content:
                raise AssertionError("Child output or checkpoint leaked a sensitive test value")


class RecoveryTests(unittest.TestCase):
    @contextmanager
    def case(self):
        case = Case(TEMP_ROOT)
        try:
            yield case
        finally:
            case.close()

    def assert_breaker(self, case, reason, phase):
        state = case.state()
        self.assertTrue(state["circuitOpen"])
        self.assertEqual(state["circuitReason"], reason)
        self.assertEqual(state["stopReason"], reason)
        self.assertEqual(len(state["records"]), 1)
        self.assertEqual(state["records"][0]["phase"], phase)
        self.assertEqual(case.api.post_ids(), [case.api.ids[0]])
        # Reversing selection order must not bypass the latch or repost a pending task.
        self.assertEqual(case.run(list(reversed(case.api.ids[:2]))), 1)
        self.assertEqual(case.api.post_ids(), [case.api.ids[0]])
        self.assertEqual(case.state()["stopReason"], reason)
        self.assertEqual(case.state()["records"][0]["phase"], phase)

    def test_unsafe_originals_allow_dry_run_and_first_retry(self):
        with self.case() as case:
            self.assertEqual(case.run(execute=False), 0)
            self.assertFalse(case.state_path.exists())
            self.assertEqual(case.api.post_ids(), [])
            self.assertEqual(case.run(), 0)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])
            state = case.state()
            original = state["records"][0]["original"]["attempts"][0]
            self.assertEqual(original["attemptIndex"], -1)
            self.assertEqual(original["reasonCode"], "official_empty_url")
            self.assertEqual(original["diagnostics"]["resolution"][0]["httpStatus"], 503)
            self.assertFalse(state["circuitOpen"])
            self.assertEqual(case.run(), 0)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])

    def test_nested_terminal_http_status_and_restart(self):
        for status, reason in ((503, "service_unavailable_stop"), (429, "rate_limited_stop")):
            with self.subTest(status=status), self.case() as case:
                first = case.api.ids[0]
                case.api.plan(first, case.api.snapshot(
                    first, "failed", "source_unavailable", 1, [attempt(status)]))
                self.assertEqual(case.run(), 1)
                latest = case.state()["records"][0]["latest"]
                self.assertEqual(latest["error"], "source_unavailable")
                self.assertEqual(latest["attempts"][0]["reasonCode"], "official_empty_url")
                self.assertEqual(latest["attempts"][0]["diagnostics"]["resolution"][0]["httpStatus"], status)
                self.assert_breaker(case, reason, "terminal")

    def test_queued_new_error_stops_and_preserves_pending(self):
        for status, reason in ((503, "service_unavailable_stop"), (429, "rate_limited_stop"),
                               (None, "queued_retry_failure_stop")):
            with self.subTest(status=status), self.case() as case:
                first = case.api.ids[0]
                queued = case.api.snapshot(first, "queued", attempts=[attempt()])
                failed_retry = case.api.snapshot(
                    first, "queued", "source_unavailable", 1,
                    [attempt(status)] if status else [])
                case.api.plan(first, queued, [failed_retry])
                self.assertEqual(case.run(), 1)
                self.assertEqual(case.state()["records"][0]["latest"]["status"], "queued")
                self.assert_breaker(case, reason, "pending")
                self.assertIsNone(case.state()["records"][0]["finishedAtUtc"])

    def test_immediate_queued_retry_failure_is_not_terminal(self):
        with self.case() as case:
            first = case.api.ids[0]
            case.api.plan(first, case.api.snapshot(
                first, "queued", "source_unavailable", 1, [attempt(503)]))
            self.assertEqual(case.run(), 1)
            self.assert_breaker(case, "service_unavailable_stop", "pending")

    def test_retained_old_503_after_post_can_complete(self):
        for error, count in ((None, 0), ('source_unavailable', 0), (None, 1)):
            with self.subTest(error=error, count=count), self.case() as case:
                first = case.api.ids[0]
                case.api.plan(first, case.api.snapshot(first, 'queued', error, count, [attempt()]),
                              [case.api.snapshot(first, 'completed')])
                self.assertEqual(case.run(), 0)
                self.assertEqual(case.api.post_ids(), case.api.ids[:2])
                self.assertFalse(case.state()['circuitOpen'])
                self.assertEqual(case.state()['records'][0]['phase'], 'terminal')

    def test_completed_uses_current_attempts_and_old_dto_503_stays_conservative(self):
        for retained_503 in (False, True):
            with self.subTest(retained_503=retained_503), self.case() as case:
                first = case.api.ids[0]
                # New backend projects only current-round attempts; old DTOs may retain the previous 503.
                case.api.plan(first, case.api.snapshot(first, "completed", attempts=[attempt()] if retained_503 else []))
                self.assertEqual(case.run(), 1 if retained_503 else 0)
                original = case.state()["records"][0]["original"]
                self.assertEqual(original["attempts"][0]["diagnostics"]["resolution"][0]["httpStatus"], 503)
                self.assertEqual(case.state()["circuitOpen"], retained_503)
                self.assertEqual(case.api.post_ids(), [first] if retained_503 else case.api.ids[:2])

    def test_plain_queue_resumes_observation_before_new_post(self):
        for status in ("queued", "import_queued"):
            with self.subTest(status=status), self.case() as case:
                first, second = case.api.ids[:2]
                case.api.plan(first, case.api.snapshot(first, status, attempts=[attempt()]))
                self.assertEqual(case.run([first], max_requests=4), 1)
                state = case.state()
                self.assertEqual(state["stopReason"], "budget_exhausted")
                self.assertFalse(state["circuitOpen"])
                self.assertEqual(state["records"][0]["phase"], "pending")
                case.api.followups[first].append(case.api.snapshot(first, "completed"))
                self.assertEqual(case.run([second, first]), 0)
                self.assertEqual(case.api.post_ids(), [first, second])
                self.assertEqual([record["taskId"] for record in case.state()["records"]], [first, second])

    def test_resumed_pending_failure_stops_before_new_post(self):
        for status, reason in ((503, "service_unavailable_stop"), (429, "rate_limited_stop")):
            with self.subTest(status=status), self.case() as case:
                first, second = case.api.ids[:2]
                case.api.plan(first, case.api.snapshot(first, "queued"))
                self.assertEqual(case.run([first], max_requests=4), 1)
                case.api.followups[first].append(case.api.snapshot(
                    first, "queued", "source_unavailable", 1, [attempt(status)]))
                self.assertEqual(case.run([second, first]), 1)
                self.assert_breaker(case, reason, "pending")

    def test_reason_codes_and_resolution_codes_also_trip_breaker(self):
        for field in ("reasonCode", "errorCode", "resolution"):
            for code, reason in (("resolver_service_unavailable", "service_unavailable_stop"),
                                 ("resolver_rate_limited", "rate_limited_stop")):
                with self.subTest(field=field, code=code), self.case() as case:
                    first = case.api.ids[0]
                    evidence = attempt(None)
                    if field == "resolution":
                        evidence["diagnostics"]["resolution"][0]["code"] = code
                    else:
                        evidence[field] = code
                    case.api.plan(first, case.api.snapshot(first, "failed", "source_unavailable", 1, [evidence]))
                    self.assertEqual(case.run(), 1)
                    self.assert_breaker(case, reason, "terminal")

    def test_projection_bounds_validation_and_late_outage(self):
        with self.case() as case:
            first = case.api.ids[0]
            invalid = event("503", TOKEN, -1)
            invalid["stage"] = "https://" + SENSITIVE_HOST
            events = [invalid, event(True, candidate_count=1000001),
                      event(503.5, candidate_count="2"), event(99), event(600),
                      event(100, candidate_count=1000000), event(599, candidate_count=0)]
            events += [event(200) for _ in range(33)] + [event(503)]
            case.api.plan(first, case.api.snapshot(first, "failed", "source_unavailable", 1,
                                                   [attempt(events=events)]))
            self.assertEqual(case.run(), 1)
            diagnostics = case.state()["records"][0]["latest"]["attempts"][0]["diagnostics"]
            projected = diagnostics["resolution"]
            self.assertLessEqual(len(projected), 32)
            self.assertTrue(diagnostics["resolutionTruncated"])
            self.assertEqual(set(projected[0]), {"stage", "code", "httpStatus", "candidateCount"})
            self.assertEqual(projected[0], dict(stage="redacted", code="redacted", httpStatus=None, candidateCount=None))
            for item in projected[:5]:
                self.assertIsNone(item["httpStatus"])
            self.assertIsNone(projected[1]["candidateCount"])
            self.assertIsNone(projected[2]["candidateCount"])
            self.assertEqual(projected[5]["httpStatus"], 100)
            self.assertEqual(projected[5]["candidateCount"], 1000000)
            self.assertEqual(projected[6]["httpStatus"], 599)
            self.assertTrue(any(item["httpStatus"] == 503 for item in projected))
            self.assert_breaker(case, "service_unavailable_stop", "terminal")

    def test_legacy_schema_open_checkpoint_remains_blocked(self):
        with self.case() as case:
            first = case.api.ids[0]
            case.api.plan(first, case.api.snapshot(first, 'failed', 'rate_limited', 1))
            self.assertEqual(case.run(), 1)
            state = case.state()
            del state['circuitOpen']
            del state['circuitReason']
            case.state_path.write_text(json.dumps(state), encoding='utf-8')
            before = case.state_path.read_bytes()
            self.assertEqual(case.run(execute=False), 0)
            self.assertEqual(case.state_path.read_bytes(), before)
            self.assertEqual(case.run(), 1)
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(case.state()['circuitReason'], 'rate_limited_stop')

    def test_repeated_failure_breaker_survives_restart(self):
        with self.case() as case:
            for task_id in case.api.ids:
                case.api.plan(task_id, case.api.snapshot(task_id, "failed", "source_unavailable", 1))
            self.assertEqual(case.run(case.api.ids), 1)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])
            self.assertEqual(case.state()["failureStreak"], 2)
            self.assertEqual(case.state()["circuitReason"], "repeated_failure_stop")
            self.assertEqual(case.run(case.api.ids), 1)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])

    def assert_resume_rejected(self, case, reason, **parameters):
        before = case.state_path.read_bytes()
        calls = list(case.api.calls)
        self.assertEqual(case.run(resume=True, **parameters), 1)
        self.assertIn("reason=" + reason, case.last_output)
        self.assertEqual(case.state_path.read_bytes(), before)
        self.assertEqual(case.api.post_ids(), [task_id for method, task_id in calls if method == "POST"])
        self.assertEqual(list(case.folder.glob("state.json.resume-*")), [])

    def test_observe_pending_reconciles_without_post_or_circuit_reset(self):
        for terminal in ("completed", "failed"):
            with self.subTest(terminal=terminal), self.case() as case:
                case.open_circuit(pending=True)
                first = case.api.ids[0]
                before = copy.deepcopy(case.state())
                original_bytes = case.state_path.read_bytes()
                case.api.followups[first].append(case.api.snapshot(
                    first, terminal, "source_unavailable" if terminal == "failed" else None,
                    1 if terminal == "failed" else 0, [attempt(429)] if terminal == "failed" else []))
                self.assertEqual(case.run([first], execute=False, observe=True), 2 if terminal == "failed" else 0)
                state = case.state()
                record = state["records"][0]
                self.assertEqual(case.api.post_ids(), [first])
                self.assertEqual(record["phase"], "terminal")
                self.assertEqual(record["latest"]["status"], terminal)
                self.assertEqual(record["original"], before["records"][0]["original"])
                self.assertEqual(record["submittedAtUtc"], before["records"][0]["submittedAtUtc"])
                self.assertIn(before["records"][0]["latest"], record["observationHistory"])
                self.assertTrue(record["finishedAtUtc"])
                self.assertTrue(state["circuitOpen"])
                self.assertEqual(state["circuitReason"], "service_unavailable_stop")
                self.assertEqual(state["stopReason"], "service_unavailable_stop")
                observation = state["observationAudit"][-1]
                archive = case.folder / observation["checkpointArchive"]
                self.assertEqual(archive.read_bytes(), original_bytes)
                self.assertEqual(observation["checkpointSha256"], hashlib.sha256(original_bytes).hexdigest())
                self.assertEqual(archive.with_suffix(".sha256").read_text(encoding="utf-8").strip(),
                                 observation["checkpointSha256"])
                if terminal == "failed":
                    self.assertIn("rate_limited_stop", [item["reason"] for item in state["stopHistory"]])
                calls = list(case.api.calls)
                self.assertEqual(case.run([first]), 1)
                self.assertEqual(case.api.calls, calls)

    def test_observe_active_pending_keeps_pending_and_old_evidence(self):
        with self.case() as case:
            case.open_circuit(pending=True)
            before = copy.deepcopy(case.state()["records"][0])
            self.assertEqual(case.run(execute=False, observe=True), 1)
            record = case.state()["records"][0]
            self.assertEqual(record["phase"], "pending")
            self.assertIsNone(record["finishedAtUtc"])
            self.assertIn(before["latest"], record["observationHistory"])
            self.assertEqual(case.api.post_ids(), [case.api.ids[0]])

    def test_resume_requires_health_and_expired_evidence_is_not_rewritten(self):
        with self.case() as case:
            case.open_circuit()
            self.assert_resume_rejected(case, "missing_health_evidence")
            for age in (901, -120):
                with self.subTest(age=age):
                    self.assert_resume_rejected(case, "expired_health_evidence",
                                                health_path=case.write_health(case.health(age)))
            bad = case.folder / "malformed-health.json"
            bad.write_text("{", encoding="utf-8")
            self.assert_resume_rejected(case, "invalid_evidence_file", health_path=bad)

    def test_resume_rejects_target_manifest_config_and_runtime_mismatch(self):
        with self.case() as case:
            case.open_circuit()
            for field in ("targetHash", "manifestHash", "manifestSha256", "configurationHash"):
                with self.subTest(field=field):
                    health = case.health()
                    health[field] = "0" * 64
                    self.assert_resume_rejected(case, "health_binding_mismatch", health_path=case.write_health(health))
            self.assert_resume_rejected(case, "health_binding_mismatch", health_path=case.write_health(), config_hash="0" * 64)
            self.assert_resume_rejected(case, "invalid_resume_binding", health_path=case.write_health(), config_hash="")
            for value in ("0" * 64, "invalid", True, None):
                with self.subTest(runtime_artifact=value):
                    health = case.health()
                    if value is None:
                        del health["runtimeArtifactHash"]
                    else:
                        health["runtimeArtifactHash"] = value
                    self.assert_resume_rejected(case, "health_runtime_mismatch", health_path=case.write_health(health))

    def test_health_requires_two_distinct_prior503_samples_in_each_round(self):
        with self.case() as case:
            case.open_circuit()
            for defect in ("one_round", "one_sample", "duplicate", "different_samples", "prior503", "identityAccepted",
                           "resolutionAccepted", "downloadAccepted", "durationAccepted", "qualityAccepted", "truthy_flag"):
                with self.subTest(defect=defect):
                    health = case.health()
                    reason = "invalid_health_samples"
                    if defect == "one_round":
                        health["rounds"] = health["rounds"][:1]
                        reason = "invalid_health_evidence"
                    elif defect == "one_sample":
                        health["rounds"][1]["samples"] = health["rounds"][1]["samples"][:1]
                    elif defect == "duplicate":
                        health["rounds"][1]["samples"][1]["taskId"] = case.api.ids[0]
                    elif defect == "different_samples":
                        health["rounds"][1]["samples"][0]["taskId"] = case.api.ids[2]
                    elif defect == "truthy_flag":
                        health["rounds"][1]["samples"][0]["qualityAccepted"] = "true"
                    else:
                        health["rounds"][1]["samples"][0][defect] = False
                    self.assert_resume_rejected(case, reason, health_path=case.write_health(health))

    def test_health_rejects_stale_overlapping_reordered_or_mixed_config_rounds(self):
        with self.case() as case:
            case.open_circuit()
            for defect in ("stale", "overlap", "round_id", "mixed_config", "resolve_only"):
                with self.subTest(defect=defect):
                    health = case.health()
                    reason = "invalid_health_evidence"
                    if defect == "stale":
                        health["rounds"][0]["startedAtUtc"] = utc_stamp(datetime.now(timezone.utc) - timedelta(minutes=20))
                        reason = "expired_health_evidence"
                    elif defect == "overlap":
                        health["rounds"][1]["startedAtUtc"] = health["rounds"][0]["startedAtUtc"]
                    elif defect == "round_id":
                        health["rounds"][1]["round"] = 1
                    elif defect == "mixed_config":
                        health["rounds"][1]["configurationHash"] = "0" * 64
                    else:
                        health["probeKind"] = "resolve-only"
                        reason = "health_binding_mismatch"
                    self.assert_resume_rejected(case, reason, health_path=case.write_health(health))

    def test_health_requires_manifest_prior503_category_and_real_media_acceptance(self):
        for category in (None, "no_match"):
            with self.subTest(category=category), self.case() as case:
                manifest = json.loads(case.manifest.read_text(encoding="utf-8"))
                manifest["tasks"][0]["category"] = category
                case.manifest.write_text(json.dumps(manifest), encoding="utf-8")
                case.open_circuit()
                self.assert_resume_rejected(case, "invalid_health_samples", health_path=case.write_health())
        with self.case() as case:
            case.open_circuit()
            for field, value in (("status", "resolved"), ("decodeIntegrity", "unknown"),
                                 ("provider", "untrusted"), ("sha256", "0" * 63),
                                 ("downloadedBytes", 0), ("downloadedBytes", True),
                                 ("downloadedBytes", "123"), ("downloadedBytes", 1.5)):
                with self.subTest(field=field, value=value):
                    health = case.health()
                    health["rounds"][1]["samples"][0][field] = value
                    self.assert_resume_rejected(case, "invalid_health_samples", health_path=case.write_health(health))

    def test_coordinated_health_contract_accepts_optional_runtime_and_raw_manifest_digest(self):
        with self.case() as case:
            case.open_circuit()
            health = case.health()
            del health["runtimeArtifactHash"]
            del health["manifestSha256"]
            self.assertEqual(case.run(resume=True, health_path=case.write_health(health), runtime_artifact_hash=None), 2)
            self.assertEqual(case.state()["resumeAudit"][0]["configurationHash"], CONFIG_HASH)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])

    def test_full_manifest_bytes_binding_catches_metadata_change_for_legacy_state(self):
        with self.case() as case:
            case.open_circuit()
            state = case.state()
            del state["manifestSha256"]
            case.state_path.write_text(json.dumps(state), encoding="utf-8")
            health = case.write_health()
            manifest = json.loads(case.manifest.read_text(encoding="utf-8"))
            manifest["approvalNote"] = "changed after health probe"
            case.manifest.write_text(json.dumps(manifest), encoding="utf-8")
            self.assert_resume_rejected(case, "health_binding_mismatch", health_path=health)

    def test_resume_archives_original_bytes_before_post_and_never_reposts_terminals(self):
        with self.case() as case:
            case.open_circuit()
            first, second = case.api.ids[:2]
            original = case.state_path.read_bytes()
            terminal = copy.deepcopy(case.state()["records"][0])
            health = case.write_health()

            def assert_archive_before_post(task_id):
                self.assertEqual(task_id, second)
                state = case.state()
                self.assertEqual(len(state["resumeAudit"]), 1)
                audit = state["resumeAudit"][0]
                archive = case.folder / audit["checkpointArchive"]
                self.assertEqual(archive.read_bytes(), original)
                self.assertEqual(audit["checkpointSha256"], hashlib.sha256(original).hexdigest())
                self.assertEqual(archive.with_suffix(".sha256").read_text(encoding="utf-8").strip(),
                                 audit["checkpointSha256"])
                self.assertEqual(state["records"][0], terminal)

            case.api.before_post = assert_archive_before_post
            self.assertEqual(case.run(resume=True, health_path=health), 2)
            state = case.state()
            self.assertFalse(state["circuitOpen"])
            self.assertEqual(state["records"][0], terminal)
            self.assertEqual(state["resumeAudit"][0]["priorStopReason"], "service_unavailable_stop")
            self.assertEqual(state["resumeAudit"][0]["healthSha256"], hashlib.sha256(health.read_bytes()).hexdigest())
            self.assertIn("service_unavailable_stop", [entry["reason"] for entry in state["stopHistory"]])
            self.assertEqual(case.run(), 2)
            self.assertEqual(case.api.post_ids(), [first, second])
            self.assertEqual(case.state()["records"][0], terminal)
            self.assertEqual(len(case.state()["resumeAudit"]), 1)

    def test_resume_can_reconcile_terminal_pending_after_archiving(self):
        with self.case() as case:
            case.open_circuit(pending=True)
            first = case.api.ids[0]
            original = case.state_path.read_bytes()
            pending = copy.deepcopy(case.state()["records"][0])
            case.api.followups[first].append(case.api.snapshot(first, "completed"))
            self.assertEqual(case.run(resume=True, health_path=case.write_health()), 0)
            state = case.state()
            record = state["records"][0]
            self.assertEqual(record["phase"], "terminal")
            self.assertEqual(record["original"], pending["original"])
            self.assertEqual(record["submittedAtUtc"], pending["submittedAtUtc"])
            self.assertIn(pending["latest"], record["observationHistory"])
            self.assertEqual((case.folder / state["resumeAudit"][0]["checkpointArchive"]).read_bytes(), original)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])

    def test_resume_blocks_active_pending_before_any_transition_or_new_post(self):
        with self.case() as case:
            case.open_circuit(pending=True)
            self.assert_resume_rejected(case, "resume_pending_observation_required", health_path=case.write_health())

    def test_prepared_requires_explicit_checkpoint_bound_audit_and_outbox_verification(self):
        with self.case() as case:
            first = case.api.ids[0]
            case.api.drop_after_post.add(first)
            self.assertEqual(case.run(), 1)
            self.assertEqual(case.state()["records"][0]["phase"], "prepared")
            self.assertEqual(case.run(execute=False, observe=True), 1)
            health = case.write_health()
            self.assert_resume_rejected(case, "ambiguous_submission_manual_review", health_path=health)
            for field, value in (("checkpointSha256", "0" * 64), ("outboxVerified", False),
                                 ("adminAuditVerified", False), ("outcome", "not_submitted")):
                with self.subTest(field=field):
                    path = case.write_submission_audit()
                    audit = json.loads(path.read_text(encoding="utf-8"))
                    if field == "checkpointSha256":
                        audit[field] = value
                    else:
                        audit["records"][0][field] = value
                    path.write_text(json.dumps(audit), encoding="utf-8")
                    self.assert_resume_rejected(case, "invalid_submission_audit", health_path=health, submission_audit=path)
            audit = case.write_submission_audit()
            before = case.state_path.read_bytes()
            prepared = copy.deepcopy(case.state()["records"][0])
            self.assertEqual(case.run(resume=True, health_path=health, submission_audit=audit), 0)
            record = case.state()["records"][0]
            self.assertEqual(record["phase"], "terminal")
            self.assertEqual(record["original"], prepared["original"])
            self.assertEqual(record["submittedAtUtc"], prepared["submittedAtUtc"])
            resume = case.state()["resumeAudit"][0]
            self.assertEqual((case.folder / resume["checkpointArchive"]).read_bytes(), before)
            self.assertEqual(resume["submissionAuditSha256"], hashlib.sha256(audit.read_bytes()).hexdigest())
            self.assertEqual(case.run(), 0)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])

    def test_new_503_or_429_relatches_after_audited_resume(self):
        for status, reason in ((503, "service_unavailable_stop"), (429, "rate_limited_stop")):
            for transport in (False, True):
                with self.subTest(status=status, transport=transport), self.case() as case:
                    case.open_circuit()
                    first, second, _third = case.api.ids
                    if transport:
                        case.api.http_post[second] = status
                    else:
                        case.api.plan(second, case.api.snapshot(second, "failed", "source_unavailable", 1, [attempt(status)]))
                    self.assertEqual(case.run(case.api.ids, resume=True, health_path=case.write_health()), 1)
                    state = case.state()
                    expected = "http_" + str(status) if transport else reason
                    self.assertTrue(state["circuitOpen"])
                    self.assertEqual(state["circuitReason"], expected)
                    self.assertEqual(state["resumeAudit"][0]["priorCircuitReason"], "service_unavailable_stop")
                    self.assertEqual(case.api.post_ids(), [first, second])
                    calls = list(case.api.calls)
                    self.assertEqual(case.run(case.api.ids), 1)
                    self.assertEqual(case.api.calls, calls)

    def test_new_queued_failure_relatches_after_audited_resume(self):
        with self.case() as case:
            case.open_circuit()
            second = case.api.ids[1]
            case.api.plan(second, case.api.snapshot(second, "queued", "source_unavailable", 1, [attempt(503)]))
            self.assertEqual(case.run(case.api.ids, resume=True, health_path=case.write_health()), 1)
            self.assertTrue(case.state()["circuitOpen"])
            self.assertEqual(case.state()["records"][1]["phase"], "pending")
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])

    def test_resume_legacy_state_archives_bom_and_missing_circuit_fields_exactly(self):
        with self.case() as case:
            case.open_circuit()
            state = case.state()
            for field in ("circuitOpen", "circuitReason", "manifestSha256", "stopHistory"):
                state.pop(field, None)
            case.state_path.write_bytes(b"\xef\xbb\xbf" + json.dumps(state, indent=3).encode("utf-8"))
            original = case.state_path.read_bytes()
            self.assertEqual(case.run(resume=True, health_path=case.write_health()), 2)
            audit = case.state()["resumeAudit"][0]
            self.assertEqual((case.folder / audit["checkpointArchive"]).read_bytes(), original)
            self.assertEqual(audit["checkpointSha256"], hashlib.sha256(original).hexdigest())
            self.assertEqual(case.run(), 2)
            self.assertEqual(case.api.post_ids(), case.api.ids[:2])

    def test_atomic_resume_save_failure_preserves_original_and_never_posts(self):
        with self.case() as case:
            case.open_circuit()
            original = case.state_path.read_bytes()
            Path(str(case.state_path) + ".tmp").mkdir()
            self.assertEqual(case.run(resume=True, health_path=case.write_health()), 1)
            self.assertEqual(case.state_path.read_bytes(), original)
            archives = list(case.folder.glob("state.json.resume-*.json"))
            self.assertEqual(len(archives), 1)
            self.assertEqual(archives[0].read_bytes(), original)
            self.assertTrue(archives[0].with_suffix(".sha256").is_file())
            self.assertEqual(case.api.post_ids(), [case.api.ids[0]])

    def test_resume_requires_explicit_execute_and_does_not_replace_normal_locking(self):
        with self.case() as case:
            case.open_circuit()
            health = case.write_health()
            original = case.state_path.read_bytes()
            calls = list(case.api.calls)
            self.assertEqual(case.run(execute=False, resume=True, health_path=health), 1)
            self.assertIn("reason=invalid_recovery_mode", case.last_output)
            self.assertEqual(case.state_path.read_bytes(), original)
            self.assertEqual(case.api.calls, calls)
            self.assertEqual(case.run(health_path=health), 1)
            self.assertIn("reason=invalid_recovery_mode", case.last_output)
            self.assertEqual(case.api.calls, calls)


    def assert_candidate_rejected(self, case, reason, **parameters):
        original = case.parent_path.read_bytes()
        prior_state = case.state_path.read_bytes() if case.state_path.exists() else None
        posts = list(case.api.post_ids())
        self.assertEqual(case.run(case.api.ids, candidate=True, **parameters), 1)
        self.assertIn("reason=" + reason, case.last_output)
        self.assertEqual(case.parent_path.read_bytes(), original)
        self.assertEqual(case.api.post_ids(), posts)
        if prior_state is None:
            self.assertFalse(case.state_path.exists())
        else:
            self.assertEqual(case.state_path.read_bytes(), prior_state)

    def test_candidate_archives_parent_and_submits_same_ids_once(self):
        with self.case() as case:
            case.prepare_candidates()
            case.parent_record(case.api.ids[0])
            original = case.parent_path.read_bytes()
            manifest = case.parent_manifest.read_bytes()

            def assert_archives(task_id):
                state = case.state()
                record = next(item for item in state["records"] if item["taskId"] == task_id)
                self.assertEqual(record["phase"], "prepared")
                self.assertEqual(state["summary"]["prepared"], 1)
                self.assertEqual(state["summary"]["submitted"], len(case.api.submitted))
                # All evidence is held read-only while this intent is submitted, even through another writer.
                for protected in (case.parent_path, case.parent_manifest, case.manifest, case.candidate_health_path):
                    with self.assertRaises(OSError):
                        protected.write_bytes(b"must-not-overwrite-evidence")
                self.assertEqual(state["schemaVersion"], 2)
                self.assertEqual(state["parent"]["priorCircuitReason"], "service_unavailable_stop")
                for key, expected in (("checkpointArchive", original), ("manifestArchive", manifest)):
                    archive = case.folder / state["parent"][key]
                    self.assertEqual(archive.read_bytes(), expected)
                    self.assertEqual(archive.with_suffix(".sha256").read_text().strip(),
                                     hashlib.sha256(expected).hexdigest())
                body = case.api.post_bodies[task_id]
                self.assertEqual(body, dict(expectedUpdatedAtUtc=STAMP, candidate=case.api.candidates[task_id]))

            case.api.before_post = assert_archives
            self.assertEqual(case.run(case.api.ids, candidate=True), 0)
            state = case.state()
            self.assertEqual(case.api.post_ids(), case.api.ids)
            self.assertEqual(case.parent_path.read_bytes(), original)
            self.assertEqual(case.parent_manifest.read_bytes(), manifest)
            self.assertTrue(json.loads(original.decode("utf-8-sig"))["circuitOpen"])
            self.assertEqual(len(state["healthRounds"]), 2)
            self.assertEqual([len(round_["samples"]) for round_ in state["healthRounds"]], [3, 3])
            self.assertEqual(state["records"][0]["parentRecordSha256"], state["parent"]["records"][0]["recordSha256"])
            self.assertEqual(state["summary"]["submitted"], 3)
            self.assertEqual(state["summary"]["published"], 3)
            archives = sorted(case.folder.glob("state.json.parent-*.json"))
            self.assertEqual(len(archives), 2)
            self.assertEqual(case.run(list(reversed(case.api.ids)), candidate=True), 0)
            self.assertEqual(case.api.post_ids(), case.api.ids)
            self.assertEqual(sorted(case.folder.glob("state.json.parent-*.json")), archives)

    def test_candidate_mode_requires_evidence_explicit_execute_parent_and_selection(self):
        with self.case() as case:
            case.prepare_candidates()
            for parameters, reason in ((dict(candidate_health=""), "missing_candidate_health"),
                                       (dict(candidate_health=case.folder / "missing.json"), "invalid_evidence_file"),
                                       (dict(execute=False), "invalid_recovery_mode"),
                                       (dict(resume=True), "invalid_recovery_mode"),
                                       (dict(parent_checkpoint=""), "missing_candidate_parent_or_selection"),
                                       (dict(parent_manifest=""), "missing_candidate_parent_or_selection"),
                                       (dict(state_path=""), "missing_candidate_parent_or_selection"),
                                       (dict(omit_selection=True), "missing_candidate_parent_or_selection")):
                with self.subTest(reason=reason, parameters=list(parameters)):
                    self.assert_candidate_rejected(case, reason, **parameters)
            case.candidate_health_path.write_text("{", encoding="utf-8")
            self.assert_candidate_rejected(case, "invalid_evidence_file")
            self.assertEqual(case.api.calls, [])

    def test_candidate_evidence_freshness_includes_every_round(self):
        with self.case() as case:
            case.prepare_candidates()
            for defect in ("past", "future", "old_round"):
                with self.subTest(defect=defect):
                    document = case.candidate_health(901 if defect == "past" else (-120 if defect == "future" else 0))
                    if defect == "old_round":
                        document["rounds"][0]["startedAtUtc"] = utc_stamp(datetime.now(timezone.utc) - timedelta(seconds=901))
                    case.write_candidate_health(document)
                    self.assert_candidate_rejected(case, "expired_health_evidence")

    def test_candidate_evidence_requires_all_binding_hashes_and_independent_runtime(self):
        with self.case() as case:
            case.prepare_candidates()
            for field in ("targetHash", "manifestHash", "manifestSha256", "configurationHash", "runtimeArtifactHash"):
                for missing in (False, True):
                    with self.subTest(field=field, missing=missing):
                        document = case.candidate_health()
                        if missing:
                            del document[field]
                        else:
                            document[field] = "0" * 64
                        case.write_candidate_health(document)
                        reason = "health_runtime_mismatch" if field == "runtimeArtifactHash" and not missing else "candidate_health_binding_mismatch"
                        self.assert_candidate_rejected(case, reason)
            case.write_candidate_health()
            self.assert_candidate_rejected(case, "invalid_candidate_binding", runtime_artifact_hash=None)
            self.assert_candidate_rejected(case, "invalid_candidate_binding", config_hash="")
            self.assert_candidate_rejected(case, "health_runtime_mismatch", runtime_artifact_hash="0" * 64)

    def test_candidate_two_complete_rounds_cover_all_selected_and_exact_candidate(self):
        with self.case() as case:
            case.prepare_candidates()
            for defect in ("one_round", "missing_third", "duplicate", "track_changed", "provider_changed", "resolver_changed",
                           "overlap", "reordered", "wrong_kind", "false_flag", "truthy_flag", "decode", "bytes", "unsafe_resolver"):
                with self.subTest(defect=defect):
                    document = case.candidate_health()
                    sample = document["rounds"][1]["samples"][0]
                    reason = "invalid_candidate_samples"
                    if defect == "one_round":
                        document["rounds"] = document["rounds"][:1]
                        reason = "invalid_health_evidence"
                    elif defect == "missing_third":
                        document["rounds"][1]["samples"].pop()
                    elif defect == "duplicate":
                        document["rounds"][1]["samples"].append(dict(sample))
                    elif defect in ("track_changed", "provider_changed", "resolver_changed"):
                        if defect == "track_changed":
                            sample["providerTrackId"] += "-changed"
                        elif defect == "provider_changed":
                            sample.update(provider="netease", resolverId="netease:official")
                        else:
                            sample["resolverId"] = "migu:fallback:other"
                        reason = "candidate_selection_mismatch"
                    elif defect == "overlap":
                        document["rounds"][1]["startedAtUtc"] = document["rounds"][0]["startedAtUtc"]
                        reason = "invalid_health_evidence"
                    elif defect == "reordered":
                        document["rounds"][1]["round"] = 1
                        reason = "invalid_health_evidence"
                    elif defect == "wrong_kind":
                        document["probeKind"] = "source-download-recovery-health"
                        reason = "candidate_health_binding_mismatch"
                    elif defect in ("false_flag", "truthy_flag"):
                        sample["qualityAccepted"] = False if defect == "false_flag" else "true"
                    elif defect == "decode":
                        sample["decodeIntegrity"] = "unknown"
                    elif defect == "bytes":
                        sample["downloadedBytes"] = True
                    else:
                        sample["resolverId"] = "https://" + SENSITIVE_HOST + "/" + TOKEN
                    case.write_candidate_health(document)
                    self.assert_candidate_rejected(case, reason)

    def test_candidate_single_selected_task_can_pass_without_legacy_prior503_samples(self):
        with self.case() as case:
            first = case.api.ids[0]
            case.prepare_candidates([first])
            document = case.candidate_health()
            for round_ in document["rounds"]:
                round_["samples"][0]["taskId"] = first.upper()
            case.write_candidate_health(document)
            self.assertEqual(case.run([first], candidate=True), 0)
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(case.state()["summary"]["published"], 1)
            self.assertEqual(case.run([first], candidate=True), 0)
            self.assertEqual(case.api.post_ids(), [first])

    def test_candidate_upstream_failure_skips_only_affected_provider_lane(self):
        for status, reason in ((429, "rate_limited_stop"), (503, "service_unavailable_stop"), (502, "upstream_failure_stop")):
            with self.subTest(status=status), self.case() as case:
                case.prepare_candidates()
                first, second, third = case.api.ids
                case.candidate_failure(first, status)
                self.assertEqual(case.run(case.api.ids, candidate=True), 2)
                self.assertEqual(case.api.post_ids(), [first, third])
                state = case.state()
                self.assertFalse(state["circuitOpen"])
                self.assertEqual(state["laneStops"][0]["reason"], reason)
                self.assertEqual(state["laneStops"][0]["lane"], "migu|migu:official")
                self.assertEqual(state["skippedCandidates"][0]["taskId"], second)
                self.assertEqual(state["summary"]["failed"], 1)
                self.assertEqual(state["summary"]["published"], 1)
                diagnostic = state["records"][0]["latest"]["attempts"][0]["diagnostics"]["resolution"][0]
                self.assertEqual(diagnostic["resolverId"], "migu:official")
                self.assertEqual(case.run(list(reversed(case.api.ids)), candidate=True), 2)
                self.assertEqual(case.api.post_ids(), [first, third])
                self.assertEqual(len(case.state()["laneStops"]), 1)

    def test_candidate_same_provider_independent_resolver_continues(self):
        with self.case() as case:
            case.prepare_candidates(lanes=[("netease", "netease:fallback:gdstudio"),
                                           ("netease", "netease:fallback:gdstudio"), ("netease", "netease:official")])
            first, second, third = case.api.ids
            case.candidate_failure(first)
            self.assertEqual(case.run(case.api.ids, candidate=True), 2)
            self.assertEqual(case.api.post_ids(), [first, third])
            self.assertEqual(case.state()["skippedCandidates"][0]["taskId"], second)
            self.assertEqual(case.state()["laneStops"][0]["resolverId"], "netease:fallback:gdstudio")
        # A successful fallback can carry the current official-lane outage; keep that healthy fallback usable.
        with self.case() as case:
            case.prepare_candidates(lanes=[("netease", "netease:fallback:gdstudio"),
                                           ("netease", "netease:official"), ("netease", "netease:fallback:gdstudio")])
            first, second, third = case.api.ids
            case.api.reply[first]["attemptErrors"] = [attempt(events=[event(503, resolver_id="netease:official")])]
            self.assertEqual(case.run(case.api.ids, candidate=True), 2)
            self.assertEqual(case.api.post_ids(), [first, third])
            self.assertEqual(case.state()["laneStops"][0]["resolverId"], "netease:official")
            self.assertEqual(case.state()["skippedCandidates"][0]["taskId"], second)
            self.assertEqual(case.state()["summary"]["published"], 2)
            self.assertEqual(case.state()["summary"]["failed"], 0)
            self.assertFalse(case.state()["circuitOpen"])
            self.assertEqual(case.run(list(reversed(case.api.ids)), candidate=True), 2)
            self.assertEqual(case.api.post_ids(), [first, third])

    def test_candidate_queued_lane_failure_retains_pending_and_continues_independent_lane(self):
        with self.case() as case:
            case.prepare_candidates()
            first, _second, third = case.api.ids
            case.candidate_failure(first, queued=True)
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            record = case.state()["records"][0]
            self.assertEqual(record["phase"], "pending")
            self.assertIsNone(record["finishedAtUtc"])
            self.assertFalse(case.state()["circuitOpen"])
            self.assertEqual(case.api.post_ids(), [first, third])
            final = copy.deepcopy(case.api.reply[first])
            final.update(status="failed", updatedAtUtc="2026-12-05T01:00:30.0000000Z")
            case.api.followups[first].append(final)
            self.assertEqual(case.run(case.api.ids, candidate=True), 2)
            self.assertEqual(case.state()["records"][0]["phase"], "terminal")
            self.assertEqual(case.api.post_ids(), [first, third])

    def test_candidate_missing_unsafe_or_wrong_lane_diagnostic_stops_all(self):
        for resolver, provider in (("", None), (TOKEN, None), ("netease:official", None),
                                   ("migu:official", "netease")):
            with self.subTest(resolver=resolver != TOKEN, provider=provider), self.case() as case:
                case.prepare_candidates()
                first = case.api.ids[0]
                case.candidate_failure(first, resolver_id=resolver, provider=provider)
                self.assertEqual(case.run(case.api.ids, candidate=True), 1)
                self.assertEqual(case.api.post_ids(), [first])
                self.assertEqual(case.state()["circuitReason"], "unscoped_task_failure")
                self.assertEqual(case.state()["laneStops"], [])

    def test_candidate_admin_http_errors_stop_every_lane_and_survive_restart(self):
        for status in (409, 429, 500, 503):
            with self.subTest(status=status), self.case() as case:
                case.prepare_candidates()
                first = case.api.ids[0]
                case.api.http_post[first] = status
                self.assertEqual(case.run(case.api.ids, candidate=True), 1)
                state = case.state()
                self.assertTrue(state["circuitOpen"])
                self.assertEqual(state["circuitReason"], "http_" + str(status))
                self.assertEqual(state["records"][0]["phase"], "prepared")
                self.assertEqual(state["laneStops"], [])
                calls = list(case.api.calls)
                self.assertEqual(case.run(list(reversed(case.api.ids)), candidate=True), 1)
                self.assertEqual(case.api.calls, calls)
                self.assertEqual(case.api.post_ids(), [first])

    def test_candidate_admin_get_failure_after_success_stops_independent_lanes(self):
        with self.case() as case:
            case.prepare_candidates()
            first, second, _third = case.api.ids

            def fail_second_submission_get(task_id):
                if task_id == second and case.api.post_ids():
                    case.api.http_get[second] = 503

            case.api.before_get = fail_second_submission_get
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(case.state()["circuitReason"], "http_503")

    def test_candidate_uncertain_submission_latches_prepared_and_never_reposts(self):
        with self.case() as case:
            case.prepare_candidates()
            first = case.api.ids[0]
            case.api.drop_after_post.add(first)
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            state = case.state()
            self.assertEqual(state["records"][0]["phase"], "prepared")
            self.assertEqual(state["circuitReason"], "transport_unknown")
            self.assertEqual(state["summary"]["submitted"], 0)
            self.assertEqual(state["summary"]["prepared"], 1)
            self.assertEqual(state["summary"]["failed"], 0)
            original = case.state_path.read_bytes()
            calls = list(case.api.calls)
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            self.assertEqual(case.state_path.read_bytes(), original)
            self.assertEqual(case.api.calls, calls)
            self.assertEqual(case.api.post_ids(), [first])

    def test_candidate_exact_seven_digit_timestamp_sent_and_one_tick_drift_rejected(self):
        with self.case() as case:
            first = case.api.ids[0]
            stamp = "2026-12-05T01:00:00.1234567Z"
            case.api.current[first]["updatedAtUtc"] = stamp
            case.prepare_candidates()
            self.assertEqual(case.run(case.api.ids, candidate=True), 0)
            self.assertEqual(case.api.post_bodies[first]["expectedUpdatedAtUtc"], stamp)
        for immediate in (False, True):
            with self.subTest(immediate=immediate), self.case() as case:
                case.prepare_candidates()
                first = case.api.ids[0]
                if immediate:
                    def drift(task_id):
                        gets = sum(method == "GET" and value == first for method, value in case.api.calls)
                        if task_id == first and gets == 2:
                            case.api.current[first]["updatedAtUtc"] = "2026-12-05T01:00:00.0000001Z"
                    case.api.before_get = drift
                else:
                    case.api.current[first]["updatedAtUtc"] = "2026-12-05T01:00:00.0000001Z"
                self.assertEqual(case.run(case.api.ids, candidate=True), 1)
                self.assertIn("reason=external_drift", case.last_output)
                self.assertEqual(case.api.post_ids(), [])

    def test_candidate_backend_timestamp_conflict_preserves_prepared(self):
        with self.case() as case:
            case.prepare_candidates()
            first = case.api.ids[0]
            case.api.before_post = lambda task_id: case.api.current[task_id].update(
                updatedAtUtc="2026-12-05T01:00:00.0000001Z")
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(case.state()["circuitReason"], "http_409")
            self.assertEqual(case.state()["records"][0]["phase"], "prepared")

    def test_candidate_response_identity_and_timestamp_must_match(self):
        for field, value, reason in (("id", str(uuid.uuid4()), "invalid_task_response"),
                                     ("providerTrackId", "other-track", "candidate_response_mismatch"),
                                     ("provider", "netease", "candidate_response_mismatch"),
                                     ("updatedAtUtc", STAMP, "retry_not_observed")):
            with self.subTest(field=field), self.case() as case:
                case.prepare_candidates()
                first = case.api.ids[0]
                case.api.reply[first][field] = value
                self.assertEqual(case.run(case.api.ids, candidate=True), 1)
                self.assertEqual(case.state()["circuitReason"], reason)
                self.assertEqual(case.state()["records"][0]["phase"], "prepared")
                self.assertEqual(case.api.post_ids(), [first])

    def test_candidate_pending_budget_resumes_observation_before_new_posts(self):
        with self.case() as case:
            case.prepare_candidates()
            first, second, third = case.api.ids
            completed = copy.deepcopy(case.api.reply[first])
            queued = case.api.snapshot(first, "queued", attempts=[attempt()])
            queued.update(case.api.candidates[first])
            case.api.plan(first, queued)
            # Three preflights, one fresh GET, one POST; stop with durable pending evidence.
            self.assertEqual(case.run(case.api.ids, candidate=True, max_requests=5), 1)
            self.assertEqual(case.state()["records"][0]["phase"], "pending")
            self.assertFalse(case.state()["circuitOpen"])
            completed["updatedAtUtc"] = "2026-12-05T01:00:30.0000000Z"
            case.api.followups[first].append(completed)
            self.assertEqual(case.run([third, second, first], candidate=True), 0)
            self.assertEqual(case.api.post_ids(), [first, third, second])
            self.assertEqual(case.state()["records"][0]["phase"], "terminal")

    def test_candidate_observe_expired_pending_completes_without_new_submission(self):
        with self.case() as case:
            completed = case.interrupt_candidate_pending()
            first, second, third = case.api.ids
            case.age_bound_candidate_health()
            before = copy.deepcopy(case.state())
            checkpoint_bytes = case.state_path.read_bytes()
            health_bytes = case.candidate_health_path.read_bytes()
            parent_bytes = case.parent_path.read_bytes()
            parent_manifest_bytes = case.parent_manifest.read_bytes()
            # An unsubmitted selection can drift or be unavailable; Observe must never query it.
            case.api.http_get.update({second: 503, third: 503})
            calls = list(case.api.calls)
            self.assert_candidate_rejected(case, "expired_health_evidence")
            self.assertEqual(case.api.calls, calls)
            item_id = completed["importItemId"]
            case.api.imports[item_id]["status"] = "pending_review"
            case.api.followups[first].append(completed)
            self.assertEqual(case.run(case.api.ids, candidate=True, execute=False, observe=True), 0)
            state = case.state()
            self.assertEqual(case.api.calls[len(calls):], [("GET", first)])
            self.assertEqual(case.api.import_calls, [item_id])
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(len(state["records"]), 1)
            self.assertEqual(state["records"][0]["phase"], "terminal")
            self.assertEqual(state["records"][0]["original"], before["records"][0]["original"])
            self.assertEqual(state["records"][0]["submittedAtUtc"], before["records"][0]["submittedAtUtc"])
            self.assertIn(before["records"][0]["latest"], state["records"][0]["observationHistory"])
            for key in ("stopReason", "circuitOpen", "circuitReason", "stopHistory", "laneStops", "skippedCandidates",
                        "healthSha256", "healthGeneratedAtUtc", "healthRounds", "parent", "roundId", "candidates"):
                self.assertEqual(state[key], before[key], key)
            self.assertEqual(state["summary"]["submitted"], 1)
            self.assertEqual(state["summary"]["published"], 0)
            self.assertEqual(state["summary"]["pendingReview"], 1)
            audit = state["observationAudit"][-1]
            archive = case.folder / audit["checkpointArchive"]
            self.assertEqual(archive.read_bytes(), checkpoint_bytes)
            self.assertEqual(audit["checkpointSha256"], hashlib.sha256(checkpoint_bytes).hexdigest())
            self.assertEqual(archive.with_suffix(".sha256").read_text().strip(), audit["checkpointSha256"])
            self.assertEqual(audit["priorStopReason"], before["stopReason"])
            self.assertEqual(case.parent_path.read_bytes(), parent_bytes)
            self.assertEqual(case.parent_manifest.read_bytes(), parent_manifest_bytes)
            self.assertEqual(case.candidate_health_path.read_bytes(), health_bytes)
            # Repeated Observe can read publication progress without changing the original evidence or posting.
            case.api.imports[item_id]["status"] = "published"
            calls = list(case.api.calls)
            self.assertEqual(case.run(list(reversed(case.api.ids)), candidate=True, execute=False, observe=True), 0)
            self.assertEqual(case.api.calls[len(calls):], [("GET", first)])
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(case.state()["summary"]["published"], 1)
            self.assertEqual(case.state()["records"][0]["importHistory"][0]["status"], "pending_review")
            self.assertEqual(len(case.state()["observationAudit"]), 2)
            self.assertEqual(case.candidate_health_path.read_bytes(), health_bytes)
            self.assert_candidate_rejected(case, "expired_health_evidence")

    def test_candidate_observe_expired_pending_is_one_get_without_polling(self):
        with self.case() as case:
            case.interrupt_candidate_pending()
            case.age_bound_candidate_health()
            first = case.api.ids[0]
            before = copy.deepcopy(case.state())
            health_bytes = case.candidate_health_path.read_bytes()
            calls = list(case.api.calls)
            self.assertEqual(case.run(case.api.ids, candidate=True, execute=False, observe=True, max_requests=1), 1)
            self.assertEqual(case.api.calls[len(calls):], [("GET", first)])
            self.assertEqual(case.api.import_calls, [])
            self.assertEqual(case.api.post_ids(), [first])
            record = case.state()["records"][0]
            self.assertEqual(record["phase"], "pending")
            self.assertIsNone(record["finishedAtUtc"])
            self.assertEqual(case.state()["stopReason"], before["stopReason"])
            self.assertFalse(case.state()["circuitOpen"])
            self.assertEqual(case.candidate_health_path.read_bytes(), health_bytes)

    def test_candidate_observe_global_stop_retains_original_reason_and_lane_history(self):
        with self.case() as case:
            case.prepare_candidates()
            first, _second, third = case.api.ids
            completed = copy.deepcopy(case.api.reply[first])
            case.candidate_failure(first, queued=True)
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            case.api.http_get[first] = 503
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            del case.api.http_get[first]
            case.age_bound_candidate_health()
            before = copy.deepcopy(case.state())
            health_bytes = case.candidate_health_path.read_bytes()
            self.assertEqual(before["circuitReason"], "http_503")
            completed["updatedAtUtc"] = "2026-12-05T01:00:30.0000000Z"
            case.api.followups[first].append(completed)
            # A new read error after an observation must not replace the original global circuit reason.
            case.api.http_import[completed["importItemId"]] = 500
            calls = list(case.api.calls)
            self.assertEqual(case.run(case.api.ids, candidate=True, execute=False, observe=True), 1)
            self.assertEqual(case.api.calls[len(calls):], [("GET", first)])
            self.assertIn("reason=http_500", case.last_output)
            self.assertIn("http_500", [entry["reason"] for entry in case.state()["stopHistory"]])
            for key in ("circuitOpen", "circuitReason", "stopReason", "laneStops", "skippedCandidates", "parent"):
                self.assertEqual(case.state()[key], before[key], key)
            self.assertEqual(case.state()["records"][0]["phase"], "terminal")
            del case.api.http_import[completed["importItemId"]]
            calls = list(case.api.calls)
            self.assertEqual(case.run(case.api.ids, candidate=True, execute=False, observe=True), 0)
            self.assertEqual(case.api.calls[len(calls):], [("GET", first), ("GET", third)])
            self.assertEqual(case.api.post_ids(), [first, third])
            self.assertEqual(case.state()["summary"]["published"], 2)
            for key in ("circuitOpen", "circuitReason", "stopReason", "laneStops", "skippedCandidates", "parent"):
                self.assertEqual(case.state()[key], before[key], key)
            self.assertEqual(case.candidate_health_path.read_bytes(), health_bytes)

    def test_candidate_observe_expired_pending_failure_is_recorded_without_retry(self):
        with self.case() as case:
            case.interrupt_candidate_pending()
            first = case.api.ids[0]
            case.age_bound_candidate_health()
            before = copy.deepcopy(case.state())
            case.candidate_failure(first)
            case.api.followups[first].append(copy.deepcopy(case.api.reply[first]))
            calls = list(case.api.calls)
            self.assertEqual(case.run(case.api.ids, candidate=True, execute=False, observe=True), 2)
            self.assertEqual(case.api.calls[len(calls):], [("GET", first)])
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(case.state()["records"][0]["phase"], "terminal")
            self.assertEqual(case.state()["summary"]["failed"], 1)
            self.assertEqual(case.state()["summary"]["published"], 0)
            self.assertEqual(case.state()["stopReason"], before["stopReason"])
            self.assertEqual(case.state()["laneStops"][0]["lane"], "migu|migu:official")

    def test_candidate_observe_requires_existing_checkpoint_and_exclusive_mode(self):
        with self.case() as case:
            case.prepare_candidates()
            for execute, observe, resume, reason in (
                    (False, True, False, "observation_requires_checkpoint"),
                    (True, True, False, "invalid_recovery_mode"),
                    (False, False, False, "invalid_recovery_mode"),
                    (False, True, True, "invalid_recovery_mode")):
                with self.subTest(execute=execute, observe=observe, resume=resume):
                    self.assert_candidate_rejected(case, reason, execute=execute, observe=observe, resume=resume)
            self.assertEqual(case.api.calls, [])
            self.assertEqual(list(case.folder.glob("state.json.parent-*.json")), [])
            self.assertEqual(list(case.folder.glob("state.json.observe-*.json")), [])

    def test_candidate_observe_prepared_stays_manual_with_expired_evidence_and_global_stop(self):
        with self.case() as case:
            case.prepare_candidates()
            first = case.api.ids[0]
            case.api.drop_after_post.add(first)
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            case.age_bound_candidate_health()
            calls = list(case.api.calls)
            health_bytes = case.candidate_health_path.read_bytes()
            self.assert_candidate_rejected(case, "ambiguous_submission_manual_review", execute=False, observe=True)
            self.assertEqual(case.api.calls, calls)
            self.assertEqual(case.state()["records"][0]["phase"], "prepared")
            self.assertEqual(case.state()["circuitReason"], "transport_unknown")
            self.assertEqual(case.candidate_health_path.read_bytes(), health_bytes)
            self.assertEqual(list(case.folder.glob("state.json.observe-*.json")), [])

    def test_candidate_observe_expired_still_requires_same_digest_selection_bindings_and_locks(self):
        with self.case() as case:
            case.interrupt_candidate_pending()
            case.age_bound_candidate_health()
            health_bytes = case.candidate_health_path.read_bytes()
            parent_bytes = case.parent_path.read_bytes()
            calls = list(case.api.calls)
            # Even whitespace that keeps candidate contents identical must fail the originally pinned digest.
            case.candidate_health_path.write_bytes(health_bytes + b"\n")
            self.assert_candidate_rejected(case, "state_binding_mismatch", execute=False, observe=True)
            case.candidate_health_path.write_bytes(health_bytes)
            prior_state = case.state_path.read_bytes()
            self.assertEqual(case.run(case.api.ids[:1], candidate=True, execute=False, observe=True), 1)
            self.assertIn("reason=state_binding_mismatch", case.last_output)
            self.assertEqual(case.state_path.read_bytes(), prior_state)
            self.assert_candidate_rejected(case, "candidate_health_binding_mismatch", execute=False, observe=True, config_hash="0" * 64)
            self.assert_candidate_rejected(case, "health_runtime_mismatch", execute=False, observe=True, runtime_artifact_hash="0" * 64)
            case.parent_path.write_bytes(parent_bytes + b"\n")
            self.assert_candidate_rejected(case, "state_binding_mismatch", execute=False, observe=True)
            case.parent_path.write_bytes(parent_bytes)
            manifest_bytes = case.manifest.read_bytes()
            case.manifest.write_bytes(manifest_bytes + b"\n")
            self.assert_candidate_rejected(case, "candidate_health_binding_mismatch", execute=False, observe=True)
            case.manifest.write_bytes(manifest_bytes)
            for lock in (Path(str(case.state_path) + ".lock"), Path(str(case.parent_path) + ".lock")):
                with self.subTest(lock=lock.name):
                    self.assert_candidate_rejected(case, "state_lock_unavailable", execute=False, observe=True, hold_lock=lock)
            self.assertEqual(case.api.calls, calls)
            self.assertEqual(case.api.post_ids(), [case.api.ids[0]])
            self.assertEqual(list(case.folder.glob("state.json.observe-*.json")), [])

    def test_candidate_observe_expiry_exception_preserves_utc_ordering_and_acceptance_checks(self):
        with self.case() as case:
            case.interrupt_candidate_pending()
            case.age_bound_candidate_health()
            health_bytes = case.candidate_health_path.read_bytes()
            calls = list(case.api.calls)
            for defect, reason in (("utc", "invalid_health_evidence"), ("order", "invalid_health_evidence"),
                                   ("flag", "invalid_candidate_samples"), ("future", "expired_health_evidence")):
                with self.subTest(defect=defect):
                    document = json.loads(health_bytes)
                    if defect == "utc":
                        document["rounds"][0]["startedAtUtc"] = "2026-12-05T01:00:00"
                    elif defect == "order":
                        document["rounds"][1]["startedAtUtc"] = document["rounds"][0]["startedAtUtc"]
                    elif defect == "flag":
                        document["rounds"][1]["samples"][0]["downloadAccepted"] = False
                    else:
                        document["generatedAtUtc"] = utc_stamp(datetime.now(timezone.utc) + timedelta(seconds=120))
                    case.write_candidate_health(document)
                    self.assert_candidate_rejected(case, reason, execute=False, observe=True)
            case.candidate_health_path.write_bytes(health_bytes)
            self.assertEqual(case.api.calls, calls)
            self.assertEqual(list(case.folder.glob("state.json.observe-*.json")), [])

    def test_candidate_observe_archives_before_failed_atomic_save(self):
        with self.case() as case:
            completed = case.interrupt_candidate_pending()
            case.age_bound_candidate_health()
            first = case.api.ids[0]
            checkpoint_bytes = case.state_path.read_bytes()
            parent_bytes = case.parent_path.read_bytes()
            health_bytes = case.candidate_health_path.read_bytes()
            Path(str(case.state_path) + ".tmp").mkdir()
            case.api.followups[first].append(completed)
            calls = list(case.api.calls)
            self.assertEqual(case.run(case.api.ids, candidate=True, execute=False, observe=True), 1)
            self.assertEqual(case.api.calls[len(calls):], [("GET", first)])
            self.assertEqual(case.api.post_ids(), [first])
            self.assertEqual(case.state_path.read_bytes(), checkpoint_bytes)
            self.assertEqual(case.parent_path.read_bytes(), parent_bytes)
            self.assertEqual(case.candidate_health_path.read_bytes(), health_bytes)
            archives = list(case.folder.glob("state.json.observe-*.json"))
            self.assertEqual(len(archives), 1)
            self.assertEqual(archives[0].read_bytes(), checkpoint_bytes)
            self.assertEqual(archives[0].with_suffix(".sha256").read_text().strip(), hashlib.sha256(checkpoint_bytes).hexdigest())

    def test_candidate_parent_unresolved_records_outside_selection_cannot_be_bypassed(self):
        for phase, reason in (("prepared", "ambiguous_submission_manual_review"), ("pending", "parent_pending_unresolved")):
            with self.subTest(phase=phase), self.case() as case:
                case.prepare_candidates()
                case.parent_record(case.api.ids[2], phase)
                original = case.parent_path.read_bytes()
                self.assertEqual(case.run(case.api.ids[:2], candidate=True), 1)
                self.assertIn("reason=" + reason, case.last_output)
                self.assertEqual(case.parent_path.read_bytes(), original)
                self.assertEqual(case.api.calls, [])
                self.assertFalse(case.state_path.exists())

    def test_candidate_parent_manifest_set_drift_and_digest_remain_bound(self):
        with self.case() as case:
            case.prepare_candidates()
            document = json.loads(case.manifest.read_text())
            document["tasks"].pop()
            case.manifest.write_text(json.dumps(document), encoding="utf-8")
            # The last candidate is now outside the full manifest; no evidence can authorize it.
            case.candidate_specs.pop(case.api.ids[2])
            case.write_candidate_health()
            self.assertEqual(case.run(case.api.ids[:2], candidate=True), 1)
            self.assertIn("reason=parent_binding_mismatch", case.last_output)
            self.assertEqual(case.api.post_ids(), [])
        with self.case() as case:
            case.prepare_candidates()
            case.parent_record(case.api.ids[2])
            case.api.current[case.api.ids[2]]["updatedAtUtc"] = "2026-12-05T01:00:00.0000001Z"
            self.assertEqual(case.run(case.api.ids[:2], candidate=True), 1)
            self.assertIn("reason=external_drift", case.last_output)
            self.assertEqual(case.api.post_ids(), [])
        with self.case() as case:
            case.prepare_candidates()
            self.assertEqual(case.run(case.api.ids, candidate=True), 0)
            case.parent_path.write_bytes(case.parent_path.read_bytes() + b"\n")
            self.assert_candidate_rejected(case, "state_binding_mismatch")
        with self.case() as case:
            case.prepare_candidates()
            self.assertEqual(case.run(case.api.ids, candidate=True), 0)
            archive = case.folder / case.state()["parent"]["checkpointArchive"]
            archive.write_bytes(archive.read_bytes() + b"\n")
            self.assert_candidate_rejected(case, "state_binding_mismatch")

    def test_candidate_checkpoint_atomic_write_failure_cannot_submit(self):
        with self.case() as case:
            case.prepare_candidates()
            original = case.parent_path.read_bytes()
            Path(str(case.state_path) + ".tmp").mkdir()
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            self.assertIn("STOP detail_type=", case.last_output)
            self.assertRegex(case.last_output, r"detail_line=\d+\.")
            self.assertFalse(case.state_path.exists())
            self.assertEqual(case.parent_path.read_bytes(), original)
            self.assertEqual(case.api.post_ids(), [])
            self.assertEqual(len(list(case.folder.glob("state.json.parent-*.json"))), 2)

    def test_candidate_paths_and_both_locks_protect_old_checkpoint(self):
        with self.case() as case:
            case.prepare_candidates()
            for path in (case.parent_path, case.parent_manifest, case.manifest,
                         Path(str(case.parent_path) + ".lock"), Path(str(case.parent_path) + ".tmp")):
                with self.subTest(collision=path.name):
                    self.assert_candidate_rejected(case, "state_path_collision", state_path=path)
            for lock in (Path(str(case.state_path) + ".lock"), Path(str(case.parent_path) + ".lock")):
                with self.subTest(lock=lock.name):
                    self.assert_candidate_rejected(case, "state_lock_unavailable", hold_lock=lock)
            self.assertEqual(case.api.calls, [])

    def test_candidate_import_pending_review_is_separate_and_can_later_be_published(self):
        with self.case() as case:
            case.prepare_candidates()
            first, second, third = case.api.ids
            first_import = case.api.reply[first]["importItemId"]
            second_import = case.api.reply[second]["importItemId"]
            case.api.imports[first_import]["status"] = "pending_review"
            case.api.imports[second_import]["status"] = "ready_to_publish"
            self.assertEqual(case.run(case.api.ids, candidate=True), 0)
            summary = case.state()["summary"]
            self.assertEqual(summary["downloadCompleted"], 3)
            self.assertEqual(summary["published"], 1)
            self.assertEqual(summary["pendingReview"], 1)
            self.assertEqual(summary["otherImportStatus"], 1)
            self.assertEqual(summary["importCompleted"], 3)
            self.assertEqual(summary["publishedImportItems"], 1)
            self.assertEqual(summary["playableVerified"], 0)
            self.assertEqual(len(case.api.import_calls), 3)
            case.api.imports[first_import]["status"] = "published"
            self.assertEqual(case.run(case.api.ids, candidate=True), 0)
            self.assertEqual(case.state()["summary"]["published"], 2)
            self.assertEqual(case.state()["summary"]["pendingReview"], 0)
            self.assertEqual(case.api.post_ids(), [first, second, third])
            self.assertEqual(case.state()["records"][0]["importHistory"][0]["status"], "pending_review")

    def test_candidate_import_missing_invalid_or_api_failure_stops_all_lanes(self):
        for defect, reason in (("missing", "missing_completed_import"), ("wrong_id", "invalid_import_response"),
                               ("unknown", "invalid_import_response"), ("http", "http_503"),
                               ("processing_failed", "import_failed_stop"), ("identity_rejected", "import_failed_stop")):
            with self.subTest(defect=defect), self.case() as case:
                case.prepare_candidates()
                first = case.api.ids[0]
                item_id = case.api.reply[first]["importItemId"]
                if defect == "missing":
                    case.api.reply[first]["importItemId"] = None
                elif defect == "wrong_id":
                    case.api.imports[item_id]["id"] = str(uuid.uuid4())
                elif defect == "unknown":
                    case.api.imports[item_id]["status"] = "unknown"
                elif defect in ("processing_failed", "identity_rejected"):
                    case.api.imports[item_id]["status"] = defect
                else:
                    case.api.http_import[item_id] = 503
                self.assertEqual(case.run(case.api.ids, candidate=True), 1)
                self.assertEqual(case.state()["circuitReason"], reason)
                self.assertEqual(case.state()["records"][0]["phase"], "terminal")
                self.assertEqual(case.api.post_ids(), [first])
                self.assertEqual(case.state()["summary"]["downloadCompleted"], 1)
                self.assertEqual(case.state()["summary"]["published"], 0)
                self.assertEqual(case.state()["summary"]["importFailed"], 1 if reason == "import_failed_stop" else 0)

    def test_candidate_import_processing_is_unpublished_and_observation_only_on_rerun(self):
        with self.case() as case:
            case.prepare_candidates()
            first = case.api.ids[0]
            item_id = case.api.reply[first]["importItemId"]
            case.api.imports[item_id]["status"] = "transcoding"
            self.assertEqual(case.run(case.api.ids, candidate=True), 1)
            self.assertEqual(case.state()["summary"]["importProcessing"], 1)
            self.assertEqual(case.state()["summary"]["importCompleted"], 2)
            self.assertEqual(case.state()["summary"]["published"], 2)
            self.assertFalse(case.state()["circuitOpen"])
            case.api.imports[item_id]["status"] = "pending_review"
            self.assertEqual(case.run(case.api.ids, candidate=True), 0)
            self.assertEqual(case.state()["summary"]["importProcessing"], 0)
            self.assertEqual(case.state()["summary"]["pendingReview"], 1)
            self.assertEqual(case.api.post_ids(), case.api.ids)

    def test_optional_resolver_diagnostic_is_safe_and_legacy_body_stays_empty(self):
        with self.case() as case:
            first = case.api.ids[0]
            diagnostics = [event(503, resolver_id="netease:official"), event(200, resolver_id=TOKEN)]
            case.api.plan(first, case.api.snapshot(first, "failed", "source_unavailable", 1, [attempt(events=diagnostics)]))
            self.assertEqual(case.run(), 1)
            projected = case.state()["records"][0]["latest"]["attempts"][0]["diagnostics"]["resolution"]
            self.assertEqual(projected[0]["resolverId"], "netease:official")
            self.assertIsNone(projected[1]["resolverId"])
            self.assertIsNone(case.api.post_bodies[first])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--temp-directory", "--tempDirectory", dest="temp_directory", type=Path,
                        help="Parent of disposable test files; otherwise PI_SCRATCH_DIR or system temp")
    args = parser.parse_args()
    if os.name != "nt" or not POWERSHELL.is_file():
        parser.error("These tests require Windows PowerShell 5.1 (powershell.exe).")
    if not SCRIPT.is_file():
        parser.error("Recover-FailedSourceDownloads.ps1 must be beside this harness.")
    parent = args.temp_directory or os.environ.get("PI_SCRATCH_DIR")
    if parent:
        parent = Path(parent).resolve()
        if not parent.is_dir():
            parser.error("The temporary parent directory must already exist.")
    global TEMP_ROOT
    with tempfile.TemporaryDirectory(prefix="recovery-loopback-", dir=parent) as folder:
        TEMP_ROOT = Path(folder)
        result = unittest.TextTestRunner(verbosity=2).run(
            unittest.defaultTestLoader.loadTestsFromTestCase(RecoveryTests))
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    raise SystemExit(main())
