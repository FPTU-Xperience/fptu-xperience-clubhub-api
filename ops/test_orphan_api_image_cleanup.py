from pathlib import Path
import unittest
from unittest.mock import patch

import observe_orphan_api_images as cleanup


class OrphanImageCleanupTests(unittest.TestCase):
    def setUp(self):
        self.tag = sorted(cleanup.PINNED)[0]
        self.image_id = cleanup.PINNED[self.tag]
        self.digest = f"{self.tag.rsplit(':', 1)[0]}@{self.image_id}"
        self.root = Path("/not-opened")
        self.protection = cleanup.Protection(set(), set(), {"containers": [], "retainedReleases": {}})
        self.probe = self.enterContext(patch.object(cleanup, "read_protection", return_value=self.protection))
        self.details = self.enterContext(patch.object(cleanup, "image_details", side_effect=self.details_for))
        self.measure = self.enterContext(patch.object(cleanup, "reported_unique_sizes", return_value={}))
        self.removal = self.enterContext(patch.object(cleanup, "lines", return_value=[]))

    def details_for(self, tag):
        if tag == self.tag:
            return self.image_id, [self.tag], [self.digest]
        return None

    def test_dry_run_checks_target_without_removal(self):
        cleanup.execute(self.root)
        self.removal.assert_not_called()
        self.probe.assert_called_once_with(self.root)

    def test_outside_alias_or_digest_blocks_removal(self):
        for aliases, digests in (
            ([self.tag, "fptux:latest"], [self.digest]),
            ([self.tag], [f"another-repository@{self.image_id}"]),
            ([self.tag], [self.digest, self.digest]),
        ):
            with self.subTest(aliases=aliases, digests=digests):
                self.details.side_effect = lambda tag: (self.image_id, aliases, digests) if tag == self.tag else None
                with self.assertRaisesRegex(ValueError, "alias|digest"):
                    cleanup.execute(self.root, apply=True)
                self.removal.assert_not_called()

    def test_changed_pinned_id_blocks_removal(self):
        self.details.side_effect = lambda tag: ("sha256:" + "1" * 64, [tag], [self.digest])
        with self.assertRaisesRegex(ValueError, "Changed full image ID"):
            cleanup.execute(self.root, apply=True)
        self.removal.assert_not_called()

    def test_protected_container_id_or_canonical_digest_blocks_removal(self):
        self.protection.ids.add(self.image_id)
        with self.assertRaisesRegex(ValueError, "Container or retained release"):
            cleanup.execute(self.root, apply=True)
        self.protection.ids.clear()
        self.protection.refs.add(f"docker.io/library/{self.digest}")
        with self.assertRaisesRegex(ValueError, "Container or retained release"):
            cleanup.execute(self.root, apply=True)
        self.removal.assert_not_called()

    def test_protected_image_audit_rechecked_before_deletion(self):
        changed = cleanup.Protection(set(), {self.image_id}, {"containers": [self.image_id]})
        self.probe.side_effect = [self.protection, changed, self.protection]
        with self.assertRaisesRegex(ValueError, "Protected image audit changed before removal"):
            cleanup.execute(self.root, apply=True)
        self.removal.assert_not_called()

    def test_apply_removes_only_exact_tag_and_absent_retry_skips(self):
        def remove(*args):
            self.details.side_effect = lambda tag: None
            return ["Untagged: " + self.tag]

        self.removal.side_effect = remove
        cleanup.execute(self.root, apply=True)
        self.removal.assert_called_once_with("image", "rm", "--no-prune", self.tag)
        cleanup.execute(self.root, apply=True)
        self.removal.assert_called_once()

    def test_removal_rejects_any_image_id_or_tag_outside_allowlist(self):
        for ref in (self.image_id, "fptux-api-activity-service:latest", self.tag + "-other", "--force"):
            with self.subTest(ref=ref), self.assertRaisesRegex(ValueError, "exact tag allowlist"):
                cleanup.remove_exact_tag(ref)
        self.removal.assert_not_called()


if __name__ == "__main__":
    unittest.main()
