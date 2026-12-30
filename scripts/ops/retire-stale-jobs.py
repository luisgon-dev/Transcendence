"""One-shot cleanup of unstarted live checks or superseded recurring jobs."""
import argparse
import fcntl
from pathlib import Path
import subprocess
import time


def run(sql, args):
    # The same two locks as ArchiveMaintenanceLease.TryAcquire(exclusive: false).
    with (args.maintenance / "exclusive.lock").open("rb") as priority, \
         (args.maintenance / "run.lock").open("rb") as storage, \
         subprocess.Popen(["docker", "exec", "-i", args.container, "sh", "-c",
                           'exec psql -X -qAt -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB"'],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as db:
        def query(statement):
            db.stdin.write(statement + "\n")
            db.stdin.flush()
            line = db.stdout.readline()
            if not line:
                raise RuntimeError("Database command failed. Check the last committed queue ID.")
            return [int(field) for field in line.split("|")]

        cursor = args.after
        upper, = query("SELECT coalesce(max(id),0) FROM hangfire.jobqueue;")
        total = 0
        print(f"apply={args.apply} after={cursor} through={upper}", flush=True)
        if not args.apply:
            last = "0" if args.pending else "coalesce((SELECT max(id) FROM page),0)"
            sql = sql.split("    FOR UPDATE OF ")[0] + f""")
                SELECT {last}, (SELECT count(*) FROM page), count(*) FROM candidates;"""
        expected = (2 if args.pending else 3 if args.superseded else 4) if args.apply else 1
        for batch in range(1, args.batches + 1):
            start = time.monotonic()
            try:
                fcntl.flock(priority, fcntl.LOCK_SH | fcntl.LOCK_NB)
                fcntl.flock(storage, fcntl.LOCK_SH | fcntl.LOCK_NB)
            except BlockingIOError:
                print(f"Storage maintenance active. Paused after={cursor}", flush=True)
                return
            finally:
                fcntl.flock(priority, fcntl.LOCK_UN)
            try:
                page = sql.replace(":after_id", str(cursor)).replace(":through_id", str(upper)).replace(":page_size", str(args.size))
                begin = "BEGIN;" if args.apply else "BEGIN READ ONLY;"
                last, scanned, *counts = query(begin + f"""
                    SET LOCAL statement_timeout = '{120 if args.size > 500 else 15}s';
                    SET LOCAL lock_timeout = '250ms';
                    SET LOCAL idle_in_transaction_session_timeout = '10s';
                    SET LOCAL enable_mergejoin = off;
                    SET LOCAL enable_hashjoin = off;
                    SET LOCAL jit = off;
                    """ + page)
                if len(counts) != expected or len(set(counts)) != 1 or not 0 <= counts[0] <= scanned <= args.size:
                    query("ROLLBACK; SELECT 0;")
                    raise RuntimeError(f"Batch verification failed after {cursor}: {counts}")
                query("COMMIT; SELECT 1;")
            finally:
                fcntl.flock(storage, fcntl.LOCK_UN)
            total += counts[0]
            elapsed = time.monotonic() - start
            cursor = last or cursor
            if batch == 1 or batch % 20 == 0 or scanned < args.size or batch == args.batches:
                print(f"batch={batch} after={cursor} scanned={scanned} matched={counts[0]} total={total} seconds={elapsed:.3f}", flush=True)
            if scanned < args.size or (not args.pending and cursor >= upper) or (args.pending and not args.apply):
                break
            time.sleep(args.delay)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--maintenance", type=Path, required=True)
    parser.add_argument("--container", default="transcendence-postgres")
    parser.add_argument("--after", type=int, default=0)
    parser.add_argument("--batches", type=int, default=1)
    parser.add_argument("--size", type=int, default=25)
    parser.add_argument("--delay", type=float, default=0.25)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--pending", action="store_true", help="Process only undispatched live checks")
    mode.add_argument("--superseded", action="store_true", help="Process only redundant maintenance and analytics ticks")
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    if args.after < 0 or not 1 <= args.size <= 5000 or not 1 <= args.batches <= 2500 or not 0.05 <= args.delay <= 30:
        parser.error("Use a nonnegative cursor, 1..5000 rows, 1..2500 batches and delay 0.05..30 seconds")
    source = "expire-pending-probes.sql" if args.pending else "retire-stale-probes.sql"
    if args.superseded:
        source = "retire-superseded-ticks.sql"
    run(Path(__file__).with_name(source).read_text(), args)
