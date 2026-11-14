#!/usr/bin/env python3
from datetime import datetime, timedelta, timezone
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import tempfile
import threading
import unittest

from operations_health import http_check, offsite_issues, publish


class OperationsTests(unittest.TestCase):
    def setUp(self):
        self.now = datetime(2026, 11, 14, 12, tzinfo=timezone.utc)
        self.status = {'status': 'ok', 'last_verified_at': self.now.isoformat(),
                       'download_verified': True, 'restore_verified': True}

    def test_only_fresh_downloaded_and_restored_backups_are_healthy(self):
        self.assertEqual(offsite_issues(self.status, self.now), [])
        self.status['last_verified_at'] = (self.now - timedelta(hours=37)).isoformat()
        self.assertIn('OFFSITE_STALE', offsite_issues(self.status, self.now))
        self.status['last_verified_at'] = (self.now + timedelta(hours=1)).isoformat()
        self.assertIn('OFFSITE_STALE', offsite_issues(self.status, self.now))

    def test_failed_upload_does_not_reuse_previous_success(self):
        self.status['status'] = 'error'
        self.assertIn('OFFSITE_FAILED', offsite_issues(self.status, self.now))
        self.status.pop('restore_verified')
        self.assertIn('OFFSITE_UNVERIFIED', offsite_issues(self.status, self.now))
        self.assertIn('OFFSITE_STALE', offsite_issues({}, self.now))

    def test_invalid_json_shapes_are_incidents(self):
        for status in (None, [], 'ok', 1):
            self.assertEqual(offsite_issues(status, self.now), ['OFFSITE_STATUS_INVALID'])

    def test_incident_and_resolution_are_persistent_and_deduplicated(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            publish(directory, self.now, [])
            publish(directory, self.now + timedelta(minutes=5), ['OFFSITE_FAILED'])
            publish(directory, self.now + timedelta(minutes=10), ['OFFSITE_FAILED'])
            restored = publish(directory, self.now + timedelta(minutes=15), [])
            events = [json.loads(line) for line in (directory / 'incidents.jsonl').read_text().splitlines()]
            self.assertEqual(len(events), 3)
            self.assertEqual(events[1]['last_healthy_at'], self.now.isoformat())
            self.assertEqual(restored['status'], 'ok')
            self.assertFalse(restored['external_alerting_enabled'])

    def test_real_http_failures_and_redirects_are_detected(self):
        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                self.send_response(int(self.path[1:]))
                self.end_headers()
            def log_message(self, *args):
                pass
        with ThreadingHTTPServer(('127.0.0.1', 0), Handler) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                origin = f'http://127.0.0.1:{server.server_port}'
                self.assertEqual(http_check(('DOWN', origin + '/200')), [])
                for status in ('302', '401', '503'):
                    self.assertEqual(http_check(('DOWN', origin + '/' + status)), ['DOWN'])
            finally:
                server.shutdown()
                thread.join()


if __name__ == '__main__':
    unittest.main()
