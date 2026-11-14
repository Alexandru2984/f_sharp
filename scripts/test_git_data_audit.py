#!/usr/bin/env python3
import gzip
from pathlib import Path
import subprocess
import tempfile
import unittest

from audit_git_data import audit, inspect_blob


class HistoryAuditTests(unittest.TestCase):
    def test_removed_database_is_still_detected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            def git(*args):
                return subprocess.run(['git', '-C', directory, '-c', 'user.name=Fixture',
                                       '-c', 'user.email=fixture@example.invalid', *args],
                                      check=True, capture_output=True)
            git('init', '--quiet')
            (root / 'innocent.bin').write_bytes(b'SQLite format 3\x00' + b'\x00' * 100)
            git('add', '.')
            git('commit', '--quiet', '-m', 'synthetic fixture')
            git('rm', 'innocent.bin')
            git('commit', '--quiet', '-m', 'remove fixture')
            result = audit(root)
            self.assertEqual(len(result['findings']), 1)
            self.assertIn('SQLite content', result['findings'][0]['reasons'])

    def test_compressed_data_and_keys(self):
        self.assertIn('compressed SQLite content', inspect_blob('snapshot.gz', gzip.compress(b'SQLite format 3\x00')))
        self.assertIn('database filename', inspect_blob('data/finance.db.pre-deploy-1', b'not a real DB'))
        self.assertIn('private key material', inspect_blob('key', b'-----BEGIN RSA PRIVATE KEY-----\nfixture'))
        self.assertIn('DataProtection key material', inspect_blob('key.xml', b'<key id="test"><descriptor><masterKey>fixture'))

    def test_code_and_docs_are_not_key_material(self):
        self.assertEqual([], inspect_blob('docs/OPERATIONS.md', b'Look for SQLite format 3 or PRIVATE KEY in historical backups.'))
        self.assertEqual([], inspect_blob('src/test.py', b"pattern = b'-----BEGIN PRIVATE KEY-----'"))
        self.assertEqual([], inspect_blob('src/test.py', b"fixture = b'<key id=\"test\"><descriptor><masterKey>synthetic'"))


if __name__ == '__main__':
    unittest.main()
