"""Run the standalone HTTP deadline regressions with synthetic loopback traffic.

Run with python -B held_http_evidence.py after installing the probe requirements.
The subprocess fixture exercises the production worker with the transport
redirected to the test server. No browser, Entra, or Graph endpoint is contacted.
"""

import atexit
import os
import sys
from threading import Event
import unittest

from requests.adapters import HTTPAdapter

import probe
from test_probe import CODE, TENANT


def fixture_worker(port, behavior):
    if behavior in ("exit", "malformed", "partial", "no-read"):
        if behavior != "no-read":
            sys.stdin.buffer.readline(probe.WORKER_REQUEST_LIMIT)
        if behavior == "malformed":
            print(CODE, flush=True)
        elif behavior == "partial":
            print("ok", end="", flush=True)
        if behavior in ("partial", "no-read"):
            Event().wait(8)
        os._exit(7)

    if behavior == "hold-exit":
        atexit.register(Event().wait, 8)

    class LoopbackAdapter(HTTPAdapter):
        def send(self, request, **kwargs):
            if request.url == probe.GRAPH_URL:
                path = "/graph"
            elif request.url == f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0/token":
                path = "/token"
            else:
                raise ValueError("Unexpected fixture destination.")
            request = request.copy()
            request.url = f"http://127.0.0.1:{port}{path}"
            send = super().send
            response = send(request, **kwargs)
            if behavior == path + "-close":
                close = response.close

                def close_held():
                    # The test server keeps this request gated until the supervisor returns.
                    held = request.copy()
                    held.url += "/close"
                    with send(held, **kwargs):
                        pass
                    close()

                response.close = close_held
            return response

    class LoopbackSession(probe.ProbeSession):
        def __init__(self):
            super().__init__()
            self.mount("https://", LoopbackAdapter())

    probe.HTTP_TIMEOUT = (4, 4)
    probe.ProbeSession = LoopbackSession
    return probe.http_worker_main()


if __name__ == "__main__":
    if len(sys.argv) == 4 and sys.argv[1] == "--fixture-worker":
        sys.exit(fixture_worker(int(sys.argv[2]), sys.argv[3]))
    unittest.main(module="test_probe", defaultTest="HttpDeadlineTests")
