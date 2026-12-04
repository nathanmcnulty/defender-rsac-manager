import base64
from contextlib import redirect_stderr, redirect_stdout
import hashlib
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from io import BytesIO, StringIO
import json
import logging
import ntpath
import os
from pathlib import Path
from queue import Empty
import subprocess
import sys
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import patch, sentinel
from urllib.parse import parse_qs, urlencode, urlsplit

import requests

import probe


STATE = "lab-state"
CODE = "synthetic-private-code"
TOKEN = "synthetic-opaque-token"
TENANT = "12345678-1234-1234-1234-123456789abc"


def send_callback(port, form, method="POST", path="/", headers=None):
    request_headers = {"Host": f"localhost:{port}",
                       "Content-Type": "application/x-www-form-urlencoded"}
    request_headers.update(headers or {})
    connection = HTTPConnection("127.0.0.1", port, timeout=3)
    try:
        body = form if isinstance(form, str) else urlencode(form)
        connection.request(method, path, body=body, headers=request_headers)
        response = connection.getresponse()
        return response.status, response.read()
    finally:
        connection.close()


class CallbackTests(unittest.TestCase):
    def test_invalid_callbacks_do_not_consume_attempt(self):
        valid = {"state": STATE, "code": CODE}
        invalid = [
            (valid, {"method": "GET", "path": f"/?code={CODE}"}),
            (valid, {"method": "HEAD"}),
            (valid, {"path": f"/?code={CODE}"}),
            (valid, {"path": "//"}),
            (valid, {"path": "/unregistered"}),
            (valid, {"headers": {"Host": "example.invalid"}}),
            (valid, {"headers": {"Content-Type": "application/json"}}),
            (valid, {"headers": {"Transfer-Encoding": "chunked"}}),
            (valid, {"headers": {"Content-Length": "-1"}}),
            (valid, {"headers": {"Content-Length": str(probe.CALLBACK_LIMIT + 1)}}),
            ({"code": CODE}, {}),
            ({"state": "wrong", "code": CODE}, {}),
            (f"state={STATE}&state={STATE}&code={CODE}", {}),
            (f"state={STATE}&code={CODE}&code={CODE}", {}),
            ({"state": STATE, "code": CODE, "error": "denied"}, {}),
            ({"state": STATE, "code": ""}, {}),
            (f"state={STATE}&code=%ZZ", {}),
            (f"state={STATE}&code=%FF", {}),
            (f"state={STATE}&code=%00", {}),
        ]
        with probe.CallbackServer(STATE) as server:
            worker = threading.Thread(target=server.wait_for_code, args=(5,))
            worker.start()
            try:
                for form, options in invalid:
                    with self.subTest(options=options, form=form):
                        status, content = send_callback(server.server_port, form, **options)
                        self.assertIn(status, (400, 413, 501))
                        self.assertNotIn(CODE.encode(), content)
                        self.assertFalse(server.complete)
            finally:
                status, content = send_callback(server.server_port, valid)
                worker.join()
            self.assertEqual(status, 200)
            self.assertNotIn(CODE.encode(), content)
            self.assertEqual(server.result, CODE)

    def test_authorization_error_and_timeout(self):
        with probe.CallbackServer(STATE) as server:
            worker = threading.Thread(
                target=send_callback, args=(server.server_port, {"state": STATE, "error": CODE}),
            )
            worker.start()
            with self.assertRaisesRegex(probe.ProbeError, "^The identity provider returned"):
                server.wait_for_code(2)
            worker.join()
        with probe.CallbackServer(STATE) as server:
            with self.assertRaisesRegex(probe.ProbeError, "^Timed out"):
                server.wait_for_code(0.01)


@unittest.skipUnless(os.name == "posix", "POSIX browser launcher")
class BrowserLauncherTests(unittest.TestCase):
    def test_immediate_nonzero_exit(self):
        url = "https://example.invalid/authorize"
        popen = subprocess.Popen
        with patch.object(probe.subprocess, "Popen",
                          side_effect=lambda argv, **kwargs: popen(
                              ["/bin/sh", "-c", "exit 7"], **kwargs)) as launch:
            with self.assertRaises(probe.ProbeError) as error:
                probe.open_browser(url)
        self.assertEqual(str(error.exception), "Could not open the system browser.")
        opener = "open" if sys.platform == "darwin" else "xdg-open"
        launch.assert_called_once_with(
            [opener, url], stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )

    def test_still_running_exec_handoff_is_left_alive(self):
        popen = subprocess.Popen

        # The helper exits on EOF or after a watchdog timeout if the test fails.
        helper = (
            "import select, sys; "
            "ready, _, _ = select.select([sys.stdin], [], [], 5); "
            "sys.exit(0 if ready and not sys.stdin.read(1) else 7)"
        )
        with popen(["/bin/sh", "-c", 'exec "$@"', "launcher",
                    sys.executable, "-I", "-B", "-c", helper],
                   stdin=subprocess.PIPE, stdout=subprocess.DEVNULL,
                   stderr=subprocess.DEVNULL) as process:
            with (patch.object(probe.subprocess, "Popen", return_value=process),
                  patch.object(process, "terminate") as terminate,
                  patch.object(process, "kill") as kill):
                probe.open_browser("https://example.invalid/authorize")
                self.assertIsNone(process.poll())
                terminate.assert_not_called()
                kill.assert_not_called()
            process.stdin.close()
            self.assertEqual(process.wait(timeout=6), 0)


class SyntheticProvider(requests.adapters.BaseAdapter):
    def __init__(self, testcase, graph_status=200, token_status=200, token_body=None):
        self.testcase = testcase
        self.graph_status = graph_status
        self.token_status = token_status
        self.token_body = token_body
        self.calls = []
        self.callback = None

    def launch(self, url):
        endpoint = urlsplit(url)
        self.testcase.assertEqual(
            (endpoint.scheme, endpoint.netloc, endpoint.path),
            ("https", "login.microsoftonline.com", f"/{TENANT}/oauth2/v2.0/authorize"),
        )
        self.authorize = {key: values[0] for key, values in parse_qs(endpoint.query).items()}
        for key, expected in {"client_id": probe.CLIENT_ID, "scope": probe.SCOPE,
                              "response_type": "code", "response_mode": "form_post",
                              "code_challenge_method": "S256"}.items():
            self.testcase.assertEqual(self.authorize[key], expected)
        self.testcase.assertNotIn("code_verifier", self.authorize)
        redirect = urlsplit(self.authorize["redirect_uri"])
        self.testcase.assertEqual((redirect.scheme, redirect.hostname, redirect.path),
                                  ("http", "localhost", "/"))
        self.port = redirect.port
        self.callback = threading.Thread(target=self.post_form)
        self.callback.start()

    def post_form(self):
        self.callback_response = send_callback(
            self.port, {"code": CODE, "state": self.authorize["state"]},
        )

    def send(self, request, **kwargs):
        self.calls.append(request.url)
        self.testcase.assertTrue(kwargs["stream"])
        self.testcase.assertTrue(kwargs["verify"])
        response = requests.Response()
        response.request = request
        response.url = request.url
        if request.url == f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0/token":
            form = parse_qs(request.body)
            for key, value in {"grant_type": "authorization_code", "code": CODE,
                               "client_id": probe.CLIENT_ID,
                               "redirect_uri": self.authorize["redirect_uri"]}.items():
                self.testcase.assertEqual(form[key], [value])
            self.testcase.assertNotIn("client_secret", form)
            challenge = base64.urlsafe_b64encode(
                hashlib.sha256(form["code_verifier"][0].encode("ascii")).digest()
            ).decode("ascii").rstrip("=")
            self.testcase.assertEqual(challenge, self.authorize["code_challenge"])
            self.callback.join()
            self.testcase.assertEqual(self.callback_response[0], 200)
            response.status_code = self.token_status
            body = self.token_body or json.dumps({"access_token": TOKEN, "token_type": "Bearer",
                                                  "scope": probe.SCOPE}).encode()
            response.raw = BytesIO(body)
        else:
            self.testcase.assertEqual(request.url, probe.GRAPH_URL)
            self.testcase.assertEqual(request.headers["Authorization"], f"Bearer {TOKEN}")
            self.testcase.assertEqual(json.loads(request.body), probe.HUNT)
            response.status_code = self.graph_status
            response.headers["Location"] = "https://unexpected.invalid"
            response.raw = BytesIO(b"synthetic-private-graph-content")
        return response

    def close(self):
        pass


class ProbeTests(unittest.TestCase):
    def test_synthetic_flow_and_graph_failure(self):
        for status, exit_code in [(200, 0), (403, 1), (307, 1)]:
            with self.subTest(status=status):
                provider = SyntheticProvider(self, graph_status=status)
                session = probe.ProbeSession()
                session.mount("https://", provider)
                session.mount("http://", provider)
                run_probe = probe.run_probe
                out, err = StringIO(), StringIO()
                with (patch.object(probe, "run_probe", side_effect=lambda tenant: run_probe(
                          tenant, session, launch=provider.launch, callback_timeout=3)),
                      redirect_stdout(out), redirect_stderr(err)):
                    result = probe.main(["--tenant-id", TENANT, "--confirm-lab"])
                self.assertEqual(result, exit_code)
                self.assertEqual(len(provider.calls), 2)
                output = out.getvalue() + err.getvalue()
                self.assertIn(f"HTTP {status}", output)
                for sensitive in (TOKEN, CODE, "synthetic-private-graph-content", TENANT,
                                  provider.authorize["state"]):
                    self.assertNotIn(sensitive, output)

    def test_failed_exchange_stops_before_graph_and_redacts_provider_body(self):
        body = json.dumps({"error": "invalid_grant", "error_description": CODE}).encode()
        for status in (200, 307, 400):
            with self.subTest(status=status), probe.ProbeSession() as session:
                provider = SyntheticProvider(self, token_status=status, token_body=body)
                session.mount("https://", provider)
                session.mount("http://", provider)
                with self.assertRaises(probe.ProbeError) as error:
                    probe.run_probe(TENANT, session, launch=provider.launch, callback_timeout=3)
                self.assertEqual(len(provider.calls), 1)
                self.assertNotIn(CODE, str(error.exception))
                self.assertNotIn("invalid_grant", str(error.exception))

    def test_expired_token_headers_or_eof_stop_before_graph(self):
        for expire_at in ("headers", "EOF"):
            with self.subTest(expire_at=expire_at), probe.ProbeSession() as session:
                elapsed = 0

                def expire():
                    nonlocal elapsed
                    elapsed = probe.HTTP_TIMEOUT[1] + 1

                class LateEOF(BytesIO):
                    def read1(self, size):
                        data = super().read1(size)
                        if not data:
                            expire()
                        return data

                class LateProvider(SyntheticProvider):
                    def send(self, request, **kwargs):
                        response = super().send(request, **kwargs)
                        if expire_at == "headers":
                            expire()
                        else:
                            response.raw = LateEOF(response.raw.getvalue())
                        return response

                provider = LateProvider(self)
                session.mount("https://", provider)
                clock = SimpleNamespace(monotonic=lambda: time.monotonic() + elapsed)
                with (patch.object(probe, "time", clock),
                      self.assertRaisesRegex(probe.ProbeError, "exceeded the probe deadline")):
                    probe.run_probe(TENANT, session, launch=provider.launch, callback_timeout=3)
                self.assertEqual(len(provider.calls), 1)

    def test_late_graph_200_is_redacted_at_headers_and_completion(self):
        for expire_at in ("headers", "close"):
            with self.subTest(expire_at=expire_at), probe.ProbeSession() as session:
                elapsed = 0

                def expire():
                    nonlocal elapsed
                    elapsed = 0.02

                class LateProvider(SyntheticProvider):
                    def send(self, request, **kwargs):
                        response = super().send(request, **kwargs)
                        if request.url == probe.GRAPH_URL:
                            if expire_at == "headers":
                                expire()
                            else:
                                close = response.close

                                def close_late():
                                    close()
                                    expire()

                                response.close = close_late
                        return response

                provider = LateProvider(self)
                session.mount("https://", provider)
                clock = SimpleNamespace(monotonic=lambda: elapsed)
                with (patch.object(probe, "time", clock),
                      patch.object(probe, "HTTP_STAGE_TIMEOUT", 0.01),
                      self.assertRaises(probe.ProbeError) as error):
                    probe.run_probe(TENANT, session, launch=provider.launch, callback_timeout=3)
                self.assertEqual(str(error.exception), "Graph response exceeded the probe deadline.")
                self.assertEqual(len(provider.calls), 2)

    def test_lab_confirmation_and_guid_are_required(self):
        for options in ([], ["--tenant-id", TENANT], ["--tenant-id", "common", "--confirm-lab"]):
            with self.subTest(options=options), redirect_stderr(StringIO()):
                with self.assertRaises(SystemExit) as error:
                    probe.main(options)
                self.assertEqual(error.exception.code, 2)

    def test_parse_errors_redact_untrusted_arguments_and_preserve_help(self):
        sentinel = "http://localhost:54321/?code=synthetic-cli-secret"
        valid = ["--tenant-id", TENANT, "--confirm-lab"]
        for options in (valid + [sentinel], ["--" + sentinel], valid + ["--tenant-id=" + sentinel]):
            with self.subTest(options=options):
                out, err = StringIO(), StringIO()
                with redirect_stdout(out), redirect_stderr(err), self.assertRaises(SystemExit) as error:
                    probe.main(options)
                self.assertEqual(error.exception.code, 2)
                self.assertEqual(out.getvalue(), "")
                self.assertNotIn(sentinel, err.getvalue())
                self.assertIn("Invalid arguments.", err.getvalue())

        out, err = StringIO(), StringIO()
        with redirect_stdout(out), redirect_stderr(err), self.assertRaises(SystemExit) as error:
            probe.main(["--help"])
        self.assertEqual(error.exception.code, 0)
        self.assertEqual(err.getvalue(), "")
        self.assertIn("usage:", out.getvalue())
        self.assertIn("--confirm-lab", out.getvalue())

    def test_main_restores_caller_logging_threshold(self):
        original_disable = logging.root.manager.disable
        self.addCleanup(logging.disable, original_disable)
        caller_disable = logging.WARNING + 1
        for failure, exit_code in ((None, 0), (probe.ProbeError("Synthetic failure."), 1),
                                   (ValueError(CODE), 1), (KeyboardInterrupt(), 130)):
            with self.subTest(exit_code=exit_code, failure=type(failure)):
                logging.disable(caller_disable)

                def run(*_args):
                    self.assertTrue(logging.root.manager.disable > logging.CRITICAL)
                    if failure is not None:
                        raise failure

                with (patch.object(probe, "run_probe", side_effect=run),
                      redirect_stdout(StringIO()), redirect_stderr(StringIO())):
                    self.assertEqual(probe.main(["--tenant-id", TENANT, "--confirm-lab"]), exit_code)
                self.assertEqual(logging.root.manager.disable, caller_disable)


class HttpDeadlineTests(unittest.TestCase):
    BUDGET = 0.75

    def run_http_case(self, held_path=None, hold_at=None, worker_behavior="", interrupt=False):
        release = threading.Event()
        entered_hold = threading.Event()
        calls = []
        workers = []
        token_body = json.dumps({"access_token": TOKEN, "token_type": "Bearer",
                                 "scope": probe.SCOPE}).encode()

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_args):
                pass

            def do_POST(self):
                body = self.rfile.read(int(self.headers["Content-Length"]))
                calls.append((self.path, self.headers.get("Authorization"), body))
                payload = token_body if self.path == "/token" else b""
                try:
                    if self.path == held_path and hold_at == "headers":
                        entered_hold.set()
                        release.wait(5)
                    self.send_response(200)
                    self.send_header("Content-Length", str(len(payload)))
                    self.end_headers()
                    if self.path == held_path and hold_at == "body":
                        self.wfile.write(payload[:1])
                        entered_hold.set()
                        release.wait(5)
                        payload = payload[1:]
                    self.wfile.write(payload)
                except (BrokenPipeError, ConnectionResetError):
                    pass

        with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
            serving = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01})
            serving.start()
            real_popen = subprocess.Popen

            def launch_fixture(args, **kwargs):
                self.assertEqual(args[1:3], ["-B", "-c"])
                self.assertIn("'http_worker_main'", args[3])
                self.assertEqual(args[4:], [str(Path(probe.__file__).resolve())])
                self.assertNotIn(CODE, str(args))
                self.assertNotIn(TOKEN, str(args))
                self.assertFalse(any(CODE in value or TOKEN in value
                                     for value in kwargs.get("env", {}).values()))
                self.assertEqual(kwargs["stderr"], subprocess.DEVNULL)
                fixture = Path(probe.__file__).with_name("held_http_evidence.py").resolve()
                worker = real_popen([*args[:2], str(fixture), "--fixture-worker",
                                     str(server.server_port), worker_behavior], **kwargs)
                workers.append(worker)
                return worker

            real_wait = probe.wait_for_worker_result

            def wait_for_result(results, stage, deadline):
                if interrupt and stage == probe.TOKEN_STAGE:
                    self.assertTrue(entered_hold.wait(3), "worker never entered the held request")
                    raise KeyboardInterrupt
                real_wait(results, stage, deadline)

            try:
                with (patch.object(probe.subprocess, "Popen", side_effect=launch_fixture),
                      patch.object(probe, "HTTP_STAGE_TIMEOUT", self.BUDGET),
                      patch.object(probe, "wait_for_worker_result", side_effect=wait_for_result)):
                    start = time.monotonic()
                    failure = None
                    try:
                        form = urlencode({"code": CODE})
                        if worker_behavior == "no-read":
                            form = "code=" + "x" * (probe.WORKER_REQUEST_LIMIT // 2)
                        probe.supervise_http(TENANT, form)
                    except (probe.ProbeError, KeyboardInterrupt) as error:
                        failure = error
                    elapsed = time.monotonic() - start
                self.assertEqual(len(workers), 1)
                self.assertIsNotNone(workers[0].returncode, "supervisor returned before reaping")
                self.assertTrue(workers[0].stdin.closed and workers[0].stdout.closed)
                if held_path is not None:
                    self.assertTrue(entered_hold.is_set(), "worker never entered the held request")
                    self.assertFalse(release.is_set())
                return failure, elapsed, calls
            finally:
                release.set()
                server.shutdown()
                serving.join()

    def test_http_worker_launches_owned_process_for_each_platform(self):
        windows_python = "C:/Python311/python.exe"
        windows_venv = "C:/Lab/.venv/Scripts/python.exe"
        group_flag = 0x200
        for platform, executable, base_executable, command, options in (
            ("posix", "/lab/.venv/bin/python", "/usr/bin/python", "/lab/.venv/bin/python",
             {"start_new_session": True}),
            ("nt", windows_python, r"c:\PYTHON311\python.EXE", windows_python,
             {"creationflags": group_flag}),
            ("nt", windows_venv, windows_python, windows_python,
             {"creationflags": group_flag, "executable": windows_python,
              "env": {"PYTHONPATH": "offline-deps", "__PYVENV_LAUNCHER__": windows_venv}}),
        ):
            with self.subTest(platform=platform, executable=executable):
                env = {"PYTHONPATH": "offline-deps"}
                worker_os = SimpleNamespace(name=platform, environ=env, path=ntpath)
                worker_sys = SimpleNamespace(executable=executable,
                                             _base_executable=base_executable)
                with (patch.object(probe, "os", worker_os),
                      patch.object(probe, "sys", worker_sys),
                      patch.object(probe.subprocess, "CREATE_NEW_PROCESS_GROUP", group_flag,
                                   create=True),
                      patch.object(probe.subprocess, "Popen",
                                   return_value=sentinel.http_worker) as popen):
                    self.assertIs(probe.open_http_worker(), sentinel.http_worker)

                args = popen.call_args.args[0]
                self.assertEqual(args[:3], [command, "-B", "-c"])
                self.assertIn("'http_worker_main'", args[3])
                self.assertEqual(args[4:], [str(Path(probe.__file__).resolve())])
                self.assertEqual(popen.call_args.kwargs, {
                    "stdin": subprocess.PIPE, "stdout": subprocess.PIPE,
                    "stderr": subprocess.DEVNULL, **options,
                })
                self.assertEqual(env, {"PYTHONPATH": "offline-deps"})

    def test_production_worker_entry_point_rejects_an_invalid_tenant(self):
        worker = probe.open_http_worker()
        try:
            request = json.dumps(["invalid-tenant", urlencode({"code": CODE}),
                                  time.monotonic() + 3]).encode() + b"\n"
            output, _ = worker.communicate(request, timeout=3)
            self.assertEqual(output, b"")
            self.assertEqual(worker.returncode, 1)
        finally:
            probe.reap_http_worker(worker)

    def test_worker_success_uses_only_the_expected_requests(self):
        failure, _, calls = self.run_http_case()
        self.assertIsNone(failure)
        self.assertEqual(calls, [
            ("/token", None, urlencode({"code": CODE}).encode()),
            ("/graph", f"Bearer {TOKEN}", json.dumps(probe.HUNT).encode()),
        ])

    def test_held_http_stages_time_out_and_reap_before_release(self):
        for path, phase, behavior, stage, expected_paths in (
            ("/token", "headers", "", "Token", ["/token"]),
            ("/token", "body", "", "Token", ["/token"]),
            ("/token/close", "headers", "/token-close", "Token", ["/token", "/token/close"]),
            ("/graph", "headers", "", "Graph", ["/token", "/graph"]),
            ("/graph/close", "headers", "/graph-close", "Graph", ["/token", "/graph", "/graph/close"]),
        ):
            with self.subTest(path=path, phase=phase):
                failure, elapsed, calls = self.run_http_case(path, phase, behavior)
                self.assertEqual(str(failure), f"{stage} response exceeded the probe deadline.")
                self.assertGreaterEqual(elapsed, self.BUDGET)
                self.assertLess(elapsed, 3)
                self.assertEqual([path for path, _, _ in calls], expected_paths)

    def test_graph_success_requires_the_worker_to_exit_before_its_deadline(self):
        failure, elapsed, calls = self.run_http_case(worker_behavior="hold-exit")
        self.assertEqual(str(failure), "Graph response exceeded the probe deadline.")
        self.assertLess(elapsed, 3)
        self.assertEqual([path for path, _, _ in calls], ["/token", "/graph"])

    def test_worker_waits_retry_short_slices_until_the_absolute_deadline(self):
        for method, stage, ready_result, slice_timeout in (
            ("get", probe.TOKEN_STAGE, probe.WORKER_OK, Empty()),
            ("wait", probe.GRAPH_STAGE, 0, subprocess.TimeoutExpired("worker", 0.1)),
        ):
            for outcome in ("ready", "exhausted", "late-ready"):
                with self.subTest(method=method, outcome=outcome):
                    elapsed = 0.0
                    waits = []

                    def wait(*, timeout):
                        nonlocal elapsed
                        waits.append(timeout)
                        elapsed += timeout
                        if len(waits) == 2 and outcome == "ready":
                            return ready_result
                        if len(waits) == 3 and outcome == "late-ready":
                            return ready_result
                        raise slice_timeout

                    clock = SimpleNamespace(monotonic=lambda: elapsed)
                    worker = SimpleNamespace(**{method: wait})
                    with patch.object(probe, "time", clock):
                        if method == "get":
                            wait_for_stage = probe.wait_for_worker_result
                            args = (worker, stage, 0.25)
                        else:
                            wait_for_stage = probe.wait_for_worker_exit
                            args = (worker, 0.25)
                        if outcome == "ready":
                            wait_for_stage(*args)
                            self.assertEqual(waits, [0.1, 0.1])
                        else:
                            with self.assertRaisesRegex(probe.ProbeError,
                                                        f"^{stage} response exceeded"):
                                wait_for_stage(*args)
                            self.assertEqual(len(waits), 3)
                            self.assertEqual(waits[:2], [0.1, 0.1])
                            self.assertAlmostEqual(waits[2], 0.05)
                            self.assertAlmostEqual(elapsed, 0.25)

    def test_over_budget_launch_does_not_send_credentials(self):
        class RecordingPipe(BytesIO):
            sent = None

            def write(self, value):
                self.sent = value
                return super().write(value)

        clock = SimpleNamespace(monotonic=lambda: 0)
        process = SimpleNamespace(stdin=RecordingPipe(), stdout=BytesIO())

        def launch_late():
            clock.monotonic = lambda: self.BUDGET + 1
            return process

        with (patch.object(probe, "time", clock),
              patch.object(probe, "open_http_worker", side_effect=launch_late),
              patch.object(probe, "HTTP_STAGE_TIMEOUT", self.BUDGET),
              patch.object(probe, "reap_http_worker") as reap,
              self.assertRaisesRegex(probe.ProbeError, "^Token response exceeded")):
            probe.supervise_http(TENANT, urlencode({"code": CODE}))
        self.assertIsNone(process.stdin.sent)
        self.assertTrue(process.stdin.closed and process.stdout.closed)
        reap.assert_called_once_with(process)

    def test_interrupt_cancels_and_reaps_http_without_dispatching_graph(self):
        failure, elapsed, calls = self.run_http_case("/token", "headers", interrupt=True)
        self.assertIsInstance(failure, KeyboardInterrupt)
        self.assertLess(elapsed, 3)
        self.assertEqual([path for path, _, _ in calls], ["/token"])

    def test_unexpected_exit_and_unrecognized_output_are_redacted(self):
        for behavior in ("exit", "malformed"):
            with self.subTest(behavior=behavior):
                failure, _, calls = self.run_http_case(worker_behavior=behavior)
                self.assertEqual(str(failure), "Token exchange or bearer setup failed.")
                self.assertEqual(calls, [])

    def test_partial_status_and_blocked_input_are_bounded(self):
        for behavior in ("partial", "no-read"):
            with self.subTest(behavior=behavior):
                failure, elapsed, calls = self.run_http_case(worker_behavior=behavior)
                self.assertEqual(str(failure), "Token response exceeded the probe deadline.")
                self.assertLess(elapsed, 3)
                self.assertEqual(calls, [])


if __name__ == "__main__":
    unittest.main()
