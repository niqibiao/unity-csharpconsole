import unittest

import _bootstrap  # noqa: F401
import json
import urllib.parse

from csharpconsole_core.client_base import (
    compile_editor_request,
    compile_runtime_request,
    execute_compiled_payload,
    execute_editor_request,
    execute_runtime_request,
    generate_session_id,
    read_code_from_args,
    request_compile_set,
    wait_for_service_recovery,
)
from csharpconsole_core.response_parser import (
    parse_compile_only_http_response,
    parse_compile_set_http_response,
    parse_text_http_response,
)
from csharpconsole_core.transport_http import TransportError


def _ok_envelope(summary):
    return json.dumps({"ok": True, "stage": "bootstrap", "type": "ok", "summary": summary, "sessionId": "", "dataJson": "{}"})


def _ok_text_envelope(text="42", session_id="sid-1"):
    return json.dumps({
        "ok": True,
        "stage": "execute",
        "type": "ok",
        "summary": "OK",
        "sessionId": session_id,
        "dataJson": json.dumps({"text": text}),
    })


def _ok_compile_only_envelope():
    return json.dumps({
        "ok": True,
        "stage": "compile",
        "type": "ok",
        "summary": "Compile succeeded",
        "sessionId": "",
        "dataJson": json.dumps({"dllBase64": "AAAA", "className": "EphemeralScript_1", "error": ""}),
    })


class ClientBaseTests(unittest.TestCase):
    def test_request_compile_set_sends_the_zip_for_the_target_player(self):
        calls = []

        def post_binary(url, body, timeout):
            calls.append((url, body))
            return _ok_envelope("Registered")

        result = request_compile_set(post_binary, parse_compile_set_http_response, "http://127.0.0.1:14500/CSharpConsole", "10.0.0.5", 15500, b"zip")
        self.assertTrue(result["ok"])
        url, body = calls[0]
        parsed = urllib.parse.urlsplit(url)
        self.assertEqual(parsed.path, "/CSharpConsole/compile-set")
        self.assertEqual(urllib.parse.parse_qs(parsed.query), {"targetIP": ["10.0.0.5"], "targetPort": ["15500"]})
        self.assertEqual(body, b"zip")

    def test_request_compile_set_skip_sends_no_zip(self):
        calls = []

        def post_binary(url, body, timeout):
            calls.append((url, body))
            return _ok_envelope("Skipped")

        request_compile_set(post_binary, parse_compile_set_http_response, "http://127.0.0.1:14500/CSharpConsole", "10.0.0.5", 15500, None)
        url, body = calls[0]
        self.assertEqual(urllib.parse.parse_qs(urllib.parse.urlsplit(url).query)["skip"], ["true"])
        self.assertEqual(body, b"")

    def test_request_compile_set_reports_transport_failure(self):
        def post_binary(url, body, timeout):
            raise TransportError("connection refused")

        result = request_compile_set(post_binary, parse_compile_set_http_response, "http://127.0.0.1:14500/CSharpConsole", "10.0.0.5", 15500, b"zip")
        self.assertFalse(result["ok"])
        self.assertEqual(result["type"], "system_error")
        self.assertIn("connection refused", result["summary"])

    def test_generate_session_id_uses_explicit_value(self):
        self.assertEqual(generate_session_id('sid-1'), 'sid-1')

    def test_read_code_from_args_uses_inline_code(self):
        class Args:
            code = 'Debug.Log(1);'
            code_file = None
        self.assertEqual(read_code_from_args(Args()), 'Debug.Log(1);')

    def test_wait_for_service_recovery_returns_when_health_ready(self):
        def request_health():
            return {
                'ok': True,
                'data': {
                    'initialized': True,
                    'editorState': 'ready',
                    'operation': {'phase': 'ready'},
                },
                'summary': 'ok',
            }

        def current_mode_name():
            return 'editor'

        result = wait_for_service_recovery(request_health, current_mode_name, 1, poll_interval_seconds=0.01)
        self.assertTrue(result['ok'])
        self.assertEqual(result['summary'], 'Unity service recovered after refresh')

    def test_wait_for_service_recovery_returns_failed_phase(self):
        def request_health():
            return {
                'ok': True,
                'data': {
                    'operation': {'phase': 'failed', 'message': 'bad'},
                    'editorState': 'compiling',
                },
                'summary': 'bad',
            }

        def current_mode_name():
            return 'editor'

        result = wait_for_service_recovery(request_health, current_mode_name, 1, poll_interval_seconds=0.01)
        self.assertFalse(result['ok'])
        self.assertEqual(result['summary'], 'bad')

    def test_wait_for_service_recovery_times_out(self):
        def request_health():
            return {'ok': False, 'summary': 'still waiting'}

        def current_mode_name():
            return 'editor'

        result = wait_for_service_recovery(request_health, current_mode_name, 0.02, poll_interval_seconds=0.01)
        self.assertFalse(result['ok'])
        self.assertIn('Timed out waiting for Unity service recovery', result['summary'])

    def test_execute_requests_omit_ephemeral_by_default_and_include_when_enabled(self):
        recorded = []

        def post_json(route, payload, timeout):
            recorded.append((route, dict(payload)))
            return _ok_text_envelope("42", payload["uuid"])

        execute_editor_request(post_json, parse_text_http_response, lambda: "DEF", lambda: "using System;", "1+1", "sid-default")
        execute_editor_request(post_json, parse_text_http_response, lambda: "DEF", lambda: "using System;", "1+1", "sid-eph", ephemeral=True)

        execute_runtime_request(post_json, parse_text_http_response, lambda: "DEF", lambda: "", "127.0.0.1", 15500, "", "1+1", "rt-default")
        execute_runtime_request(post_json, parse_text_http_response, lambda: "DEF", lambda: "", "127.0.0.1", 15500, "", "1+1", "rt-eph", ephemeral=True)

        self.assertEqual(recorded[0][0], "editor")
        self.assertNotIn("ephemeral", recorded[0][1])
        self.assertEqual(recorded[1][0], "editor")
        self.assertIs(recorded[1][1]["ephemeral"], True)

        self.assertEqual(recorded[2][0], "compile")
        self.assertNotIn("ephemeral", recorded[2][1])
        self.assertEqual(recorded[3][0], "compile")
        self.assertIs(recorded[3][1]["ephemeral"], True)

    def test_direct_payload_preserves_class_names_and_reports_rejection_once(self):
        calls = []

        def post_execute(payload, timeout):
            calls.append(payload)
            if len(calls) < 4:
                return _ok_text_envelope("[REPL SESSION EXPIRED] ordinary data", "direct")
            return json.dumps({
                "ok": False, "stage": "execute", "type": "runtime_error", "sessionId": "direct",
                "summary": "Reset and rebuild", "dataJson": json.dumps({"text": "Reset and rebuild", "errorCode": "session_expired"}),
            })

        for index, name in enumerate(("Cls_0", "Cls_1", "Cls", "Cls_2")):
            result = execute_compiled_payload(post_execute, parse_text_http_response, lambda: "runtime", "direct", "AAAA", name)
            self.assertEqual(result["ok"], index < 3)
            self.assertEqual(calls[index], {"packageVersion": "2.6.0", "uuid": "direct", "reset": False, "dllBase64": "AAAA", "className": name})
        self.assertEqual(len(calls), 4)

    def test_compile_only_and_compiled_payload_forward_ephemeral_flag(self):
        recorded = []

        def post_json(route, payload, timeout):
            recorded.append((route, dict(payload)))
            return _ok_compile_only_envelope()

        def post_execute(payload, timeout):
            recorded.append(("execute", dict(payload)))
            return _ok_text_envelope("ok", payload["uuid"])

        compile_editor_request(post_json, parse_compile_only_http_response, lambda: "", lambda: "", "1+1", "ce-default")
        compile_editor_request(post_json, parse_compile_only_http_response, lambda: "", lambda: "", "1+1", "ce-eph", ephemeral=True)

        compile_runtime_request(post_json, parse_compile_only_http_response, lambda: "", lambda: "", "127.0.0.1", 15500, "", "1+1", "cr-default")
        compile_runtime_request(post_json, parse_compile_only_http_response, lambda: "", lambda: "", "127.0.0.1", 15500, "", "1+1", "cr-eph", ephemeral=True)

        execute_compiled_payload(post_execute, parse_text_http_response, lambda: "runtime", "ex-default", "AAAA", "Cls")
        execute_compiled_payload(post_execute, parse_text_http_response, lambda: "runtime", "ex-eph", "AAAA", "Cls", ephemeral=True)

        self.assertNotIn("ephemeral", recorded[0][1])
        self.assertIs(recorded[1][1]["ephemeral"], True)
        self.assertNotIn("ephemeral", recorded[2][1])
        self.assertIs(recorded[3][1]["ephemeral"], True)
        self.assertNotIn("ephemeral", recorded[4][1])
        self.assertIs(recorded[5][1]["ephemeral"], True)


if __name__ == '__main__':
    unittest.main()
