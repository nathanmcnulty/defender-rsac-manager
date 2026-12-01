import base64
from contextlib import redirect_stderr, redirect_stdout
import hashlib
from http.client import HTTPConnection
from io import BytesIO, StringIO
import json
import threading
import unittest
from unittest.mock import patch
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
                with (patch.object(probe, "ProbeSession", return_value=session),
                      patch.object(probe, "run_probe", side_effect=lambda tenant, client: run_probe(
                          tenant, client, launch=provider.launch, callback_timeout=3)),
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

    def test_lab_confirmation_and_guid_are_required(self):
        for options in ([], ["--tenant-id", TENANT], ["--tenant-id", "common", "--confirm-lab"]):
            with self.subTest(options=options), redirect_stderr(StringIO()):
                with self.assertRaises(SystemExit) as error:
                    probe.main(options)
                self.assertEqual(error.exception.code, 2)


if __name__ == "__main__":
    unittest.main()
