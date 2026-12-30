import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from release_pg_backup import NativeBackups


class OffhostRestoreReceiptTests(unittest.TestCase):
    def test_receipt_is_for_the_restored_source_only(self):
        with tempfile.TemporaryDirectory() as directory:
            NativeBackups.publish_offhost_receipt(directory, "serving", "recovery", 123)
            path = Path(directory, "serving.prom")
            self.assertEqual(path.read_text(), "transcendence_offhost_restore_last_success_timestamp_seconds 123\n")
            for source in ("recovery", "../serving"):
                with self.assertRaises(ValueError):
                    NativeBackups.publish_offhost_receipt(directory, source, "recovery", 456)
            self.assertEqual(path.read_text(), "transcendence_offhost_restore_last_success_timestamp_seconds 123\n")
