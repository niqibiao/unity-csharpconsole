import json
import unittest
import urllib.error
from unittest.mock import patch

import _bootstrap  # noqa: F401
from csharpconsole_core.transport_http import (
    TransportError,
    get_bytes,
    post_binary,
    post_json,
    post_json_to_execute,
)


class _FakeResponse:
    def __init__(self, body=b"ok", charset="utf-8"):
        self._body = body
        self._charset = charset

    class _Headers:
        def __init__(self, charset):
            self._charset = charset

        def get_content_charset(self):
            return self._charset

    @property
    def headers(self):
        return self._Headers(self._charset)

    def read(self):
        return self._body

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


class TransportHttpTests(unittest.TestCase):
    @patch("urllib.request.urlopen")
    def test_post_json_returns_response_text(self, urlopen_mock):
        urlopen_mock.return_value = _FakeResponse(b"ok")
        result = post_json("http://127.0.0.1:14500/CSharpConsole", "health", {}, 2)
        self.assertEqual(result, "ok")
        urlopen_mock.assert_called_once()

    @staticmethod
    def health(version):
        data = {"ok": True, "packageVersion": version}
        return _FakeResponse(json.dumps({"ok": True, "dataJson": json.dumps(data)}).encode())

    @patch("urllib.request.urlopen")
    def test_repl_version_gate(self, urlopen_mock):
        for route in ("command", "batch", "refresh", "editor", "compile", "editor-compile", "runtime-compile", "completion", "execute"):
            for version in ("2.5.0", "3.6.0", "unknown", "2.6", None, "2.6.0", "2.6.9"):
                with self.subTest(route=route, version=version):
                    urlopen_mock.reset_mock()
                    urlopen_mock.side_effect = [self.health(version), _FakeResponse(b"ok")]
                    base = "http://127.0.0.1:14500/CSharpConsole"
                    payload = {"packageVersion": "2.6.0"}
                    def send():
                        if route == "execute":
                            return post_json_to_execute(base, payload, 2)
                        return post_json(base, route, payload, 2)
                    if version in ("2.6.0", "2.6.9"):
                        self.assertEqual(send(), "ok")
                        self.assertEqual(urlopen_mock.call_count, 2)
                        request = urlopen_mock.call_args[0][0]
                        self.assertEqual(request.full_url, base + "/" + route)
                        self.assertEqual(json.loads(request.data), payload)
                    else:
                        with self.assertRaisesRegex(TransportError, "Upgrade"):
                            send()
                        urlopen_mock.assert_called_once()
                    self.assertEqual(urlopen_mock.call_args_list[0][0][0].full_url, base + "/health/probe")

    @patch("urllib.request.urlopen")
    def test_legacy_service_does_not_receive_execution_or_an_unversioned_health_probe(self, urlopen_mock):
        urlopen_mock.side_effect = urllib.error.HTTPError("http://x/health/probe", 404, "Not Found", {}, None)
        with self.assertRaisesRegex(TransportError, "Upgrade"):
            post_json_to_execute("http://x", {"reset": True}, 2)
        urlopen_mock.assert_called_once()
        self.assertEqual(urlopen_mock.call_args[0][0].full_url, "http://x/health/probe")

    @patch("urllib.request.urlopen")
    def test_post_binary_uses_octet_stream(self, urlopen_mock):
        urlopen_mock.return_value = _FakeResponse(b"ok")
        post_binary("http://x", b"data", 2)
        request = urlopen_mock.call_args[0][0]
        # urllib capitalizes header keys: "Content-Type" -> "Content-type".
        self.assertEqual(request.headers.get("Content-type"), "application/octet-stream")
        self.assertEqual(request.data, b"data")

    @patch("urllib.request.urlopen")
    def test_transport_error_on_connection_failure(self, urlopen_mock):
        urlopen_mock.side_effect = urllib.error.URLError("connection refused")
        with self.assertRaises(TransportError):
            post_json("http://127.0.0.1:14500/CSharpConsole", "health", {}, 2)

    @patch("urllib.request.urlopen")
    def test_get_bytes_returns_raw_body(self, urlopen_mock):
        urlopen_mock.return_value = _FakeResponse(b"PK\x03\x04zip")
        self.assertEqual(get_bytes("https://builds.example/set.zip", 5), b"PK\x03\x04zip")
        self.assertEqual(urlopen_mock.call_args[0][0], "https://builds.example/set.zip")

    @patch("urllib.request.urlopen")
    def test_get_bytes_rejects_non_http_schemes(self, urlopen_mock):
        with self.assertRaises(TransportError):
            get_bytes("file:///etc/passwd", 5)
        urlopen_mock.assert_not_called()

    @patch("urllib.request.urlopen")
    def test_get_bytes_wraps_http_errors(self, urlopen_mock):
        urlopen_mock.side_effect = urllib.error.HTTPError("https://x/set.zip", 404, "Not Found", None, None)
        with self.assertRaisesRegex(TransportError, "404"):
            get_bytes("https://x/set.zip", 5)


if __name__ == "__main__":
    unittest.main()
