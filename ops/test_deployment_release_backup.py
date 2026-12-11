from pathlib import Path
import unittest


WORKFLOW = Path(__file__).resolve().parents[1] / ".github" / "workflows" / "deployment.yml"


class DeploymentBackupPolicyTests(unittest.TestCase):
    def setUp(self):
        self.workflow = WORKFLOW.read_text(encoding="utf-8")

    def test_existing_sqlserver_backups_do_not_write_into_the_database_volume(self):
        self.assertIn('container_backup_dir="/tmp/clubreporthub-backups/${backup_timestamp}"', self.workflow)
        self.assertIn('backup_root="${TARGET_ROOT}/database-backups"', self.workflow)
        self.assertNotIn("/var/opt/mssql/backup_", self.workflow)

    def test_backup_is_verified_then_copied_and_checksummed_before_rollout(self):
        verify_index = self.workflow.index("RESTORE VERIFYONLY FROM DISK")
        copy_index = self.workflow.index('docker cp "clubreporthub-sqlserver:${container_backup_dir}/."')
        checksum_index = self.workflow.index('sha256sum -c "${backup_dir}/SHA256SUMS"')
        rollout_index = self.workflow.index('docker compose -p "${COMPOSE_PROJECT_NAME}" stop "${application_services[@]}"')

        self.assertLess(verify_index, copy_index)
        self.assertLess(copy_index, checksum_index)
        self.assertLess(checksum_index, rollout_index)


if __name__ == "__main__":
    unittest.main()