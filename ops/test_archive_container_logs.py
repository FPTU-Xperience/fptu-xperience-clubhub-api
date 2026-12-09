import gzip
import hashlib
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import archive_container_logs as archive


class Runtime:
    def __init__(self, name, path):
        self.name = name
        self.path = path
        self.identity = "a" * 64
        self.paused = False
        self.not_running = 0
        self.failed_pauses = 0
        self.on_pause = lambda: None
        self.events = []

    def describe(self, name):
        assert name in (self.name, self.identity)
        running = self.not_running == 0 and not self.paused
        self.not_running = max(0, self.not_running - 1)
        return archive.Container(self.name, self.identity, self.path, running, self.paused)

    def pause(self, identity):
        assert identity == self.identity
        if self.failed_pauses:
            self.failed_pauses -= 1
            raise subprocess.CalledProcessError(1, "docker pause")
        self.events.append("pause")
        self.paused = True
        self.on_pause()

    def resume_if_paused(self, identity):
        assert identity == self.identity
        self.events.append("resume")
        self.paused = False


class ArchiveTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.source = self.root / "source.json.log"
        self.original = b'{"log":"unchanged Unicode \xc3\xa1"}\n' * 10000
        self.source.write_bytes(self.original)
        self.runtime = Runtime(archive.SQL, self.source)
        budget = patch.object(archive, "space", return_value=(archive.FLOOR * 3, 0))
        self.space = budget.start()
        self.addCleanup(budget.stop)
        sleeper = patch.object(archive.time, "sleep")
        self.sleep = sleeper.start()
        self.addCleanup(sleeper.stop)

    def append(self, data):
        with self.source.open("ab") as output:
            output.write(data)

    def rotate(self):
        return archive.archive_log(self.runtime.name, self.root, self.runtime)

    def test_sql_preserves_live_prefix_and_tail_byte_for_byte(self):
        tail = b'{"log":"in-flight SQL output"}\n'
        self.runtime.on_pause = lambda: self.append(tail)
        result = self.rotate()
        restored = gzip.decompress((self.root / result["archive"]).read_bytes())
        self.assertEqual(self.original + tail, restored)
        self.assertEqual(hashlib.sha256(restored).hexdigest(), result["sha256"])
        self.assertEqual(b"", self.source.read_bytes())
        self.assertEqual(["pause", "resume"], self.runtime.events)
        self.assertFalse(self.runtime.paused)
        self.assertIn(result["sha256"], (self.root / "manifest.jsonl").read_text())

    def test_mongo_retries_start_and_pauses_before_writing_archive(self):
        self.runtime.name = archive.MONGO
        self.runtime.not_running = 2
        self.runtime.failed_pauses = 1
        write = archive.BudgetedWriter.write

        def checked_write(writer, payload):
            self.assertTrue(self.runtime.paused)
            return write(writer, payload)

        with patch.object(archive.BudgetedWriter, "write", checked_write):
            result = self.rotate()
        self.assertEqual(self.original, gzip.decompress((self.root / result["archive"]).read_bytes()))
        self.assertEqual(["pause", "resume"], self.runtime.events)
        self.assertFalse(self.runtime.paused)

    def test_physical_floor_cannot_be_overridden_by_normal_available_blocks(self):
        self.space.return_value = (archive.FLOOR - 1, archive.FLOOR * 3)
        with self.assertRaisesRegex(RuntimeError, "physical floor"):
            self.rotate()
        self.assertEqual(self.original, self.source.read_bytes())
        self.assertEqual([], self.runtime.events)

    def test_reserve_abort_during_mongo_archive_preserves_original_and_resumes(self):
        self.runtime.name = archive.MONGO
        self.space.side_effect = [(archive.FLOOR * 3, 0), (archive.FLOOR, 0)]
        with self.assertRaisesRegex(RuntimeError, "physical floor"):
            self.rotate()
        self.assertEqual(self.original, self.source.read_bytes())
        self.assertEqual(["pause", "resume"], self.runtime.events)
        self.assertEqual([], list(self.root.glob("*.partial")))

    def test_corrupt_archive_after_copy_preserves_original_and_resumes(self):
        self.runtime.name = archive.MONGO
        verify = archive.verify_archive

        def corrupt(path, *args):
            contents = path.read_bytes()
            path.write_bytes(contents[:-1] + bytes([contents[-1] ^ 1]))
            verify(path, *args)

        with patch.object(archive, "verify_archive", side_effect=corrupt):
            with self.assertRaises((RuntimeError, gzip.BadGzipFile)):
                self.rotate()
        self.assertEqual(self.original, self.source.read_bytes())
        self.assertEqual(["pause", "resume"], self.runtime.events)

    def test_same_size_prefix_rewrite_is_detected_and_preserved(self):
        replaced = b"x" * len(self.original)
        self.runtime.on_pause = lambda: self.source.write_bytes(replaced)
        with self.assertRaisesRegex(RuntimeError, "Source changed"):
            self.rotate()
        self.assertEqual(replaced, self.source.read_bytes())
        self.assertEqual(["pause", "resume"], self.runtime.events)

    def test_late_append_after_archive_persist_keeps_source_and_archive(self):
        late = b'{"log":"late Docker logger write"}\n'
        persist = archive.persist

        def append_after_persist(*args):
            persist(*args)
            self.append(late)

        with patch.object(archive, "persist", side_effect=append_after_persist):
            with self.assertRaisesRegex(RuntimeError, "after the archive was persisted"):
                self.rotate()
        self.assertEqual(self.original + late, self.source.read_bytes())
        saved, = self.root.glob("*.json.log.gz")
        self.assertEqual(self.original, gzip.decompress(saved.read_bytes()))
        self.assertTrue((self.root / "manifest.jsonl").is_file())
        self.assertEqual(["pause", "resume"], self.runtime.events)

    def test_retry_aborts_on_logger_write_during_quiescence_window(self):
        self.sleep.side_effect = lambda _: self.append(b"still draining")
        with self.assertRaisesRegex(RuntimeError, "not quiescent"):
            self.rotate()
        self.assertEqual(self.original + b"still draining", self.source.read_bytes())
        self.assertEqual(["pause", "resume"], self.runtime.events)

    def test_preexisting_pause_is_not_changed(self):
        self.runtime.paused = True
        with self.assertRaisesRegex(RuntimeError, "pre-existing pause"):
            self.rotate()
        self.assertTrue(self.runtime.paused)
        self.assertEqual([], self.runtime.events)
        self.assertEqual(self.original, self.source.read_bytes())

    def test_unauthorized_container_name_is_rejected_before_docker(self):
        with self.assertRaisesRegex(ValueError, "allowlist"):
            archive.archive_log("clubreporthub-admin", self.root, None)


if __name__ == "__main__":
    unittest.main()
