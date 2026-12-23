"""Live registration regressions; set CSHARPCONSOLE_TEST_URL to an Editor service.

All requests must be rejected before registering a set. Fake players run on
localhost, so the Editor must run on this machine too.
"""

import contextlib
import io
import json
import os
import socket
import threading
import unittest
import urllib.parse
import urllib.request
import uuid
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


BASE_URL = os.environ.get("CSHARPCONSOLE_TEST_URL", "").rstrip("/")


@contextlib.contextmanager
def player(response, routes=None):
    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            if routes is not None:
                routes.append(self.path.split("/CSharpConsole/", 1)[-1])
            self.rfile.read(int(self.headers.get("Content-Length", 0)))
            reply = response if not self.path.endswith("/execute") else {
                "ok": True, "stage": "execute", "type": "ok", "dataJson": json.dumps({"text": "Reset Success!"})}
            payload = json.dumps(reply).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

        def log_message(self, *args):
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield server.server_port
    finally:
        server.shutdown()
        server.server_close()
        thread.join()


@unittest.skipUnless(BASE_URL, "set CSHARPCONSOLE_TEST_URL for live Editor tests")
class CompileSetHttpTests(unittest.TestCase):
    def register(self, port, *, skip=False):
        query = {"targetIP": "127.0.0.1", "targetPort": str(port)}
        body = b""
        if skip:
            query["skip"] = "true"
        else:
            stream = io.BytesIO()
            with zipfile.ZipFile(stream, "w") as archive:
                archive.writestr("build-guid.txt", uuid.uuid4().hex)
            body = stream.getvalue()
        request = urllib.request.Request(
            BASE_URL + "/compile-set?" + urllib.parse.urlencode(query),
            data=body, headers={"Content-Type": "application/octet-stream"},
        )
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.load(response)

    def assert_rejected(self, result, text):
        self.assertFalse(result["ok"], result)
        self.assertEqual("validation_error", result["type"])
        self.assertIn(text, result["summary"])

    def post(self, route, payload):
        request = urllib.request.Request(BASE_URL + "/" + route, data=json.dumps(payload).encode(),
                                         headers={"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.load(response)

    def test_unversioned_or_mixed_calls_fail_before_execution(self):
        for route in ("execute", "editor", "compile", "completion", "editor-compile", "runtime-compile", "command", "batch"):
            for version in (None, "2.5.0", "malformed"):
                with self.subTest(route=route, version=version):
                    payload = {"uuid": uuid.uuid4().hex, "reset": True}
                    if version is not None:
                        payload["packageVersion"] = version
                    result = self.post(route, payload)
                    self.assert_rejected(result, "Upgrade")
                    self.assertIn("[C#Console] Execution error:", json.loads(result["dataJson"])["text"])

    def test_player_preflight_precedes_reset_and_compile(self):
        for version in (None, "2.5.0", "2.6.0", "2.6.8"):
            health = {"ok": True, "packageVersion": version, "buildGuid": uuid.uuid4().hex}
            routes = []
            with player({"ok": True, "stage": "bootstrap", "dataJson": json.dumps(health)}, routes) as port:
                for reset in (True, False):
                    with self.subTest(version=version, reset=reset):
                        routes.clear()
                        result = self.post("compile", {"packageVersion": "2.6.3", "uuid": uuid.uuid4().hex,
                            "targetIP": "127.0.0.1", "targetPort": str(port), "reset": reset, "content": "1+1"})
                        if version in (None, "2.5.0"):
                            self.assertFalse(result["ok"])
                            self.assertIn("Upgrade", result["summary"])
                            self.assertEqual(routes, ["health/probe"])
                        elif reset:
                            self.assertTrue(result["ok"])
                            self.assertEqual(routes, ["health/probe", "execute"])
                        else:
                            self.assert_rejected(result, "ALIGNMENT REQUIRED")
                            self.assertEqual(routes, ["health/probe"])

    def test_unreachable_player_cannot_register_or_skip(self):
        # Reserve an unused port without listening; no other process can claim it.
        with socket.socket() as reserved:
            reserved.bind(("127.0.0.1", 0))
            for skip in (False, True):
                with self.subTest(skip=skip):
                    self.assert_rejected(
                        self.register(reserved.getsockname()[1], skip=skip),
                        "could not be reached",
                    )

    def test_invalid_health_cannot_register_or_skip(self):
        for response in (
            {"ok": True},
            {"ok": False, "dataJson": json.dumps({"ok": True})},
            {"ok": True, "dataJson": json.dumps({"ok": True, "isEditor": True})},
        ):
            with player(response) as port:
                for skip in (False, True):
                    with self.subTest(response=response, skip=skip):
                        self.assert_rejected(self.register(port, skip=skip), "health answered without valid player data")

    def test_incompatible_player_cannot_register_or_skip(self):
        for version in (None, "2.5.0", "invalid"):
            health = {"ok": True, "packageVersion": version, "buildGuid": uuid.uuid4().hex}
            with player({"ok": True, "dataJson": json.dumps(health)}) as port:
                for skip in (False, True):
                    self.assert_rejected(self.register(port, skip=skip), "Upgrade")

    def test_different_build_is_still_rejected(self):
        with player({"ok": True, "dataJson": json.dumps({"ok": True, "packageVersion": "2.6.8", "buildGuid": uuid.uuid4().hex})}) as port:
            self.assert_rejected(self.register(port), "but the player is build")

    def test_players_without_a_valid_build_identity_must_be_rebuilt(self):
        for guid in (None, "", "not-a-build-guid"):
            health = {"ok": True, "packageVersion": "2.6.0"}
            if guid is not None:
                health["buildGuid"] = guid
            with player({"ok": True, "dataJson": json.dumps(health)}) as port:
                for skip in (False, True):
                    with self.subTest(guid=guid, skip=skip):
                        self.assert_rejected(self.register(port, skip=skip), "rebuild the Player")


if __name__ == "__main__":
    unittest.main()
