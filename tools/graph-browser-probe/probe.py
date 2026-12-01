"""One-shot Microsoft Graph browser authentication lab probe."""

import argparse
from http.server import BaseHTTPRequestHandler, HTTPServer
import logging
import os
import re
import secrets
import socket
import subprocess
import sys
from threading import Timer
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


class ProbeError(Exception):
    """A fixed diagnostic safe to display to the operator."""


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


def run_probe(tenant, session, launch=open_browser, callback_timeout=CALLBACK_TIMEOUT):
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
    try:
        with session.post(f"{authority}/token", data=form,
                          headers={"Content-Type": "application/x-www-form-urlencoded",
                                   "Accept-Encoding": "identity"},
                          allow_redirects=False, timeout=HTTP_TIMEOUT, stream=True) as response:
            if response.status_code != 200:
                raise ProbeError(f"Token exchange failed (HTTP {response.status_code}).")
            token_body = bytearray()
            deadline = time.monotonic() + HTTP_TIMEOUT[1]
            while chunk := response.raw.read1(8192):
                if time.monotonic() >= deadline:
                    raise ProbeError("Token response exceeded the probe deadline.")
                token_body.extend(chunk)
                if len(token_body) > 64 * 1024:
                    raise ProbeError("Token response exceeded the probe limit.")
            client.parse_request_body_response(token_body.decode("utf-8"))
        url, headers, _ = client.add_token(GRAPH_URL, http_method="POST")
    except (requests.RequestException, OAuth2Error, ValueError, TypeError):
        raise ProbeError("Token exchange or bearer setup failed.") from None

    try:
        with session.post(url, headers=headers, json=HUNT, allow_redirects=False,
                          timeout=HTTP_TIMEOUT, stream=True) as response:
            if response.status_code != 200:
                raise ProbeError(f"Graph hunting read failed (HTTP {response.status_code}).")
    except requests.RequestException:
        raise ProbeError("Graph hunting request failed.") from None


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


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tenant-id", required=True, type=tenant_guid, metavar="GUID")
    parser.add_argument("--confirm-lab", required=True, action="store_true",
                        help="confirm the tenant and account are authorized for this lab")
    args = parser.parse_args(argv)
    logging.disable(sys.maxsize)
    try:
        with ProbeSession() as session:
            run_probe(args.tenant_id, session)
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

    print("Browser callback, token exchange, and delegated Graph hunting read succeeded (HTTP 200).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
