import json
from pathlib import Path
import tempfile
import unittest

from production_release_retention import publish, retire_old_artifacts, rollback_target
from release_images import ARCHIVE, MANIFEST, OVERRIDE, digest, image_name


A, B, C, D = (character * 40 for character in "abcd")


class ReleaseRetentionTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.releases = self.root / "releases"
        self.releases.mkdir()

    def release(self, sha, number):
        folder = self.releases / sha
        folder.mkdir()
        (folder / "docker-compose.yml").write_text("services: {}\n")
        (folder / OVERRIDE).write_text("{}")
        (folder / ARCHIVE).write_bytes(b"known app image transfer")
        (folder / "backup.bak").write_bytes(b"retain user data")
        tag = image_name("activity-service", sha)
        image_id = "sha256:" + str(number) * 64
        (folder / MANIFEST).write_text(json.dumps({
            "version": 1, "sha": sha, "archiveSha256": digest(folder / ARCHIVE),
            "images": {"activity-service": {"name": tag, "id": image_id}},
        }))
        return folder, tag, image_id

    def test_progression_and_retry_keep_one_previously_healthy_release(self):
        current, _, _ = self.release(A, 1)
        self.release(B, 2)  # A failed rollout never becomes a rollback target.
        incoming, _, _ = self.release(C, 3)
        self.assertEqual((current, None), publish(self.root, A))
        self.assertEqual(current, rollback_target(self.root, C))
        self.assertEqual((incoming, current), publish(self.root, C))
        self.assertEqual(current, rollback_target(self.root, C))
        self.assertEqual((incoming, current), publish(self.root, C))

    def test_retirement_preserves_healthy_releases_backups_and_all_container_images(self):
        retired, retired_tag, retired_id = self.release(A, 1)
        stopped, stopped_tag, stopped_id = self.release(D, 4)
        previous, previous_tag, previous_id = self.release(B, 2)
        current, current_tag, current_id = self.release(C, 3)
        publish(self.root, B)
        publish(self.root, C)
        removed = []
        inventory = {retired_tag: retired_id, stopped_tag: stopped_id,
                     previous_tag: previous_id, current_tag: current_id}
        retire_old_artifacts(self.root, lambda: ({stopped_id}, inventory), removed.append)
        self.assertEqual([retired_tag], removed)
        for folder in (retired, stopped):
            self.assertFalse((folder / "docker-compose.yml").exists())
            self.assertFalse((folder / ARCHIVE).exists())
            self.assertTrue((folder / MANIFEST).exists())
            self.assertEqual(b"retain user data", (folder / "backup.bak").read_bytes())
        for folder in (previous, current):
            self.assertTrue((folder / "docker-compose.yml").is_file())
            self.assertTrue((folder / ARCHIVE).is_file())

    def test_tag_retarget_and_archive_checksum_mismatch_preserve_unknown_artifacts(self):
        retired, tag, _ = self.release(A, 1)
        _, current_tag, current_id = self.release(B, 2)
        publish(self.root, B)
        (retired / ARCHIVE).write_bytes(b"changed transfer")
        removed = []
        retire_old_artifacts(
            self.root, lambda: (set(), {tag: "sha256:" + "9" * 64, current_tag: current_id}), removed.append,
        )
        self.assertEqual([], removed)
        self.assertEqual(b"changed transfer", (retired / ARCHIVE).read_bytes())

    def test_unverified_release_metadata_preserves_all_artifacts(self):
        unknown, unknown_tag, unknown_id = self.release(A, 1)
        (unknown / MANIFEST).unlink()
        _, current_tag, current_id = self.release(B, 2)
        publish(self.root, B)
        retired = []
        inventory = {unknown_tag: unknown_id, current_tag: current_id}
        retire_old_artifacts(self.root, lambda: (set(), inventory), retired.append)
        self.assertEqual([], retired)
        self.assertTrue((unknown / "docker-compose.yml").is_file())
        self.assertTrue((unknown / ARCHIVE).is_file())

    def test_missing_rollback_image_prevents_all_cleanup(self):
        old, old_tag, old_id = self.release(A, 1)
        self.release(B, 2)
        _, current_tag, current_id = self.release(C, 3)
        publish(self.root, B)
        publish(self.root, C)
        inventory = {old_tag: old_id, current_tag: current_id}
        with self.assertRaisesRegex(ValueError, "missing an expected immutable image"):
            retire_old_artifacts(self.root, lambda: (set(), inventory), self.fail)
        self.assertTrue((old / "docker-compose.yml").is_file())
        self.assertTrue((old / ARCHIVE).is_file())


if __name__ == "__main__":
    unittest.main()
