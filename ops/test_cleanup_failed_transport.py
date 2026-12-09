import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import cleanup_failed_transport as cleanup


class FailedTransportTests(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.releases = self.root / "releases"
        self.releases.mkdir()
        self.shas = tuple(cleanup.EXPECTED_DIGESTS)
        self.folders = [self.releases / sha for sha in self.shas]
        self.archives = [folder / cleanup.ARCHIVE for folder in self.folders]
        self.manifests = [folder / cleanup.MANIFEST for folder in self.folders]
        digests = {}
        for sha, folder, archive, manifest in zip(self.shas, self.folders, self.archives, self.manifests):
            folder.mkdir()
            content = f"fixture cache for {sha}".encode()
            archive.write_bytes(content)
            digest = hashlib.sha256(content).hexdigest()
            manifest.write_text(json.dumps({"version": 1, "sha": sha, "archiveSha256": digest}))
            (folder / "docker-compose.override.yml").write_text("services: {}\n")
            digests[sha] = digest
        self.enterContext(patch.object(cleanup, "EXPECTED_DIGESTS", digests))
        self.docker = self.enterContext(patch.object(cleanup, "docker_output", return_value=[]))

    def test_dry_run_apply_and_idempotent_retry(self):
        cleanup.execute(self.root)
        self.assertTrue(all(path.is_file() for path in self.archives))
        cleanup.execute(self.root, apply=True)
        self.assertFalse(any(path.exists() for path in self.archives))
        self.assertTrue(all(path.is_file() for path in self.manifests))
        self.assertTrue(all((folder / "docker-compose.override.yml").is_file() for folder in self.folders))
        cleanup.execute(self.root, apply=True)

    def test_invalid_second_digest_leaves_both_files(self):
        self.archives[1].write_bytes(b"tampered cache")
        with self.assertRaisesRegex(ValueError, "checksum"):
            cleanup.execute(self.root, apply=True)
        self.assertTrue(all(path.is_file() for path in self.archives))

    def test_symlink_and_hardlink_are_refused(self):
        outside = self.root / "other-file"
        outside.write_bytes(self.archives[0].read_bytes())
        self.archives[0].unlink()
        self.archives[0].symlink_to(outside)
        with self.assertRaises(OSError):
            cleanup.execute(self.root, apply=True)
        self.archives[0].unlink()
        self.archives[0].hardlink_to(outside)
        with self.assertRaisesRegex(ValueError, "single-link"):
            cleanup.execute(self.root, apply=True)
        self.assertTrue(outside.is_file())
        self.assertTrue(self.archives[1].is_file())

    def test_references_block_current_previous_stopped_container_workdir_and_loaded_tag(self):
        for name in ("current", "previous"):
            link = self.root / name
            link.symlink_to(self.folders[0], target_is_directory=True)
            with self.assertRaisesRegex(ValueError, "still referenced"):
                cleanup.execute(self.root, apply=True)
            link.unlink()

        self.docker.side_effect = [
            ["stopped"], [f"fptux:{self.shas[1]}|<no value>"], [],
            ["stopped"], [f"fptux:latest|{self.folders[1]}"], [],
            [], [f"fptux:{self.shas[0]}"],
        ]
        for _ in range(3):
            with self.assertRaisesRegex(ValueError, "still referenced"):
                cleanup.execute(self.root, apply=True)
        self.assertTrue(all(path.is_file() for path in self.archives))

    def test_protection_rechecked_after_hashing_before_unlink(self):
        self.docker.side_effect = [[], [], [], [f"fptux:{self.shas[0]}"]]
        with self.assertRaisesRegex(ValueError, "still referenced"):
            cleanup.execute(self.root, apply=True)
        self.assertTrue(all(path.is_file() for path in self.archives))

    def test_inode_and_mtime_are_rechecked_before_unlink(self):
        def replace_during_reference_check(*args):
            if self.docker.call_count == 3:
                archive = self.archives[0]
                content = archive.read_bytes()
                archive.rename(archive.with_suffix(".original"))
                archive.write_bytes(content)
            return []

        self.docker.side_effect = replace_during_reference_check
        with self.assertRaisesRegex(ValueError, "Archive changed"):
            cleanup.execute(self.root, apply=True)
        self.assertTrue(all(path.is_file() for path in self.archives))


if __name__ == "__main__":
    unittest.main()
