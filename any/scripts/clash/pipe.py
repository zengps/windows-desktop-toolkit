"""Bounded HTTP requests to the local mihomo controller, including named pipes.

Pipe I/O runs in a short-lived child: a stalled Windows file read cannot ignore
the caller's timeout or leave a background thread holding the pipe forever.
"""
import base64
import http.client
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import urllib.error
import urllib.request

VERGE = Path(os.path.expandvars(r"%APPDATA%\io.github.clash-verge-rev.clash-verge-rev"))
RUNTIME = VERGE / "clash-verge.yaml"
PIPE_FALLBACK = r"\\.\pipe\verge-mihomo"
MAX_BODY = 32 * 1024 * 1024


def runtime_control(runtime=None):
    import yaml
    data = yaml.safe_load(Path(runtime or RUNTIME).read_text(encoding="utf-8-sig"))
    if not isinstance(data, dict):
        raise ValueError("Controller config must be an object")
    return (str(data.get("external-controller") or "").strip(),
            str(data.get("external-controller-pipe") or PIPE_FALLBACK).strip(),
            str(data.get("secret") or ""))


def controller_pipe():
    return runtime_control()[1]


class _PipeReader(io.RawIOBase):
    def __init__(self, handle):
        self.handle = handle

    def readable(self):
        return True

    def readinto(self, buffer):
        try:
            return self.handle.readinto(buffer)
        except OSError as exc:
            if getattr(exc, "winerror", None) in (109, 232):
                return 0
            raise


class _ResponseSocket:
    def __init__(self, stream):
        self.stream = stream

    def makefile(self, *args, **kwargs):
        return self.stream


def read_response(stream):
    response = http.client.HTTPResponse(_ResponseSocket(stream))
    response.begin()
    if response.length is not None and response.length > MAX_BODY:
        raise ValueError("Controller response exceeds size limit")
    # With a known length, unbounded read() uses _safe_read and detects EOF.
    if response.length is not None:
        body = response.read()
    else:
        body = response.read(MAX_BODY + 1)
        if len(body) > MAX_BODY:
            raise ValueError("Controller response exceeds size limit")
    return response.status, body


def _exchange(pipe, packet):
    with open(pipe, "r+b", buffering=0) as handle:
        pending = memoryview(packet)
        while pending:
            written = handle.write(pending)
            if not written:
                raise OSError("Incomplete controller write")
            pending = pending[written:]
        with io.BufferedReader(_PipeReader(handle)) as stream:
            return read_response(stream)


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def request(method, path, body=None, timeout=8, runtime=None):
    if timeout <= 0 or not path.startswith("/") or any(c in method + path for c in "\r\n"):
        raise ValueError("Invalid controller request")
    endpoint, pipe, secret = runtime_control(runtime)
    if any(c in secret for c in "\r\n"):
        raise ValueError("Invalid controller secret")
    payload = b"" if body is None else json.dumps(body, ensure_ascii=True).encode("ascii")
    headers = {"Content-Type": "application/json", "Connection": "close"}
    if secret:
        headers["Authorization"] = "Bearer " + secret
    if endpoint:
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), _NoRedirect())
        req = urllib.request.Request("http://" + endpoint + path, data=payload if body is not None else None,
                                     headers=headers, method=method)
        try:
            response = opener.open(req, timeout=timeout)
        except urllib.error.HTTPError as exc:
            response = exc
        with response:
            data = response.read(MAX_BODY + 1)
            if len(data) > MAX_BODY:
                raise ValueError("Controller response exceeds size limit")
            return response.status, data
    head = "%s %s HTTP/1.1\r\nHost: localhost\r\n" % (method, path)
    head += "".join("%s: %s\r\n" % item for item in headers.items())
    head += "Content-Length: %d\r\n\r\n" % len(payload)
    packet = head.encode("utf-8") + payload
    wire = json.dumps({"pipe": pipe, "packet": base64.b64encode(packet).decode("ascii")})
    try:
        proc = subprocess.run([sys.executable, str(Path(__file__).resolve()), "--exchange"],
                              input=wire, capture_output=True, text=True, encoding="utf-8",
                              timeout=timeout, creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    except subprocess.TimeoutExpired:
        raise TimeoutError("Controller request timed out") from None
    if proc.returncode:
        raise RuntimeError("Controller transport failed: " + proc.stderr.strip()[:80])
    reply = json.loads(proc.stdout)
    return int(reply["status"]), base64.b64decode(reply["body"], validate=True)


def request_json(method, path, body=None, timeout=8, runtime=None):
    status, raw = request(method, path, body, timeout, runtime)
    if not 200 <= status < 300:
        raise RuntimeError("Controller HTTP %d" % status)
    data = json.loads(raw.decode("utf-8")) if raw else {}
    if not isinstance(data, dict):
        raise ValueError("Controller response must be an object")
    return status, data


if __name__ == "__main__":
    if sys.argv[1:] == ["--exchange"]:
        try:
            incoming = json.load(sys.stdin)
            status, raw = _exchange(incoming["pipe"], base64.b64decode(incoming["packet"], validate=True))
            print(json.dumps({"status": status, "body": base64.b64encode(raw).decode("ascii")}))
        except Exception as exc:
            # Paths and raw packets can contain secrets; report only the kind.
            sys.stderr.write(type(exc).__name__)
            sys.exit(1)
    else:
        status, data = request_json("GET", "/version")
        print("GET /version ->", status, data)
