"""Offline contract tests: temporary SQLite/JSON and loopback-only HTTP fixtures.

D:/APP/Python/python.exe -m unittest discover -s tests -p test_axo_payload.py -v
No production DB, listener 18995, gateway process or external service is used.
"""

from contextlib import closing, redirect_stdout
import gzip
import http.client
import http.server
import importlib.util
import io
import json
from pathlib import Path
import select
import socket
import sqlite3
import tempfile
import threading
import time
import unittest
PAYLOAD = Path(__file__).resolve().parents[1] / 'payload' / 'omp-bridge-axo.py'
spec = importlib.util.spec_from_file_location('axo_bridge', PAYLOAD)
axo = importlib.util.module_from_spec(spec)
spec.loader.exec_module(axo)


class Fixture(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='omp-axo-test-')
        self.addCleanup(self.temp.cleanup)
        self.db = Path(self.temp.name) / 'axo.db'
        self.config = Path(self.temp.name) / 'axo.json'
        self.sql('CREATE TABLE api_keys (id INTEGER PRIMARY KEY, name TEXT, "key" TEXT, status TEXT, deleted_at INTEGER)')
        self.sql('INSERT INTO api_keys VALUES (1, ?, ?, ?, 0)', ('omp', 'ah-target-test', 'enabled'))
        self.write_config({'1': 'omp'})

    def sql(self, statement, parameters=()):
        conn = sqlite3.connect(str(self.db))
        try:
            conn.execute(statement, parameters)
            conn.commit()
        finally:
            conn.close()

    def write_config(self, profiles):
        self.config.write_text(json.dumps({'version': 1, 'accounts': {}, 'api_key_profiles': profiles}), encoding='utf-8')

    def assert_rejected(self, code):
        with self.assertRaises(axo.ConfigurationError) as raised:
            axo.read_gateway_key(self.db, self.config)
        self.assertEqual(code, raised.exception.code)


class ConfigurationTests(Fixture):
    def test_exact_key_and_profile(self):
        self.assertEqual((1, 'ah-target-test'), axo.read_gateway_key(self.db, self.config))
        fields = axo.health_fields(self.db, self.config)
        self.assertEqual('axo', fields['upstream'])
        self.assertEqual('ok', fields['omp_key'])
        self.assertEqual('omp', fields['client_profile'])
        self.assertEqual('channel', fields['history_managed_by'])
        self.assertFalse(fields['history_compatibility'])
        self.assertNotIn('ah-target-test', json.dumps(fields))
        self.assertNotIn('upstream_endpoint', fields)

    def test_missing_disabled_deleted_and_wrong_name_are_rejected(self):
        for column, value in (('status', 'disabled'), ('deleted_at', 123), ('name', 'production')):
            with self.subTest(column=column):
                self.sql('UPDATE api_keys SET %s=? WHERE id=1' % column, (value,))
                self.assert_rejected('omp_key_count')
                self.sql("UPDATE api_keys SET name='omp', status='enabled', deleted_at=0 WHERE id=1")
        self.sql('DELETE FROM api_keys')
        self.assert_rejected('omp_key_count')

    def test_duplicate_rows_rejected_even_when_key_text_matches(self):
        self.sql("INSERT INTO api_keys VALUES (2, 'omp', 'ah-target-test', 'enabled', 0)")
        self.assert_rejected('omp_key_count')

    def test_other_keys_cannot_be_selected(self):
        self.sql("INSERT INTO api_keys VALUES (2, 'production', 'ah-production-test', 'enabled', 0)")
        self.assertEqual((1, 'ah-target-test'), axo.read_gateway_key(self.db, self.config))
        self.sql('DELETE FROM api_keys WHERE id=1')
        self.assert_rejected('omp_key_count')

    def test_profile_uses_selected_id_not_name_or_secret(self):
        for profiles in ({}, {'1': 'default'}, {'omp': 'omp'}, {'ah-target-test': 'omp'}, {'2': 'omp'}):
            with self.subTest(profiles=profiles):
                self.write_config(profiles)
                self.assert_rejected('client_profile_not_omp')
        self.sql('UPDATE api_keys SET id=42')
        self.write_config({'42': 'omp'})
        self.assertEqual(42, axo.read_gateway_key(self.db, self.config)[0])

    def test_no_cached_key_after_disable_or_config_change(self):
        axo.read_gateway_key(self.db, self.config)
        self.sql("UPDATE api_keys SET status='disabled'")
        self.assert_rejected('omp_key_count')
        self.sql("UPDATE api_keys SET status='enabled'")
        self.write_config({'1': 'default'})
        self.assert_rejected('client_profile_not_omp')

    def test_invalid_or_missing_config_and_db_reject(self):
        self.config.write_text('{', encoding='utf-8')
        self.assert_rejected('config_unreadable')
        self.config.write_text(json.dumps({'version': 2, 'api_key_profiles': {'1': 'omp'}}), encoding='utf-8')
        self.assert_rejected('config_invalid')
        self.config.unlink()
        self.assert_rejected('config_unreadable')
        self.db.unlink()
        self.assert_rejected('database_unreadable')
        self.assertFalse(self.db.exists())

    def test_auth_forms_swapped_and_non_auth_headers_unchanged(self):
        headers = {'aUtHoRiZaTiOn': 'bEaReR ah-production-test', 'X-API-Key': 'ah-production-test',
                   'Anthropic-Beta': 'original-beta', 'User-Agent': 'original-client'}
        axo.use_gateway_key(headers, 'ah-target-test')
        self.assertEqual('Bearer ah-target-test', headers['aUtHoRiZaTiOn'])
        self.assertEqual('ah-target-test', headers['X-API-Key'])
        self.assertEqual('original-beta', headers['Anthropic-Beta'])
        self.assertEqual('original-client', headers['User-Agent'])
        for headers in ({}, {'Authorization': 'Basic secret'}, {'X-API-Key': ''}):
            with self.assertRaises(ValueError):
                axo.use_gateway_key(headers, 'ah-target-test')

    def test_check_cli_is_local_and_redacted(self):
        output = io.StringIO()
        with redirect_stdout(output):
            result = axo.main(['--check', '--db', str(self.db), '--config', str(self.config)])
        self.assertEqual(0, result)
        self.assertEqual('ok', json.loads(output.getvalue())['omp_key'])
        self.assertNotIn('active_requests', json.loads(output.getvalue()))  # --check is not the listener.
        self.assertNotIn('ah-target-test', output.getvalue())
        self.sql('DELETE FROM api_keys')
        output = io.StringIO()
        with redirect_stdout(output):
            result = axo.main(['--check', '--db', str(self.db), '--config', str(self.config)])
        self.assertEqual(1, result)
        self.assertEqual('omp_key_count', json.loads(output.getvalue())['axo_configuration_error_code'])

    def test_copy_check_uses_explicit_target_and_local_files(self):
        arguments = ['18995', '127.0.0.1:18893', '--target', 'axo-copy', '--check',
                     '--db', str(self.db), '--config', str(self.config)]
        output = io.StringIO()
        with redirect_stdout(output):
            result = axo.main(arguments)
        fields = json.loads(output.getvalue())
        self.assertEqual(0, result)
        self.assertEqual('axo-copy', fields['upstream'])
        self.assertEqual('127.0.0.1:18893', fields['upstream_endpoint'])
        self.assertEqual('ok', fields['omp_key'])
        self.assertEqual('omp', fields['client_profile'])
        self.assertEqual('channel', fields['history_managed_by'])
        self.assertNotIn('ah-target-test', output.getvalue())
        self.sql('DELETE FROM api_keys')
        output = io.StringIO()
        with redirect_stdout(output):
            result = axo.main(arguments)
        self.assertEqual(1, result)
        fields = json.loads(output.getvalue())
        self.assertEqual('axo-copy', fields['upstream'])
        self.assertEqual('omp_key_count', fields['axo_configuration_error_code'])


class CaptureUpstream(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, fmt, *args):
        pass

    def do_POST(self):
        raw = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        self.server.calls.append((self.command, self.path, dict(self.headers.items()), raw))
        if self.path == '/v1/no-response':
            self.close_connection = True
            return
        if self.path == '/v1/block-before-headers':
            self.server.preheader_entered.set()
            deadline = time.monotonic() + 5.0
            while time.monotonic() < deadline:
                readable, _, errored = select.select([self.connection], [], [self.connection], 0.1)
                if readable or errored:
                    try:
                        if not self.connection.recv(1, socket.MSG_PEEK):
                            self.server.preheader_closed.set()
                            return
                    except OSError:
                        self.server.preheader_closed.set()
                        return
            self.close_connection = True
            return
        if self.path == '/v1/truncated':
            self.send_response(200)
            self.send_header('Content-Length', '8')
            self.send_header('Connection', 'close')
            self.end_headers()
            self.wfile.write(b'cut')
            return
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.send_header('Transfer-Encoding', 'chunked')
        self.end_headers()
        for chunk in (b'event: message\ndata: ', b'{"ok":true}\n\n'):
            self.wfile.write(b'%x\r\n%s\r\n' % (len(chunk), chunk))
            self.wfile.flush()
        gate = self.server.hold_open.get(self.path)
        if gate is not None and not gate.wait(timeout=10):
            self.close_connection = True
            return
        self.wfile.write(b'0\r\n\r\n')
        self.wfile.flush()

    do_GET = do_POST


class ForwardingTests(Fixture):
    def setUp(self):
        super().setUp()
        self.upstream = http.server.ThreadingHTTPServer(('127.0.0.1', 0), CaptureUpstream)
        self.upstream.calls = []
        self.upstream.hold_open = {}
        self.upstream.preheader_entered = threading.Event()
        self.upstream.preheader_closed = threading.Event()
        self.bridge = axo.Bridge(('127.0.0.1', 0), '127.0.0.1:%d' % self.upstream.server_port,
                                 self.db, self.config)
        for server in (self.upstream, self.bridge):
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            self.addCleanup(self.stop_server, server, thread)

    @staticmethod
    def stop_server(server, thread):
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)

    def request(self, method, path, body=None, headers=None):
        conn = http.client.HTTPConnection('127.0.0.1', self.bridge.server_port, timeout=5)
        try:
            conn.request(method, path, body=body, headers=headers or {})
            response = conn.getresponse()
            return response.status, response.read()
        finally:
            conn.close()

    def health(self, conn=None):
        if conn is None:
            status, body = self.request('GET', '/health')
        else:
            conn.request('GET', '/health')
            with conn.getresponse() as response:
                status, body = response.status, response.read()
        self.assertEqual(200, status)
        return json.loads(body)

    def assert_counts(self, fields, active, started, completed, failed):
        self.assertEqual((active, started, completed, failed),
                         (fields['active_requests'], fields['requests_started'],
                          fields['requests_completed'], fields['requests_failed']))

    def test_two_streams_remain_active_until_each_finishes(self):
        initial = self.health()
        self.assert_counts(initial, 0, 0, 0, 0)
        self.assertRegex(initial['process_started_at'], r'^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$')
        held = []
        for path in ('/v1/first', '/v1/second'):
            gate = self.upstream.hold_open[path] = threading.Event()
            self.addCleanup(gate.set)
            conn = http.client.HTTPConnection('127.0.0.1', self.bridge.server_port, timeout=5)
            self.addCleanup(conn.close)
            conn.request('POST', path, b'private-test-body', {'x-api-key': 'ah-production-test'})
            response = conn.getresponse()
            self.addCleanup(response.close)
            self.assertEqual(b'e', response.read(1))  # A response byte reached each caller.
            held.append((gate, conn, response))

        fields = self.health()
        self.assert_counts(fields, 2, 2, 0, 0)
        encoded = json.dumps(fields)
        for private in ('private-test-body', 'ah-production-test', 'ah-target-test'):
            self.assertNotIn(private, encoded)
        for done, (gate, conn, response) in enumerate(held, 1):
            gate.set()
            response.read()
            # Same keep-alive handler: its previous forward's finally has run.
            fields = self.health(conn)
            self.assert_counts(fields, 2 - done, 2, done, 0)
            self.assertEqual(initial['process_started_at'], fields['process_started_at'])

    def test_failures_before_headers_and_mid_body_release_without_retry(self):
        headers = {'x-api-key': 'ah-production-test'}
        status, body = self.request('POST', '/v1/no-response', b'{}', headers)
        self.assertEqual(502, status)
        self.assertEqual('upstream_error', json.loads(body)['error']['code'])
        self.assert_counts(self.health(), 0, 1, 0, 1)
        with self.assertRaises(http.client.IncompleteRead):
            self.request('GET', '/v1/truncated', headers=headers)
        self.assert_counts(self.health(), 0, 2, 0, 2)
        self.assertEqual(['/v1/no-response', '/v1/truncated'], [call[1] for call in self.upstream.calls])

    def test_request_bytes_and_identity_pass_through_and_response_streams(self):
        raw = gzip.compress(b'{"model":"opus","messages":[{"role":"assistant","content":[{"type":"thinking","thinking":"keep","signature":"keep-signature"}]}],"metadata":{"user_id":"keep-identity"},"tools":[{"name":"read"}]}')
        status, body = self.request('POST', '/v1/messages?beta=true', raw, {
            'Authorization': 'Bearer ah-production-test', 'x-api-key': 'ah-production-test',
            'Content-Type': 'application/json', 'Content-Encoding': 'gzip',
            'User-Agent': 'keep-client', 'anthropic-beta': 'keep-beta'})
        self.assertEqual(200, status)
        self.assertEqual(b'event: message\ndata: {"ok":true}\n\n', body)
        method, path, headers, sent = self.upstream.calls[0]
        headers = {key.lower(): value for key, value in headers.items()}
        self.assertEqual('POST', method)
        self.assertEqual('/v1/messages?beta=true', path)
        self.assertEqual(raw, sent)
        self.assertEqual('Bearer ah-target-test', headers['authorization'])
        self.assertEqual('ah-target-test', headers['x-api-key'])
        self.assertEqual('gzip', headers['content-encoding'])
        self.assertEqual('keep-client', headers['user-agent'])
        self.assertEqual('keep-beta', headers['anthropic-beta'])
        self.assertNotIn('ah-production-test', repr(self.upstream.calls))

    def test_invalid_configuration_rejects_before_upstream(self):
        self.sql('DELETE FROM api_keys')
        status, body = self.request('POST', '/v1/responses', b'{}', {'Authorization': 'Bearer ah-production-test'})
        self.assertEqual(503, status)
        self.assertEqual('omp_key_count', json.loads(body)['error']['code'])
        self.assertEqual([], self.upstream.calls)
        self.assert_counts(self.health(), 0, 0, 0, 0)

    def test_profile_change_rejects_next_request(self):
        headers = {'x-api-key': 'ah-production-test'}
        self.assertEqual(200, self.request('POST', '/v1/messages', b'{}', headers)[0])
        self.write_config({'1': 'default'})
        self.assertEqual(503, self.request('POST', '/v1/messages', b'{}', headers)[0])
        self.assertEqual(1, len(self.upstream.calls))

    def test_health_is_local_and_models_get_is_forwarded(self):
        status, body = self.request('GET', '/health')
        self.assertEqual(200, status)
        self.assertEqual('axo', json.loads(body)['upstream'])
        self.assertEqual([], self.upstream.calls)
        with closing(http.client.HTTPConnection('127.0.0.1', self.bridge.server_port, timeout=5)) as conn:
            conn.putrequest('GET', '/v1/models', skip_accept_encoding=True)
            conn.putheader('x-api-key', 'ah-production-test')
            conn.endheaders()
            with conn.getresponse() as response:
                self.assertEqual(200, response.status)
                response.read()
        self.assertEqual('/v1/models', self.upstream.calls[0][1])
        headers = {name.lower() for name in self.upstream.calls[0][2]}
        self.assertNotIn('user-agent', headers)
        self.assertNotIn('accept-encoding', headers)

    def test_copy_health_identity_and_explicit_key_are_independent(self):
        copy_db = Path(self.temp.name) / 'copy.db'
        copy_config = Path(self.temp.name) / 'copy.json'
        with closing(sqlite3.connect(str(copy_db))) as conn, conn:
            conn.execute('CREATE TABLE api_keys (id INTEGER PRIMARY KEY, name TEXT, "key" TEXT, status TEXT, deleted_at INTEGER)')
            conn.execute('INSERT INTO api_keys VALUES (7, ?, ?, ?, 0)', ('omp', 'ah-copy-test', 'enabled'))
        copy_config.write_text(json.dumps({'version': 1, 'accounts': {}, 'api_key_profiles': {'7': 'omp'}}), encoding='utf-8')
        copy = axo.Bridge(('127.0.0.1', 0), self.bridge.upstream, copy_db, copy_config, target='axo-copy')
        thread = threading.Thread(target=copy.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(self.stop_server, copy, thread)
        conn = http.client.HTTPConnection('127.0.0.1', copy.server_port, timeout=5)
        try:
            conn.request('GET', '/health')
            response = conn.getresponse()
            fields = json.loads(response.read())
            self.assertEqual(200, response.status)
            self.assertEqual('axo-copy', fields['upstream'])
            self.assertEqual(self.bridge.upstream, fields['upstream_endpoint'])
            self.assertEqual(7, fields['omp_key_id'])
            self.assertEqual([], self.upstream.calls)
            conn.request('POST', '/v1/responses', b'{}', {'Authorization': 'Bearer ah-production-test'})
            response = conn.getresponse()
            response.read()
            self.assertEqual(200, response.status)
            self.assert_counts(self.health(conn), 0, 1, 1, 0)
        finally:
            conn.close()
        headers = {key.lower(): value for key, value in self.upstream.calls[0][2].items()}
        self.assertEqual('Bearer ah-copy-test', headers['authorization'])
        original = self.health()
        self.assertEqual('axo', original['upstream'])
        self.assert_counts(original, 0, 0, 0, 0)
        self.assertEqual((1, 'ah-target-test'), axo.read_gateway_key(self.db, self.config))

    def test_missing_client_auth_does_not_reach_upstream(self):
        self.assertEqual(401, self.request('POST', '/v1/messages', b'{}')[0])
        self.assertEqual([], self.upstream.calls)
        self.assert_counts(self.health(), 0, 0, 0, 0)

    def test_non_llm_paths_never_reach_upstream(self):
        for path in ('/admin/axo/api-key-profiles', '/auth/signin', '/health/private'):
            for method in ('GET', 'POST'):
                with self.subTest(path=path, method=method):
                    status, body = self.request(method, path, headers={'Authorization': 'Bearer ah-production-test'})
                    self.assertEqual(404, status)
                    self.assertEqual('not_found', json.loads(body)['error']['code'])
        self.assertEqual([], self.upstream.calls)
        self.assert_counts(self.health(), 0, 0, 0, 0)

    def test_anthropic_prefix_is_forwarded_unchanged(self):
        raw = b'{"messages":[],"metadata":{"user_id":"unchanged"}}'
        status, _ = self.request('POST', '/anthropic/v1/messages', raw, {'x-api-key': 'ah-production-test'})
        self.assertEqual(200, status)
        self.assertEqual('/anthropic/v1/messages', self.upstream.calls[0][1])
        self.assertEqual(raw, self.upstream.calls[0][3])

    def test_client_disconnect_before_headers_cancels_upstream_immediately(self):
        conn = http.client.HTTPConnection('127.0.0.1', self.bridge.server_port, timeout=5)
        try:
            conn.putrequest('POST', '/v1/block-before-headers')
            conn.putheader('x-api-key', 'ah-production-test')
            conn.putheader('Content-Length', '2')
            conn.endheaders(b'{}')
            self.assertTrue(self.upstream.preheader_entered.wait(timeout=3), 'request never reached upstream')
            self.assert_counts(self.health(), 1, 1, 0, 0)
            conn.close()
            self.assertTrue(self.upstream.preheader_closed.wait(timeout=2),
                            'bridge must close upstream promptly when client disconnects before headers')
            deadline = time.monotonic() + 2.0
            while time.monotonic() < deadline:
                fields = self.health()
                if fields['active_requests'] == 0:
                    break
                time.sleep(0.02)
            self.assert_counts(fields, 0, 1, 0, 1)
        finally:
            conn.close()


if __name__ == '__main__':
    unittest.main()
