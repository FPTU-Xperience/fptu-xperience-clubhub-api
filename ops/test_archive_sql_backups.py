import gzip
import hashlib
import json
import os
from pathlib import Path
import tempfile
import unittest
from archive_sql_backups import archive_old_backups


class ArchiveSqlBackupsTests(unittest.TestCase):
    def test_archival_preserves_bytes_and_two_latest_backups_per_database(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            content = b"real-byte-preservation-test" * 1000
            for database in ("Club", "Admin"):
                for day in (1, 2, 3):
                    path = root / f"backup_ClubReportHub_{database}_2026110{day}_010101.bak"
                    path.write_bytes(content)
                    os.utime(path, (1, 1))
            untouched = root / "ClubReportHub_Club.mdf"
            untouched.write_bytes(b"database-file-never-touched")
            records = archive_old_backups(root, now=200000)
            self.assertEqual(2, len(records))
            self.assertEqual(4, len(list(root.glob("*.bak"))))
            self.assertEqual(b"database-file-never-touched", untouched.read_bytes())
            for record in records:
                self.assertEqual(content, gzip.decompress((root / record["archive"]).read_bytes()))
                self.assertEqual(hashlib.sha256(content).hexdigest(), record["sha256"])
                self.assertFalse((root / record["source"]).exists())
            self.assertEqual(2, len([json.loads(x) for x in (root / "backup-archive-manifest.jsonl").read_text().splitlines()]))

    def test_recent_and_unrecognized_files_are_retained(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for day in (1, 2, 3):
                (root / f"backup_ClubReportHub_Club_2026110{day}_010101.bak").write_bytes(b"recent")
            (root / "unknown.bak").write_bytes(b"unrecognized")
            self.assertEqual([], archive_old_backups(root))
            self.assertEqual(4, len(list(root.glob("*.bak"))))

    def test_existing_archive_stops_without_removing_original(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for day in (1, 2, 3):
                path = root / f"backup_ClubReportHub_Club_2026110{day}_010101.bak"
                path.write_bytes(b"original")
                os.utime(path, (1, 1))
            source = root / "backup_ClubReportHub_Club_20261101_010101.bak"
            source.with_suffix(".bak.gz").write_bytes(b"existing-archive")
            with self.assertRaises(RuntimeError):
                archive_old_backups(root, now=200000)
            self.assertEqual(b"original", source.read_bytes())
            self.assertEqual(b"existing-archive", source.with_suffix(".bak.gz").read_bytes())


if __name__ == "__main__":
    unittest.main()
