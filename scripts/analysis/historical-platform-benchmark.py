from __future__ import annotations

import argparse
import json
from pathlib import Path
import statistics
import time

import duckdb


def quote(path: Path) -> str:
    return "'" + path.resolve().as_posix().replace("'", "''") + "'"


def timed(db: duckdb.DuckDBPyConnection, sql: str, repetitions: int = 7) -> tuple[list, float]:
    expected = db.sql(sql).fetchall()
    durations = []
    for _ in range(repetitions):
        started = time.perf_counter_ns()
        result = db.sql(sql).fetchall()
        durations.append((time.perf_counter_ns() - started) / 1_000_000)
        assert result == expected, "inconsistent query result"
    return expected, round(statistics.median(durations), 3)


def main() -> None:
    parser = argparse.ArgumentParser(description="Compare normalized, compact, and partitioned Parquet synthetic match queries")
    parser.add_argument("--matches", type=int, default=25_000)
    parser.add_argument("--output-dir", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if args.matches < 1000 or args.matches > 500_000:
        parser.error("matches must be between 1,000 and 500,000")
    args.output_dir.mkdir(parents=True, exist_ok=False)
    raw_path = args.output_dir / "normalized.duckdb"
    fact_path = args.output_dir / "facts.duckdb"
    aggregate_path = args.output_dir / "aggregates.duckdb"
    parquet_path = args.output_dir / "parquet"

    db = duckdb.connect(str(raw_path), config={"threads": 2, "memory_limit": "768MB"})
    db.execute(f"""
      CREATE TABLE matches AS SELECT i AS match_id, '16.' || CAST(16 + (i % 4) AS VARCHAR) AS patch,
      CAST(i % 10 AS INTEGER) AS region, 1800 + CAST(hash(i) % 900 AS INTEGER) AS duration
      FROM range({args.matches}) t(i);
      CREATE TABLE participants AS SELECT m.match_id, CAST(n AS INTEGER) AS participant_id,
        CAST(n // 5 AS INTEGER) AS team, CAST(n % 5 AS INTEGER) AS role,
        CAST(hash(m.match_id, n) % 170 + 1 AS INTEGER) AS champion_id,
        n // 5 = m.match_id % 2 AS win, CAST(hash(m.match_id, n, 1) % 10 AS INTEGER) AS rank,
        CAST(hash(m.match_id, n, 2) % 4 AS INTEGER) AS rank_provenance,
        CAST(hash(m.match_id, n, 3) % 18000 AS INTEGER) AS gold,
        CAST(hash(m.match_id, n, 4) % 280 AS INTEGER) AS cs
      FROM matches m CROSS JOIN range(10) t(n);
      CREATE TABLE final_items AS SELECT p.match_id,p.participant_id,CAST(slot AS INTEGER) AS slot,
        CAST(hash(p.match_id,p.participant_id,slot) % 220 + 3000 AS INTEGER) AS item_id
      FROM participants p CROSS JOIN range(6) t(slot);
      CREATE TABLE timeline AS SELECT p.match_id,p.participant_id,CAST(minute AS INTEGER) AS minute,
        CAST(hash(p.match_id,p.participant_id,minute,5) % 9000 AS INTEGER) AS gold,
        CAST(hash(p.match_id,p.participant_id,minute,6) % 10000 AS INTEGER) AS xp,
        CAST(hash(p.match_id,p.participant_id,minute,7) % 200 AS INTEGER) AS cs
      FROM participants p CROSS JOIN range(2,31,2) t(minute)
      UNION ALL
      SELECT p.match_id,p.participant_id,15,CAST(hash(p.match_id,p.participant_id,15,5) % 9000 AS INTEGER),
        CAST(hash(p.match_id,p.participant_id,15,6) % 10000 AS INTEGER),CAST(hash(p.match_id,p.participant_id,15,7) % 200 AS INTEGER)
      FROM participants p;
      CREATE INDEX ix_champion ON participants(champion_id,role);
      CREATE INDEX ix_items_match ON final_items(match_id,participant_id);
      CREATE INDEX ix_timeline_match ON timeline(match_id,participant_id,minute);
      CHECKPOINT;
    """)
    raw_projection = """
      SELECT m.patch,m.region,p.match_id,p.participant_id,p.team,p.role,p.champion_id,p.win,p.rank,p.rank_provenance,
        p.gold,p.cs,o.champion_id AS opponent, a.gold-b.gold AS gold_diff, a.xp-b.xp AS xp_diff, a.cs-b.cs AS cs_diff,
        i.item_ids
      FROM participants p JOIN matches m USING(match_id)
      JOIN participants o ON o.match_id=p.match_id AND o.role=p.role AND o.team<>p.team
      JOIN timeline a ON a.match_id=p.match_id AND a.participant_id=p.participant_id AND a.minute=15
      JOIN timeline b ON b.match_id=o.match_id AND b.participant_id=o.participant_id AND b.minute=15
      JOIN (SELECT match_id,participant_id,list_sort(list_distinct(list(item_id))) AS item_ids FROM final_items GROUP BY ALL) i
      ON i.match_id=p.match_id AND i.participant_id=p.participant_id
    """
    started = time.perf_counter()
    db.execute(f"ATTACH {quote(fact_path)} AS compact")
    db.execute(f"CREATE TABLE compact.facts AS {raw_projection}")
    db.execute("CREATE INDEX ix_fact_champion ON compact.facts(champion_id,role)")
    db.execute("CHECKPOINT compact")
    fact_build_seconds = round(time.perf_counter()-started, 3)
    started = time.perf_counter()
    db.execute(f"COPY compact.facts TO {quote(parquet_path)} (FORMAT PARQUET, PARTITION_BY (patch), COMPRESSION ZSTD)")
    parquet_build_seconds = round(time.perf_counter()-started, 3)
    db.execute(f"ATTACH {quote(aggregate_path)} AS rollup")
    started = time.perf_counter()
    db.execute("""CREATE TABLE rollup.stats AS
      SELECT patch,region,champion_id,role,rank,rank_provenance,'CHAMPION' dimension,0 AS dimension_id,
        count(*) AS games,sum(win::INTEGER) AS wins,sum(gold_diff) AS gold_diff
      FROM compact.facts GROUP BY ALL
      UNION ALL
      SELECT patch,region,champion_id,role,rank,rank_provenance,'ITEM',item_id,count(*),sum(win::INTEGER),sum(gold_diff)
      FROM compact.facts,unnest(item_ids) t(item_id) GROUP BY ALL
    """)
    db.execute("CHECKPOINT rollup")
    aggregate_build_seconds = round(time.perf_counter()-started, 3)
    parquet_glob = quote(parquet_path / "**" / "*.parquet")
    parquet_scan = f"read_parquet({parquet_glob}, hive_partitioning=true)"
    champion_filter = "champion_id=103 AND role=2 AND rank_provenance=1 AND rank IN (5,6,7,8,9)"
    trend_query = lambda source: f"SELECT patch,region,count(*) games,sum(win::INTEGER) wins,sum(gold_diff) FROM {source} WHERE {champion_filter} GROUP BY ALL ORDER BY ALL"
    item_query = lambda source: f"SELECT patch,item_id,count(*) games,sum(win::INTEGER) wins FROM {source},unnest(item_ids) t(item_id) WHERE {champion_filter} GROUP BY ALL ORDER BY ALL"

    result: dict = {"fixture": {"synthetic": True, "matches": args.matches, "participants": args.matches*10,
                              "timeline_rows": args.matches*160, "item_rows": args.matches*60,
                              "patches": 4, "regions": 10, "duckdb_version": duckdb.__version__, "threads": 2,
                              "memory_limit_mb": 768, "repetitions": 7},
                    "materialization_seconds": {"compact": fact_build_seconds,"parquet": parquet_build_seconds,"aggregate": aggregate_build_seconds},
                    "queries": {}}
    for name, make_query, aggregate_query in [
        ("regional_patch_trend", trend_query,
         f"SELECT patch,region,sum(games),sum(wins),sum(gold_diff) FROM rollup.stats WHERE dimension='CHAMPION' AND {champion_filter} GROUP BY ALL ORDER BY ALL"),
        ("item_adoption", item_query,
         f"SELECT patch,dimension_id,sum(games),sum(wins) FROM rollup.stats WHERE dimension='ITEM' AND {champion_filter} GROUP BY ALL ORDER BY ALL"),
    ]:
        normalized, raw_ms = timed(db, make_query(f"({raw_projection})"))
        compact, fact_ms = timed(db, make_query("compact.facts"))
        parquet, parquet_ms = timed(db, make_query(parquet_scan))
        rollup, aggregate_ms = timed(db, aggregate_query)
        assert normalized == compact == parquet == rollup, f"result mismatch: {name}"
        result["queries"][name] = {"rows": len(normalized), "equivalent": True, "median_ms": {
            "normalized": raw_ms,"compact": fact_ms,"partitioned_parquet": parquet_ms,"incremental_rollup_read": aggregate_ms}}
    db.close()
    result["storage_bytes"] = {"normalized_db": raw_path.stat().st_size, "compact_db": fact_path.stat().st_size,
        "partitioned_parquet": sum(p.stat().st_size for p in parquet_path.rglob("*.parquet")),
        "aggregate_db": aggregate_path.stat().st_size}
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
