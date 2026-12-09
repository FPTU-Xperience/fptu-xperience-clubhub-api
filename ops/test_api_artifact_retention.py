import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import api_artifact_retention as retention


class RetentionTests(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.releases = self.root / "releases"
        self.sha = sorted(retention.RETIRED)[0]
        self.folder = self.releases / self.sha
        self.folder.mkdir(parents=True)
        self.id = "sha256:" + "a" * 64
        self.tag = f"fptux-api-activity-service:{self.sha}"
        self.manifest = self.folder / "release-images.json"
        self.manifest.write_text(json.dumps({
            "version": 1,
            "sha": self.sha,
            "images": {"activity-service": {"name": self.tag, "id": self.id}},
        }))
        self.source = self.folder / "worker.cs"
        self.source.write_bytes(b"source")
        self.proof = {"worker.cs": hashlib.sha1(b"blob 6\0source").hexdigest()}
        self.protected = retention.Protection(set(), set(), set(), {"fixture": "protected"})

    def test_exact_source_and_known_generated_artifact(self):
        result = retention.release_tree(self.folder, self.proof, set(), set())
        self.assertEqual(result["files"], 2)
        self.source.write_bytes(b"modified")
        with self.assertRaisesRegex(ValueError, "differs from Git"):
            retention.release_tree(self.folder, self.proof, set(), set())

    def test_backup_and_uploaded_data_do_not_qualify(self):
        backup = self.folder / "old.bak"
        backup.write_bytes(b"source")
        with self.assertRaisesRegex(ValueError, "data-like file"):
            retention.release_tree(self.folder, {**self.proof, backup.name: self.proof["worker.cs"]}, set(), set())
        backup.unlink()
        (self.folder / "uploads").mkdir()
        with self.assertRaisesRegex(ValueError, "data directory"):
            retention.release_tree(self.folder, self.proof, set(), set())

    def test_bind_source_inside_or_above_release_blocks_retirement(self):
        for bind in (self.root, self.folder, self.source):
            with self.subTest(bind=bind), self.assertRaisesRegex(ValueError, "bind source overlaps"):
                retention.release_tree(self.folder, self.proof, {bind}, set())
        with self.assertRaisesRegex(ValueError, "host mount"):
            retention.release_tree(self.folder, self.proof, set(), {self.folder / "subdir"})

    def test_image_plan_protects_container_id_and_other_alias(self):
        same_repo_digest = f"{self.tag.split(':')[0]}@{self.id}"
        tag_view = (self.id, [self.tag], [same_repo_digest])
        with patch.object(retention, "image_details", return_value=tag_view):
            eligible, _ = retention.image_effects(self.releases, self.protected, tags={self.tag})
            self.assertEqual(eligible[self.tag]["id"], self.id)
            self.protected.ids.add(self.id)
            eligible, reasons = retention.image_effects(self.releases, self.protected, tags={self.tag})
            self.assertFalse(eligible)
            self.assertIn("protected", reasons[self.tag])
        self.protected.ids.clear()
        with patch.object(retention, "image_details", return_value=(self.id, [self.tag, "another:latest"], [])):
            eligible, reasons = retention.image_effects(self.releases, self.protected, tags={self.tag})
            self.assertFalse(eligible)
            self.assertIn("another image tag", reasons[self.tag])

    def test_immutable_image_must_match_its_exact_manifest_entry(self):
        with patch.object(retention, "image_details", return_value=("sha256:" + "b" * 64, [self.tag], [])):
            eligible, reasons = retention.image_effects(self.releases, self.protected, tags={self.tag})
            self.assertFalse(eligible)
            self.assertIn("provenance", reasons[self.tag])

    def test_dry_run_and_unapproved_plan_have_no_mutations(self):
        plan = {"images": {}, "releaseDirectories": {}}
        with (
            patch.object(retention, "create_plan", return_value=(plan, self.protected, {}, {})),
            patch.object(retention, "reported_image_nonshared", return_value={}),
            patch.object(retention, "remove_image") as remove,
            patch.object(retention.shutil, "rmtree") as remove_tree,
        ):
            retention.execute(self.root, {})
            with self.assertRaisesRegex(ValueError, "checksum does not match"):
                retention.execute(self.root, {}, apply=True, approved_plan="wrong")
            remove.assert_not_called()
            remove_tree.assert_not_called()

    def test_remove_command_does_not_accept_related_prefixes_or_ids(self):
        with patch.object(retention, "lines", return_value=[]) as docker:
            retention.remove_image(self.tag)
            docker.assert_called_once_with("image", "rm", "--no-prune", self.tag)
            for ref in (self.id, "redis:latest", "fptux-api-activity-service:latest"):
                with self.assertRaisesRegex(ValueError, "allowlist"):
                    retention.remove_image(ref)
            docker.assert_called_once()


if __name__ == "__main__":
    unittest.main()
