#!/usr/bin/env python3
from contextlib import closing
import hashlib
import io
import json
import os
from pathlib import Path
import sqlite3
import tarfile
import tempfile
import unittest

from recovery_archive import check_key, open_regular, verify_archive


class RecoveryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.keyname = 'key-00000000-0000-0000-0000-000000000001.xml'
        self.key = b'<key id="00000000-0000-0000-0000-000000000001"><!-- standard key comment --></key>'
        db = self.root / 'synthetic.db'
        with closing(sqlite3.connect(db)) as conn:
            conn.execute('CREATE TABLE Synthetic(Value TEXT)')
            conn.execute("INSERT INTO Synthetic VALUES ('fixture')")
            conn.commit()
        self.database = db.read_bytes()

    def tearDown(self):
        self.temp.cleanup()

    def bundle(self, extra=(), bad_hash=False, database=None):
        data = self.database if database is None else database
        files = {'finance.db': data, 'keys/' + self.keyname: self.key}
        manifest = {'version': 1, 'files': {n: hashlib.sha256(v).hexdigest() for n, v in files.items()}}
        if bad_hash:
            manifest['files']['finance.db'] = '0' * 64
        files['manifest.json'] = json.dumps(manifest).encode()
        path = self.root / 'test.tar.gz'
        with tarfile.open(path, 'w:gz') as archive:
            for name, contents in [*files.items(), *extra]:
                member = tarfile.TarInfo(name)
                member.size = len(contents)
                archive.addfile(member, io.BytesIO(contents))
        return path

    def test_restore_validates_database_and_keys(self):
        result = verify_archive(self.bundle())
        self.assertEqual(result['database_integrity'], 'ok')
        self.assertEqual(result['files'], 2)

    def test_checksum_mismatch_is_rejected(self):
        with self.assertRaises(ValueError):
            verify_archive(self.bundle(bad_hash=True))

    def test_non_database_with_valid_hash_is_rejected(self):
        with self.assertRaises(sqlite3.DatabaseError):
            verify_archive(self.bundle(database=b'not a database'))

    def test_traversal_and_duplicate_members_are_rejected(self):
        for name in ('../escape', '/tmp/escape', 'keys/../escape', 'finance.db'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                verify_archive(self.bundle(extra=[(name, b'fixture')]))
        self.assertFalse((self.root.parent / 'escape').exists())

    def test_private_source_symlinks_are_rejected(self):
        (self.root / 'link').symlink_to(self.root / 'synthetic.db')
        fd = os.open(self.root, os.O_RDONLY | os.O_DIRECTORY)
        try:
            with self.assertRaises(OSError):
                open_regular(fd, 'link', 65536)
        finally:
            os.close(fd)

    def test_key_identity_and_external_entities_are_rejected(self):
        check_key(self.keyname, self.key)
        for contents in (b'<key id="different"/>', b'<!DOCTYPE key><key/>', b'<!ENTITY x SYSTEM "file:///etc/passwd">'):
            with self.assertRaises(ValueError):
                check_key(self.keyname, contents)


if __name__ == '__main__':
    unittest.main()
