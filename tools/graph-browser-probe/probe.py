"""One-shot Microsoft Graph browser authentication lab probe."""

import argparse
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import logging
import os
from pathlib import Path
from queue import Empty, SimpleQueue
import re
import secrets
import socket
import subprocess
import sys
from threading import Thread, Timer
import time
from urllib.parse import parse_qs
from uuid import UUID

import requests
from oauthlib.oauth2 import OAuth2Error, WebApplicationClient

CLIENT_ID = "14d82eec-204b-4c2f-b7e8-296a70dab67e"
SCOPE = "https://graph.microsoft.com/ThreatHunting.Read.All"
GRAPH_URL = "https://graph.microsoft.com/v1.0/security/runHuntingQuery"
HUNT = {
    "Query": "DeviceProcessEvents | where Timestamp > ago(1h) | take 1 | project Probe = 1",
    "Timespan": "PT1H",
}
CALLBACK_LIMIT = 16 * 1024
CALLBACK_TIMEOUT = 180
HTTP_TIMEOUT = (5, 15)
HTTP_STAGE_TIMEOUT = 15
HTTP_WAIT_SLICE = 0.1
HTTP_REAP_TIMEOUT = 0.5
TOKEN_STAGE = "Token"
GRAPH_STAGE = "Graph"
WORKER_OK = b"ok\n"
WORKER_FAILED = b"failed\n"
WORKER_DEADLINE = b"deadline\n"
WORKER_LIMIT = b"limit\n"
WORKER_RESULT_LIMIT = 16
WORKER_REQUEST_LIMIT = 4 * CALLBACK_LIMIT


class ProbeError(Exception):
    """A fixed diagnostic safe to display to the operator."""


class HttpProbeError(ProbeError):
    def __init__(self, stage, result):
        self.result = result
        if result == WORKER_DEADLINE:
            message = f"{stage} response exceeded the probe deadline."
        elif result == WORKER_LIMIT and stage == TOKEN_STAGE:
            message = "Token response exceeded the probe limit."
        elif re.fullmatch(rb"[1-5][0-9]{2}\n", result) and result != b"200\n":
            status = int(result)
            operation = "Token exchange" if stage == TOKEN_STAGE else "Graph hunting read"
            message = f"{operation} failed (HTTP {status})."
        elif stage == TOKEN_STAGE:
            message = "Token exchange or bearer setup failed."
        else:
            message = "Graph hunting request failed."
        super().__init__(message)


class CallbackHandler(BaseHTTPRequestHandler):
    def log_message(self, *_args):
        pass

    def reply(self, status, message):
        self.send_response(status)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Referrer-Policy", "no-referrer")
        self.send_header("Content-Length", str(len(message)))
        self.end_headers()
        self.wfile.write(message)

    def send_error(self, code, message=None, explain=None):
        # The default error page can echo an untrusted request target or method.
        self.reply(code, b"Callback request rejected.")

    def do_POST(self):
        self.close_connection = True
        if self.requestline.split()[1] != "/" or self.headers.get_all("Host") != [self.server.host]:
            self.send_error(400)
            return
        if (self.headers.get_all("Content-Type") != ["application/x-www-form-urlencoded"]
                or "Transfer-Encoding" in self.headers):
            self.send_error(400)
            return

        lengths = self.headers.get_all("Content-Length", [])
        if len(lengths) != 1 or not re.fullmatch(r"[0-9]{1,5}", lengths[0]):
            self.send_error(400)
            return
        length = int(lengths[0])
        if not 0 < length <= CALLBACK_LIMIT:
            self.send_error(413)
            return

        body = self.rfile.read(length)
        try:
            if len(body) != length or re.search(rb"%(?![0-9a-fA-F]{2})", body):
                raise ValueError
            form = parse_qs(body.decode("ascii"), keep_blank_values=True,
                            strict_parsing=True, errors="strict", max_num_fields=16)
            if any(len(values) != 1 for values in form.values()):
                raise ValueError
            state = form.get("state", [""])[0].encode()
            if not secrets.compare_digest(state, self.server.state.encode()):
                raise ValueError
            if ("code" in form) == ("error" in form):
                raise ValueError
            value = form.get("code", form.get("error"))[0]
            if not value or not value.isascii() or any(not 33 <= ord(c) <= 126 for c in value):
                raise ValueError
        except ValueError:
            self.send_error(400)
            return

        self.server.result = form["code"][0] if "code" in form else None
        self.server.complete = True
        self.reply(200, b"Callback received. Return to the probe for the result.")


class CallbackServer(HTTPServer):
    allow_reuse_address = False
    allow_reuse_port = False

    def __init__(self, state):
        super().__init__(("127.0.0.1", 0), CallbackHandler)
        self.host = f"localhost:{self.server_port}"
        self.redirect_uri = f"http://{self.host}/"
        self.state = state
        self.complete = False
        self.result = None

    def server_bind(self):
        if sys.platform == "win32":
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        super().server_bind()

    def get_request(self):
        connection, address = super().get_request()
        connection.settimeout(3)
        return connection, address

    def finish_request(self, request, client_address):
        # An absolute deadline also bounds slow clients that keep sending bytes.
        def interrupt_request():
            try:
                request.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

        timeout = max(0, min(3, self.deadline - time.monotonic()))
        timer = Timer(timeout, interrupt_request)
        timer.start()
        try:
            super().finish_request(request, client_address)
        finally:
            timer.cancel()
            timer.join()

    def handle_error(self, request, client_address):
        # Never print handler tracebacks or request fields.
        pass

    def wait_for_code(self, timeout):
        self.deadline = time.monotonic() + timeout
        while not self.complete:
            self.timeout = self.deadline - time.monotonic()
            if self.timeout <= 0:
                raise ProbeError("Timed out waiting for the browser callback.")
            self.handle_request()
        if self.result is None:
            raise ProbeError("The identity provider returned an authorization error.")
        return self.result


def open_browser(url):
    if sys.platform == "win32":
        os.startfile(url)
    else:
        opener = "open" if sys.platform == "darwin" else "xdg-open"
        browser = subprocess.Popen([opener, url], stdin=subprocess.DEVNULL,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            if browser.wait(timeout=0.25):
                raise ProbeError("Could not open the system browser.")
        except subprocess.TimeoutExpired:
            # Some desktop launchers stay alive for the lifetime of the browser.
            pass


def run_probe(tenant, session=None, launch=open_browser, callback_timeout=CALLBACK_TIMEOUT):
    authority = f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0"
    client = WebApplicationClient(CLIENT_ID)
    verifier = client.create_code_verifier(64)
    challenge = client.create_code_challenge(verifier, "S256")

    with CallbackServer(secrets.token_urlsafe(32)) as callback:
        redirect = callback.redirect_uri
        url = client.prepare_request_uri(
            f"{authority}/authorize", redirect_uri=redirect, scope=[SCOPE],
            state=callback.state, code_challenge=challenge, code_challenge_method="S256",
            response_mode="form_post",
        )
        try:
            launch(url)
        except (OSError, subprocess.SubprocessError):
            raise ProbeError("Could not open the system browser.") from None
        code = callback.wait_for_code(callback_timeout)

    form = client.prepare_request_body(
        code=code, redirect_uri=redirect, code_verifier=verifier, include_client_id=True,
    )
    if session is None:
        supervise_http(tenant, form)
    else:
        # Keep the injected in-process transport used by the offline request tests.
        headers = exchange_token(tenant, form, session, time.monotonic() + HTTP_STAGE_TIMEOUT)
        query_graph(headers, session, time.monotonic() + HTTP_STAGE_TIMEOUT)


def remaining_http(stage, deadline):
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise HttpProbeError(stage, WORKER_DEADLINE)
    return remaining


def check_http_status(stage, status):
    if status != 200:
        result = (f"{status}\n".encode("ascii")
                  if type(status) is int and 100 <= status <= 599 else WORKER_FAILED)
        raise HttpProbeError(stage, result)


def exchange_token(tenant, form, session, deadline):
    remaining_http(TOKEN_STAGE, deadline)
    url = f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token"
    client = WebApplicationClient(CLIENT_ID)
    try:
        with session.post(url, data=form,
                          headers={"Content-Type": "application/x-www-form-urlencoded",
                                   "Accept-Encoding": "identity"},
                          allow_redirects=False, timeout=HTTP_TIMEOUT, stream=True) as response:
            remaining_http(TOKEN_STAGE, deadline)
            check_http_status(TOKEN_STAGE, response.status_code)
            token_body = bytearray()
            while chunk := response.raw.read1(8192):
                remaining_http(TOKEN_STAGE, deadline)
                token_body.extend(chunk)
                if len(token_body) > 64 * 1024:
                    raise HttpProbeError(TOKEN_STAGE, WORKER_LIMIT)
            client.parse_request_body_response(token_body.decode("utf-8"))
        _, headers, _ = client.add_token(GRAPH_URL, http_method="POST")
    except (requests.RequestException, OAuth2Error, ValueError, TypeError):
        raise HttpProbeError(TOKEN_STAGE, WORKER_FAILED) from None
    remaining_http(TOKEN_STAGE, deadline)
    return headers


def query_graph(headers, session, deadline):
    remaining_http(GRAPH_STAGE, deadline)
    try:
        with session.post(GRAPH_URL, headers=headers, json=HUNT, allow_redirects=False,
                          timeout=HTTP_TIMEOUT, stream=True) as response:
            remaining_http(GRAPH_STAGE, deadline)
            check_http_status(GRAPH_STAGE, response.status_code)
    except requests.RequestException:
        raise HttpProbeError(GRAPH_STAGE, WORKER_FAILED) from None
    remaining_http(GRAPH_STAGE, deadline)


def open_http_worker():
    # Ctrl+C belongs to the parent, which cancels just this process.
    executable = sys.executable
    if os.name == "nt":
        options = {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP}
        if os.path.normcase(executable) != os.path.normcase(sys._base_executable):
            # Bypass the venv redirector so kill and wait target the HTTP worker.
            executable = sys._base_executable
            env = os.environ.copy()
            env["__PYVENV_LAUNCHER__"] = sys.executable
            options.update(executable=executable, env=env)
    else:
        options = {"start_new_session": True}
    entrypoint = "import runpy, sys; sys.exit(runpy.run_path(sys.argv[1])['http_worker_main']())"
    return subprocess.Popen([executable, "-B", "-c", entrypoint, str(Path(__file__).resolve())],
                            stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            stderr=subprocess.DEVNULL, **options)


def send_worker_message(stream, value):
    stream.write(json.dumps(value).encode("ascii") + b"\n")
    stream.flush()


def relay_http_worker(process, request, grants, results):
    # Pipe reads and writes may block even after the first byte arrives. The
    # supervisor waits on this thread's queue and can kill the process at any point.
    try:
        with process.stdin, process.stdout:
            send_worker_message(process.stdin, request)
            token_result = process.stdout.readline(WORKER_RESULT_LIMIT)
            results.put(token_result)
            if token_result == WORKER_OK:
                graph_deadline = grants.get()
                if graph_deadline is not None:
                    send_worker_message(process.stdin, graph_deadline)
                    results.put(process.stdout.readline(WORKER_RESULT_LIMIT))
    except (OSError, ValueError):
        pass
    finally:
        results.put(b"")


def wait_for_http(wait, timeout_error, stage, deadline):
    # Older Windows Python versions cannot interrupt these waits with Ctrl+C.
    while True:
        timeout = min(HTTP_WAIT_SLICE, remaining_http(stage, deadline))
        try:
            result = wait(timeout=timeout)
        except timeout_error:
            continue
        remaining_http(stage, deadline)
        return result


def wait_for_worker_result(results, stage, deadline):
    result = wait_for_http(results.get, Empty, stage, deadline)
    if result != WORKER_OK:
        raise HttpProbeError(stage, result)


def wait_for_worker_exit(process, deadline):
    exit_code = wait_for_http(process.wait, subprocess.TimeoutExpired, GRAPH_STAGE, deadline)
    if exit_code:
        raise HttpProbeError(GRAPH_STAGE, WORKER_FAILED)


def reap_http_worker(process):
    if process.poll() is not None:
        return
    try:
        process.kill()
    except OSError:
        pass
    try:
        process.wait(timeout=HTTP_REAP_TIMEOUT)
    except subprocess.TimeoutExpired:
        raise ProbeError("Could not confirm the HTTP worker stopped.") from None


def supervise_http(tenant, form):
    grants, results = SimpleQueue(), SimpleQueue()
    token_deadline = time.monotonic() + HTTP_STAGE_TIMEOUT
    process = relay = None
    try:
        process = open_http_worker()
        remaining_http(TOKEN_STAGE, token_deadline)
        relay = Thread(target=relay_http_worker,
                       args=(process, (tenant, form, token_deadline), grants, results), daemon=True)
        relay.start()
        wait_for_worker_result(results, TOKEN_STAGE, token_deadline)

        graph_deadline = time.monotonic() + HTTP_STAGE_TIMEOUT
        grants.put(graph_deadline)
        wait_for_worker_result(results, GRAPH_STAGE, graph_deadline)
        wait_for_worker_exit(process, graph_deadline)
    finally:
        grants.put(None)
        if process is not None:
            try:
                reap_http_worker(process)
            finally:
                if relay is None or relay.ident is None:
                    process.stdin.close()
                    process.stdout.close()
                else:
                    relay.join(timeout=HTTP_REAP_TIMEOUT)
            if relay is not None and relay.is_alive():
                raise ProbeError("Could not finish the HTTP worker cleanup.")


def send_worker_result(stream, result):
    stream.write(result)
    stream.flush()


def worker_http_stages(output):
    request = sys.stdin.buffer.readline(WORKER_REQUEST_LIMIT)
    if not request.endswith(b"\n"):
        return
    tenant, form, deadline = json.loads(request)
    tenant = tenant_guid(tenant)
    try:
        remaining_http(TOKEN_STAGE, deadline)
        with ProbeSession() as session:
            headers = exchange_token(tenant, form, session, deadline)
        remaining_http(TOKEN_STAGE, deadline)
        send_worker_result(output, WORKER_OK)

        # The bearer stays here. Only the parent can grant and time the Graph stage.
        grant = sys.stdin.buffer.readline(WORKER_RESULT_LIMIT * 4)
        if not grant.endswith(b"\n"):
            return
        deadline = json.loads(grant)
        remaining_http(GRAPH_STAGE, deadline)
        with ProbeSession() as session:
            query_graph(headers, session, deadline)
        remaining_http(GRAPH_STAGE, deadline)
    except HttpProbeError as error:
        send_worker_result(output, error.result)
        return
    send_worker_result(output, WORKER_OK)


def http_worker_main():
    logging.disable(sys.maxsize)
    # Reserve the anonymous stdout pipe for fixed status records only.
    with (os.fdopen(os.dup(sys.stdout.fileno()), "wb") as output,
          open(os.devnull, "wb") as quiet):
        os.dup2(quiet.fileno(), sys.stdout.fileno())
        try:
            worker_http_stages(output)
        except (Exception, KeyboardInterrupt):
            return 1
    return 0


def tenant_guid(value):
    if not re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", value):
        raise argparse.ArgumentTypeError("expected a lab tenant GUID")
    tenant = UUID(value)
    if not tenant.int:
        raise argparse.ArgumentTypeError("expected a nonzero lab tenant GUID")
    return str(tenant)


class ProbeSession(requests.Session):
    def __init__(self):
        super().__init__()
        self.trust_env = False

    def get_redirect_target(self, response):
        # Also suppress Requests' next-request preparation, which reads redirect bodies.
        return None


class ProbeArgumentParser(argparse.ArgumentParser):
    def error(self, _message):
        self.print_usage(sys.stderr)
        self.exit(2, "Invalid arguments. See --help.\n")


def main(argv=None):
    parser = ProbeArgumentParser(prog="probe.py", description=__doc__)
    parser.add_argument("--tenant-id", required=True, type=tenant_guid, metavar="GUID")
    parser.add_argument("--confirm-lab", required=True, action="store_true",
                        help="confirm the tenant and account are authorized for this lab")
    args = parser.parse_args(argv)
    previous_disable = logging.root.manager.disable
    try:
        logging.disable(sys.maxsize)
        run_probe(args.tenant_id)
    except KeyboardInterrupt:
        print("Probe canceled.", file=sys.stderr)
        return 130
    except ProbeError as error:
        print(error, file=sys.stderr)
        return 1
    except Exception:
        # Library and OS exceptions can contain request or response data.
        print("Probe failed unexpectedly.", file=sys.stderr)
        return 1
    finally:
        logging.disable(previous_disable)

    print("Browser callback, token exchange, and delegated Graph hunting read succeeded (HTTP 200).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
