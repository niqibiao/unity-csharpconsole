import json as _json
import re
import urllib.error
import urllib.request


PACKAGE_VERSION = "2.6.0"
_VERSIONED_ROUTES = {"command", "batch", "refresh", "editor", "compile", "editor-compile", "runtime-compile", "completion", "execute"}


class TransportError(Exception):
    """Raised when an HTTP request to the console service fails at the transport layer."""


def _post(url, data=None, json=None, content_type="application/json", timeout_seconds=30):
    if json is not None:
        body = _json.dumps(json).encode("utf-8")
    elif data is None:
        body = b""
    elif isinstance(data, (bytes, bytearray)):
        body = bytes(data)
    else:
        body = str(data).encode("utf-8")

    request = urllib.request.Request(
        url,
        data=body,
        headers={"Content-Type": content_type},
        method="POST",
    )
    raw, charset = _open(request, timeout_seconds)
    return raw.decode(charset or "utf-8")


def _open(request, timeout_seconds):
    try:
        with urllib.request.urlopen(request, timeout=timeout_seconds) as response:
            return response.read(), response.headers.get_content_charset()
    except urllib.error.HTTPError as e:
        # urlopen raises for non-2xx, mirroring requests' raise_for_status().
        raise TransportError(f"HTTP {e.code} {e.reason}") from e
    except OSError as e:
        # URLError (connection refused / DNS failure), socket timeout, etc.
        raise TransportError(str(getattr(e, "reason", e))) from e


def _require_compatible_service(base_url, timeout_seconds):
    # The 2.5 health handler evicts idle sessions; keep the preflight read-only.
    try:
        raw = _post(f"{base_url}/health/probe", timeout_seconds=timeout_seconds)
    except TransportError as exc:
        if isinstance(exc.__cause__, urllib.error.HTTPError) and exc.__cause__.code == 404:
            raise TransportError("No health probe endpoint (/health/probe). Upgrade the Editor package and rebuild the Player.") from exc
        raise
    try:
        envelope = _json.loads(raw)
        health = _json.loads(envelope["dataJson"])
        version = health.get("packageVersion")
        if (envelope.get("ok") is True and health.get("ok") is True
                and isinstance(version, str) and re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version)
                and version.split(".")[:2] == PACKAGE_VERSION.split(".")[:2]):
            return
    except (ValueError, KeyError, TypeError, AttributeError):
        version = None
    raise TransportError(f"Package version mismatch (core {PACKAGE_VERSION}, service {version or 'missing'}). "
                         "Upgrade the Editor package and rebuild the Player on the same major.minor line.")


def post_json(server_base_url, endpoint, payload, timeout_seconds):
    if endpoint in _VERSIONED_ROUTES:
        payload = dict(payload, packageVersion=PACKAGE_VERSION)
        _require_compatible_service(server_base_url, timeout_seconds)
    url = f"{server_base_url}/{endpoint}"
    return _post(url, json=payload, timeout_seconds=timeout_seconds)


def post_json_to_execute(execute_base_url, payload, timeout_seconds):
    return post_json(execute_base_url, "execute", payload, timeout_seconds)


def post_binary(url, body, timeout_seconds):
    return _post(url, data=body, content_type="application/octet-stream", timeout_seconds=timeout_seconds)


def is_http_url(url):
    return url.lower().startswith(("http://", "https://"))


def get_bytes(url, timeout_seconds):
    if not is_http_url(url):
        raise TransportError(f"Only http:// and https:// URLs can be downloaded: {url}")
    return _open(url, timeout_seconds)[0]
