import copy
import json
from pathlib import Path
import tempfile
import unittest
from release_images import ARCHIVE, MANIFEST, build_services, install, write_manifest


SHA = "a" * 40
IDENTITY = "sha256:" + "b" * 64


def configuration():
    return {"services": {**{name: {"build": {"context": "."}} for name in
        ["auth-service", "club-service", "activity-service", "admin-service", "api-gateway"]},
        "sqlserver": {"image": "sqlserver"}, "redis": {"image": "redis"},
        "demo-data-seeder": {"build": {}, "profiles": ["tools"]}}}


class ImageReleaseTests(unittest.TestCase):
    def prepare(self, root):
        config = configuration()
        (root / ARCHIVE).write_bytes(b"isolated image transfer fixture")
        manifest = write_manifest(config, SHA, root, lambda name: IDENTITY)
        for name, row in manifest["images"].items():
            config["services"][name]["image"] = row["name"]
        return config

    def test_only_required_application_builds_are_selected(self):
        self.assertEqual(5, len(build_services(configuration())))
        self.assertNotIn("demo-data-seeder", build_services(configuration()))
        self.assertNotIn("sqlserver", build_services(configuration()))

    def test_successful_transfer_and_retry_verify_exact_image_identities(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            config = self.prepare(root)
            loads = []
            self.assertEqual(5, install(config, SHA, root, lambda name: IDENTITY, loads.append))
            self.assertEqual(1, len(loads))
            self.assertFalse((root / ARCHIVE).exists())
            self.assertEqual(5, install(config, SHA, root, lambda name: IDENTITY, loads.append))
            self.assertEqual(1, len(loads))

    def test_corrupt_transfer_never_loads_or_removes_the_archive(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            config = self.prepare(root)
            (root / ARCHIVE).write_bytes(b"corrupted")
            with self.assertRaises(ValueError):
                install(config, SHA, root, lambda name: IDENTITY, lambda path: self.fail("Must not load corrupt images"))
            self.assertTrue((root / ARCHIVE).exists())

    def test_foreign_release_or_old_installed_image_is_rejected(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            config = self.prepare(root)
            with self.assertRaises(ValueError):
                install(config, "c" * 40, root)
            with self.assertRaises(ValueError):
                install(config, SHA, root, lambda name: "sha256:" + "c" * 64, lambda path: None)
            self.assertTrue((root / ARCHIVE).exists())

    def test_compose_or_service_set_cannot_expand_the_verified_release(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            config = self.prepare(root)
            wrong = copy.deepcopy(config)
            wrong["services"]["admin-service"]["image"] = "unverified:latest"
            with self.assertRaises(ValueError):
                install(wrong, SHA, root)
            wrong = copy.deepcopy(config)
            wrong["services"]["other"] = {"build": {"context": "."}, "image": "other"}
            with self.assertRaises(ValueError):
                install(wrong, SHA, root)


if __name__ == "__main__":
    unittest.main()
