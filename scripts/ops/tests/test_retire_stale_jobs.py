import fcntl
import importlib.util
import io
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[1] / "retire-stale-jobs.py"
spec = importlib.util.spec_from_file_location("retire_probes", SCRIPT)
cleanup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cleanup)
SQL = SCRIPT.with_name("retire-stale-probes.sql").read_text()


class ProbeMaintenanceTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.args = SimpleNamespace(maintenance=root, container="fixture", after=0, batches=2,
                                    size=2, delay=0, apply=False, pending=False, superseded=False)
        for name in ["exclusive.lock", "run.lock"]:
            (root / name).touch()
        db = self.enterContext(patch.object(cleanup.subprocess, "Popen")).return_value.__enter__.return_value
        db.stdin = io.StringIO()
        self.db = db
        self.enterContext(patch("builtins.print"))

    def test_preview_never_sends_a_write_or_takes_row_locks(self):
        self.db.stdout = io.StringIO("100\n42|1|1\n1\n")
        cleanup.run(SQL, self.args)
        commands = self.db.stdin.getvalue()
        self.assertIn("BEGIN READ ONLY", commands)
        for mutation in ["DELETE FROM", "UPDATE public.", "INSERT INTO", "FOR UPDATE", "pg_try_advisory"]:
            self.assertNotIn(mutation, commands)

    def test_batch_counts_must_agree_before_commit(self):
        self.args.apply = True
        self.db.stdout = io.StringIO("100\n42|2|2|2|2|1\n0\n")
        with self.assertRaisesRegex(RuntimeError, "verification failed"):
            cleanup.run(SQL, self.args)
        self.assertIn("ROLLBACK;", self.db.stdin.getvalue())
        self.assertNotIn("COMMIT;", self.db.stdin.getvalue())

    def test_large_batch_keeps_the_requested_upper_bound(self):
        self.args.size = 5000
        self.db.stdout = io.StringIO("6000\n6000|5000|4900\n1\n")
        cleanup.run(SQL, self.args)
        self.assertIn("LIMIT 5000", self.db.stdin.getvalue())
        self.assertIn("statement_timeout = '120s'", self.db.stdin.getvalue())

    def test_pending_preview_reads_one_page_without_a_queue_cursor(self):
        self.args.pending = True
        self.db.stdout = io.StringIO("100\n0|2|2\n1\n")
        cleanup.run(SCRIPT.with_name("expire-pending-probes.sql").read_text(), self.args)
        commands = self.db.stdin.getvalue()
        self.assertEqual(commands.count("BEGIN READ ONLY;"), 1)
        self.assertNotIn("UPDATE", commands)
        self.assertNotIn("max(id) FROM page", commands)

    def test_scan_advances_past_skips_and_stops_at_the_initial_high_water_mark(self):
        self.args.apply = True
        self.db.stdout = io.StringIO("100\n42|2|0|0|0|0\n1\n100|2|1|1|1|1\n1\n")
        cleanup.run(SQL, self.args)
        commands = self.db.stdin.getvalue()
        self.assertIn("WHERE id > 42 AND id <= 100", commands)
        self.assertEqual(commands.count("COMMIT;"), 2)

    def test_superseded_ticks_require_all_three_counts_to_match(self):
        self.args.superseded = self.args.apply = True
        self.db.stdout = io.StringIO("100\n60|2|1|1|1\n1\n100|1|1|1|0\n0\n")
        with self.assertRaisesRegex(RuntimeError, "verification failed"):
            cleanup.run(SCRIPT.with_name("retire-superseded-ticks.sql").read_text(), self.args)
        self.assertEqual(self.db.stdin.getvalue().count("COMMIT;"), 1)
        self.assertIn("ROLLBACK;", self.db.stdin.getvalue())

    def test_defers_during_exclusive_maintenance(self):
        self.args.apply = True
        for name in ["exclusive.lock", "run.lock"]:
            with (self.args.maintenance / name).open("rb") as held:
                fcntl.flock(held, fcntl.LOCK_EX)
                self.db.stdout = io.StringIO("100\n")
                cleanup.run(SQL, self.args)
                self.assertNotIn("BEGIN;", self.db.stdin.getvalue())
