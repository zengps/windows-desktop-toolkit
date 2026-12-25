"""omp -> axo: key replacement only; channel history/identity belongs to axo.

python omp-bridge-axo.py [listen_port] [upstream_host:port] [--target axo|axo-copy|axo-server-dev]
python omp-bridge-axo.py --check [--target axo|axo-copy|axo-server-dev] [--db PATH] [--config PATH]

The server development target requires its pinned HTTPS public model hostname
and receives its ordinary service key over stdin, never via argv or environment.
It uses no history module, device salt, tool rewriting, or Any identity logic.
"""

import argparse
from contextlib import contextmanager
import http.client
import http.server
import json
import os
from pathlib import Path
import select
import socket
import sqlite3
import sys
import threading
import ssl
import time
from urllib.parse import urlsplit

HERE = Path(__file__).resolve().parent
DEFAULT_DB = r'D:\APP\axo\runtime\data\axo.db'
DEFAULT_CONFIG = r'D:\APP\axo\runtime\data\axo.json'
DEFAULT_UPSTREAM = '127.0.0.1:18892'
PROCESS_STARTED_AT = time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())
HOP_BY_HOP = {'connection', 'keep-alive', 'proxy-authenticate',
              'proxy-authorization', 'te', 'trailer', 'trailers',
              'transfer-encoding', 'upgrade', 'host', 'content-length'}


class ConfigurationError(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code



class _ClientDisconnected(OSError):
    pass

def read_gateway_key(db_path, config_path):
    """Return (id, key) only for one live enabled omp row with profile omp.

    Read afresh for every request. A missing/ambiguous row or an unreadable DB
    never falls back to the client's production key or a cached disabled key.
    """
    try:
        uri = Path(db_path).resolve().as_uri() + '?mode=ro'
        conn = sqlite3.connect(uri, uri=True, timeout=1)
        try:
            rows = conn.execute(
                'SELECT id, "key" FROM api_keys '
                "WHERE name='omp' AND status='enabled' AND deleted_at=0").fetchall()
        finally:
            conn.close()
    except (OSError, sqlite3.Error, ValueError) as exc:
        raise ConfigurationError('database_unreadable',
                                 'Cannot read the axo api_keys database.') from exc
    if len(rows) != 1:
        raise ConfigurationError('omp_key_count',
                                 'Expected exactly one enabled, nondeleted axo key named omp; found %d.' % len(rows))
    key_id, key = rows[0]
    if not isinstance(key_id, int) or key_id <= 0 or not isinstance(key, str) or not key.strip() or key != key.strip() or '\r' in key or '\n' in key:
        raise ConfigurationError('omp_key_invalid', 'The selected axo omp key is invalid.')
    try:
        with open(config_path, encoding='utf-8') as stream:
            config = json.load(stream)
    except (OSError, ValueError, UnicodeError) as exc:
        raise ConfigurationError('config_unreadable', 'Cannot read axo.json.') from exc
    if (not isinstance(config, dict) or type(config.get('version')) is not int
            or config['version'] != 1
            or any(not isinstance(config.get(name), dict)
                   for name in ('accounts', 'api_key_profiles'))):
        raise ConfigurationError('config_invalid', 'axo.json must be a version 1 configuration with object maps.')
    if config['api_key_profiles'].get(str(key_id)) != 'omp':
        raise ConfigurationError('client_profile_not_omp',
                                 'axo.json must set api_key_profiles[%s] to omp for the selected key.' % key_id)
    return key_id, key


def health_fields(db_path, config_path, target='axo', upstream=DEFAULT_UPSTREAM):
    fields = {'ok': 'bridge', 'upstream': target, 'history_managed_by': 'channel',
              'history_compatibility': False}
    if target == 'axo-copy':
        fields['upstream_endpoint'] = upstream
    try:
        key_id, _ = read_gateway_key(db_path, config_path)
        fields.update(omp_key='ok', omp_key_id=key_id, client_profile='omp')
    except ConfigurationError as exc:
        fields.update(omp_key='invalid', axo_configuration_error=str(exc),
                      axo_configuration_error_code=exc.code)
    return fields
def _check_error(args, exc):
    fields = {'upstream': args.target, 'upstream_endpoint': args.upstream,
              'omp_key': 'invalid', 'axo_configuration_error': str(exc),
              'axo_configuration_error_code': exc.code}
    print(json.dumps(fields), flush=True)
    return 1


def read_server_key(stream):
    raw = stream.readline(4097)
    if len(raw) > 4096 or not raw.endswith(b'\n'):
        raise ConfigurationError('server_service_key_invalid', 'The AXO server service key input is invalid.')
    key = raw[:-1]
    if key.endswith(b'\r'):
        key = key[:-1]
    if len(key) < 16 or any(value < 0x21 or value > 0x7e for value in key):
        raise ConfigurationError('server_service_key_invalid', 'The AXO server service key input is invalid.')
    return key.decode('ascii')


def server_health_fields(target, upstream):
    return {'ok': 'bridge', 'upstream': target, 'upstream_endpoint': 'https://' + upstream,
            'upstream_tls': True, 'server_service_key': 'ok',
            'client_profile': 'public-unified', 'history_managed_by': 'channel',
            'history_compatibility': False}


def service_key(args, stdin):
    if args.target == 'axo-server-dev':
        if (not args.https or not args.server_key_stdin
                or args.upstream != 'gateway.example.invalid:443'
                or args.db != DEFAULT_DB or args.config != DEFAULT_CONFIG):
            raise ConfigurationError('server_target_invalid', 'The server development target requires its fixed HTTPS endpoint and stdin service key.')
        return read_server_key(stdin.buffer)
    if args.https or args.server_key_stdin:
        raise ConfigurationError('target_options_invalid', 'HTTPS and stdin service-key options are only valid for axo-server-dev.')
    _, key = read_gateway_key(args.db, args.config)
    return key


def health_for_target(args):
    if args.target == 'axo-server-dev':
        return server_health_fields(args.target, args.upstream)
    return health_fields(args.db, args.config, args.target, args.upstream)

def use_gateway_key(headers, key):
    found = False
    for name in list(headers):
        low = name.lower()
        if low == 'x-api-key':
            if not headers[name].strip():
                raise ValueError('A nonempty client API key is required.')
            headers[name] = key
            found = True
        elif low == 'authorization':
            scheme, _, credential = headers[name].partition(' ')
            if scheme.lower() != 'bearer' or not credential.strip():
                raise ValueError('Client Authorization must contain a Bearer API key.')
            headers[name] = 'Bearer ' + key
            found = True
    if not found:
        raise ValueError('Client Authorization Bearer or x-api-key is required.')


def hop_headers(headers):
    blocked = set(HOP_BY_HOP)
    for name, value in headers:
        if name.lower() == 'connection':
            blocked.update(part.strip().lower() for part in value.split(','))
    return blocked


def log(message):
    print('%s %s' % (time.strftime('%Y-%m-%d %H:%M:%S'), message), flush=True)


class ForwardStats:
    """Per-listener transport counts. A fully relayed HTTP error is also complete."""

    def __init__(self):
        self._lock = threading.Lock()
        self._started = self._completed = self._failed = 0

    @contextmanager
    def track(self):
        completed = False
        with self._lock:
            self._started += 1
        try:
            yield  # No lock during upstream or downstream I/O.
            completed = True
        finally:
            with self._lock:
                if completed:
                    self._completed += 1
                else:
                    self._failed += 1

    def snapshot(self):
        with self._lock:
            return {'active_requests': self._started - self._completed - self._failed,
                    'requests_started': self._started, 'requests_completed': self._completed,
                    'requests_failed': self._failed, 'process_started_at': PROCESS_STARTED_AT}


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, fmt, *args):
        pass

    def handle_one_request(self):
        try:
            super().handle_one_request()
        except (ConnectionResetError, ConnectionAbortedError, BrokenPipeError):
            self.close_connection = True

    def _send_json(self, status, fields):
        body = (json.dumps(fields) + '\n').encode('utf-8')
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(body)))
        if self.close_connection:
            self.send_header('Connection', 'close')
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if urlsplit(self.path).path == '/health':
            fields = health_for_target(self.server.args)
            fields.update(self.server.forward_stats.snapshot())
            self._send_json(200, fields)
        else:
            self._forward()

    def do_POST(self):
        self._forward()

    def _reject(self, status, code, message):
        self.close_connection = True
        self._send_json(status, {'type': 'error', 'error': {
            'type': 'axo_bridge_error', 'code': code, 'message': message}})

    def _forward(self):
        route = urlsplit(self.path)
        if (route.scheme or route.netloc
                or not route.path.startswith(('/v1/', '/anthropic/v1/'))):
            self._reject(404, 'not_found', 'Only /v1/... and /anthropic/v1/... LLM paths are forwarded.')
            return
        # No JSON decoding, decompression, history cleaning or identity rewriting.
        lengths = self.headers.get_all('Content-Length', [])
        if self.headers.get('Transfer-Encoding') or len(lengths) > 1:
            self._reject(400, 'request_framing', 'A single Content-Length is required; chunked requests are unsupported.')
            return
        try:
            length = int(lengths[0]) if lengths else 0
            if length < 0:
                raise ValueError()
        except ValueError:
            self._reject(400, 'request_framing', 'Invalid Content-Length.')
            return
        try:
            key = self.server.server_key if self.server.target == 'axo-server-dev' else service_key(self.server.args, sys.stdin)
        except ConfigurationError as exc:
            log('local configuration rejection: %s' % exc.code)
            self._reject(503, exc.code, str(exc))
            return
        blocked = hop_headers(self.headers.items())
        out = {name: value for name, value in self.headers.items()
               if name.lower() not in blocked}
        try:
            use_gateway_key(out, key)
        except ValueError as exc:
            self._reject(401, 'client_auth_required', str(exc))
            return
        raw = self.rfile.read(length) if length else b''
        if len(raw) != length:
            self._reject(400, 'request_framing', 'Incomplete request body.')
            return
        out['Content-Length'] = str(length)
        conn = (http.client.HTTPSConnection(self.server.host, self.server.port, timeout=900,
                                             context=self.server.ssl_context)
                if self.server.use_https else http.client.HTTPConnection(self.server.upstream, timeout=900))
        response = None
        try:
            # HTTPConnection.request would add Accept-Encoding: identity when absent.
            conn.putrequest(self.command, self.path, skip_accept_encoding=True)
            for name, value in out.items():
                conn.putheader(name, value)
            # endheaders is the first upstream I/O; count through the last downstream write.
            with self.server.forward_stats.track():
                conn.endheaders(raw)
                self._wait_upstream_or_client_close(conn, timeout=900.0)
                with conn.getresponse() as response:
                    self._relay_response(response)
        except _ClientDisconnected:
            self.close_connection = True
        except (OSError, http.client.HTTPException, ValueError):
            if response is None:
                log('upstream connection failed')
                self._reject(502, 'upstream_error', 'axo bridge upstream error.')
            else:
                self.close_connection = True  # Never append a JSON error to a partial response.
        finally:
            conn.close()

    def _wait_upstream_or_client_close(self, conn, timeout=900.0):
        upstream_sock = conn.sock
        client_sock = self.connection
        if upstream_sock is None or client_sock is None:
            return
        deadline = time.monotonic() + timeout
        watch_client = True
        while True:
            if self.server.use_https and hasattr(upstream_sock, 'pending') and upstream_sock.pending() > 0:
                return
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError('upstream response header timeout')
            watched = [upstream_sock, client_sock] if watch_client else [upstream_sock]
            readable, _, errored = select.select(watched, [], watched, remaining)
            if upstream_sock in readable or upstream_sock in errored:
                return
            if watch_client and (client_sock in readable or client_sock in errored):
                if client_sock in errored:
                    raise _ClientDisconnected()
                try:
                    peek = client_sock.recv(1, socket.MSG_PEEK)
                except OSError:
                    raise _ClientDisconnected()
                if not peek:
                    raise _ClientDisconnected()
                watch_client = False

    def _relay_response(self, response):
        self.send_response(response.status)
        response_headers = response.getheaders()
        blocked = hop_headers(response_headers)
        for name, value in response_headers:
            if name.lower() not in blocked:
                self.send_header(name, value)
        has_body = response.status not in (204, 304) and response.status >= 200
        length = response.getheader('Content-Length')
        chunked = has_body and (response.chunked or length is None)
        if has_body and length is not None and not chunked:
            self.send_header('Content-Length', length)
        elif chunked:
            self.send_header('Transfer-Encoding', 'chunked')
        self.end_headers()
        while has_body:
            chunk = response.read1(65536)
            if not chunk:
                if response.length:  # read1 can return EOF before the declared length.
                    raise http.client.IncompleteRead(b'', response.length)
                break
            if chunked:
                self.wfile.write(b'%x\r\n%s\r\n' % (len(chunk), chunk))
            else:
                self.wfile.write(chunk)
            self.wfile.flush()
        if chunked:
            self.wfile.write(b'0\r\n\r\n')
            self.wfile.flush()


class Bridge(http.server.ThreadingHTTPServer):
    allow_reuse_address = False
    daemon_threads = True

    def __init__(self, address, upstream=DEFAULT_UPSTREAM,
                 db_path=DEFAULT_DB, config_path=DEFAULT_CONFIG, target='axo',
                 args=None, server_key=None):
        if args is None:
            args = type('LocalArgs', (), {
                'target': target, 'upstream': upstream, 'db': db_path,
                'config': config_path, 'https': False, 'server_key_stdin': False})()
        self.upstream = upstream
        self.host, port = upstream.rsplit(':', 1)
        self.port = int(port)
        self.use_https = bool(args and args.https)
        self.ssl_context = ssl.create_default_context() if self.use_https else None
        self.db_path = db_path
        self.config_path = config_path
        self.target = target
        self.args = args
        self.server_key = server_key
        self.forward_stats = ForwardStats()
        super().__init__(address, Handler)


def _configure_logs(target='axo'):
    for name, filename in (('stdout', 'omp-bridge-%s.log' % target),
                           ('stderr', 'omp-bridge-%s.err' % target)):
        stream = getattr(sys, name)
        if stream is None:
            path = HERE / filename
            try:
                if path.stat().st_size > 8 * 1024 * 1024:
                    os.replace(path, str(path) + '.1')
            except OSError:
                pass
            setattr(sys, name, open(path, 'a', encoding='utf-8', buffering=1))
        elif hasattr(stream, 'reconfigure'):
            stream.reconfigure(encoding='utf-8')


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('listen_port', nargs='?', type=int, default=18995)
    parser.add_argument('upstream', nargs='?', default=DEFAULT_UPSTREAM)
    parser.add_argument('--db', default=os.environ.get('OMP_BRIDGE_AXO_DB', DEFAULT_DB))
    parser.add_argument('--config', default=os.environ.get('OMP_BRIDGE_AXO_CONFIG', DEFAULT_CONFIG))
    parser.add_argument('--target', choices=('axo', 'axo-copy', 'axo-server-dev'), default='axo',
                        help='Bridge health identity and log name; defaults remain the original axo.')
    parser.add_argument('--https', action='store_true', help='Require verified HTTPS for the fixed AXO server endpoint.')
    parser.add_argument('--server-key-stdin', action='store_true', help='Read the server service key from one stdin line; never from argv or environment.')
    parser.add_argument('--check', action='store_true', help='Check local key/profile only; no listener or upstream request.')
    args = parser.parse_args(argv)
    _configure_logs(args.target)
    try:
        key = service_key(args, sys.stdin)
    except ConfigurationError as exc:
        if args.check:
            return _check_error(args, exc)
        log('axo startup refused: %s: %s' % (exc.code, exc))
        return 1
    if args.check:
        fields = health_for_target(args)
        print(json.dumps(fields), flush=True)
        return 0 if fields.get('server_service_key', fields.get('omp_key')) == 'ok' else 1
    try:
        server = Bridge(('127.0.0.1', args.listen_port), args.upstream, args.db, args.config,
                        args.target, args, key if args.target == 'axo-server-dev' else None)
    except OSError as exc:
        log('cannot bind port %d (%s); no other process was stopped' % (args.listen_port, exc))
        return 1
    log('omp bridge on 127.0.0.1:%d -> %s %s pid=%d; history managed by channel'
        % (server.server_port, args.target, args.upstream, os.getpid()))
    with server:
        server.serve_forever()
    return 0


if __name__ == '__main__':
    sys.exit(main())
