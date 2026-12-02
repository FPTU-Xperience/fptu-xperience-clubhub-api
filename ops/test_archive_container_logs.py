import gzip
import hashlib
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import archive_container_logs as archive


class Runtime:
    def __init__(self, path, tail=b"", replace=False):
        self.path = path
        self.tail = tail
        self.replace = replace
        self.paused = False
        self.resumed = False

    def describe(self, name):
        return "demo-container-id", self.path, self.paused

    def pause(self, name):
        self.paused = True
        if self.replace:
            self.path.write_bytes(b"externally-replaced")
        else:
            with self.path.open("ab") as source:
                source.write(self.tail)

    def resume(self, name):
        self.paused = False
        self.resumed = True


class ArchiveTests(unittest.TestCase):
    def test_full_prefix_and_concurrent_tail_are_retained_before_truncate(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            source = root / "docker.json.log"
            prefix = (b'{"log":"test UTF-8\xc3\xa1"}\n' * 20000)
            tail = b'{"log":"last in-flight output"}\n'
            source.write_bytes(prefix)
            runtime = Runtime(source, tail)
            result = archive.archive_log("clubreporthub-admin", root, runtime)
            with gzip.open(root / result["archive"], "rb") as restored:
                self.assertEqual(prefix + tail, restored.read())
            self.assertEqual(hashlib.sha256(prefix + tail).hexdigest(), result["sha256"])
            self.assertEqual(len(tail), result["pausedTailBytes"])
            self.assertEqual(b"", source.read_bytes())
            self.assertTrue(runtime.resumed)
            self.assertFalse(runtime.paused)

    def test_unknown_container_is_rejected(self):
        with self.assertRaises(ValueError):
            archive.archive_log("clubreporthub-sqlserver", "/", None)

    def test_disk_reserve_keeps_original_without_pausing(self):
        with tempfile.TemporaryDirectory() as folder:
            source = Path(folder) / "source.log"
            source.write_bytes(b"original")
            runtime = Runtime(source)
            with patch.object(archive.shutil, "disk_usage", return_value=type("Disk", (), {"free": 0})()):
                with self.assertRaises(RuntimeError):
                    archive.archive_log("clubreporthub-activity", folder, runtime)
            self.assertEqual(b"original", source.read_bytes())
            self.assertFalse(runtime.resumed)
            self.assertEqual([], list(Path(folder).glob("*.gz*")))

    def test_external_truncate_aborts_and_always_resumes(self):
        with tempfile.TemporaryDirectory() as folder:
            source = Path(folder) / "source.log"
            source.write_bytes(b"original" * 100)
            runtime = Runtime(source, replace=True)
            with self.assertRaises(RuntimeError):
                archive.archive_log("clubreporthub-admin", folder, runtime)
            self.assertEqual(b"externally-replaced", source.read_bytes())
            self.assertTrue(runtime.resumed)
            self.assertEqual([], list(Path(folder).glob("*.gz*")))


if __name__ == "__main__":
    unittest.main()
