import argparse
import hashlib
import json
import math
import urllib.parse
import urllib.request


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def verify(api, patch, champion, profile):
    def read(route, **params):
        url = api.rstrip("/") + "/" + route + "?" + urllib.parse.urlencode(params)
        with urllib.request.urlopen(url, timeout=35) as response:
            payload = response.read(4 * 1024 * 1024 + 1)
        require(len(payload) <= 4 * 1024 * 1024, "Public response exceeded the comparison limit")
        return json.loads(payload)

    results = {}

    def record(feature, evidence, rows):
        encoded = json.dumps(evidence, separators=(",", ":"), sort_keys=True, allow_nan=False)
        results[feature] = {"observations": rows, "sha256": hashlib.sha256(encoded.encode()).hexdigest()}

    def validate_rate(row):
        require(0 <= row["wins"] <= row["games"], "Wins exceed the cohort")
        if row["games"] and row["winRate"] is not None:
            require(math.isclose(row["winRate"], row["wins"] / row["games"], abs_tol=1e-6), "Win rate differs from counts")

    expanded = read("analytics/tierlist", patch=patch, includeLowSample="true", includeOffMeta="true")
    board = read("analytics/tierlist", patch=patch)
    require(expanded["computedAtUtc"] == board["computedAtUtc"], "Tier board refreshed during comparison")
    require(expanded["patch"] == patch == board["patch"], "Tier board resolved another patch")
    entries = expanded["entries"]
    eligible = (row for row in entries if not row["isLowSample"] and not row["isOffMeta"])
    visible = [dict(row, rank=i) for i, row in enumerate(eligible, 1)]
    require(board["entries"] == visible, "Tier default ordering or visibility filters differ")
    for i, row in enumerate(entries, 1):
        require(row["rank"] == i and row["grade"] in ("S", "A", "B", "C", "D"), "Tier display rank or grade is invalid")
        require(row["isOffMeta"] == (not row["isLowSample"] and row["pickRate"] < 0.003),
                "Tier pick share filter differs")
    require(expanded["totalEntryCount"] == len(entries)
            and expanded["lowSampleCount"] == sum(row["isLowSample"] for row in entries)
            and expanded["offMetaCount"] == sum(row["isOffMeta"] for row in entries),
            "Tier sample counts differ")
    record("tier", {"entries": entries, "confidence": expanded["confidence"]}, len(entries))

    pro = read("analytics/pro/champions", patch=patch, scope="pro")
    players = pro["champions"]
    require(pro["patch"] == patch, "Pro board resolved another patch")
    seen = set()
    for row in players:
        validate_rate(row)
        require(0 < row["uniquePlayers"] <= row["games"] and row["championId"] not in seen, "Invalid pro population")
        seen.add(row["championId"])
    ranks = [(r["games"], r["winRate"]) for r in players]
    require(ranks == sorted(ranks, reverse=True), "Pro rank order differs")
    require(sum(r["games"] for r in players) == pro["sample"]["sampleSize"], "Pro sample size differs")
    record("pro", players, len(players))

    scope = {"patch": patch, "rankTier": "EMERALD_PLUS", "region": "NA1"}
    draft = read("draft/catalog", **scope)
    selection = draft["patchSelection"]
    require(selection["effectivePatch"] == patch and draft["catalogPatch"] in (patch, selection["activePatch"]),
            "Draft evidence or champion metadata resolved an unexpected patch")
    roles = []
    for c in draft["champions"]:
        for role in c["roles"]:
            observed = role["observed"]
            validate_rate(observed)
            require(observed["scope"]["patch"] == patch, "Draft evidence came from another patch")
            roles.append((c["championId"], role["role"], observed))
    record("draft", [draft["catalogPatch"], roles], len(roles))

    history = read(f"analytics/history/{champion}", endingPatch=patch, window=2)
    require(any(p["patch"] == patch for p in history["trend"]), "Historical window omitted the ending patch")
    for point in history["trend"]:
        validate_rate(point)
        require(sum(point["provenance"].values()) == point["games"], "Historical provenance does not cover the cohort")
        require(0 <= point["laneGames"] <= point["games"], "Historical lane count exceeds the cohort")
    historical = [{k: v for k, v in point.items() if k != "updatedAtUtc"} for point in history["trend"]]
    record("history", [historical, history["matchups"], history["items"], history["regions"], history["ranks"]],
           sum(point["games"] for point in historical))

    builds = read(f"draft/build/{champion}", role="MIDDLE", opponentChampionId=238, **scope)["buildLab"]
    stages = builds["stages"]
    require(builds["available"] or not stages, "Unavailable build contains stages")
    for stage in stages:
        require(stage["scope"] in ("MATCHUP", "REGION", "ALL"), "Unknown build cohort")
        keys = set()
        for option in stage["options"]:
            require(option["actionKey"] not in keys and 0 < option["games"] <= stage["games"] + 1e-6,
                    "Build option is duplicated or exceeds its stage")
            require(0 <= option["winRate"] <= 1 and 0 <= option["pickRate"] <= 1, "Invalid build rate")
            keys.add(option["actionKey"])
    record("builds", [builds["available"], builds["unavailableReason"], stages, builds["summary"]],
           sum(len(s["options"]) for s in stages))

    identity = "/".join(urllib.parse.quote(part, safe="") for part in profile)
    lookup = read("summoners/" + identity)
    require(lookup["status"] == "ready", "The comparison profile is unavailable")
    player = lookup["profile"]["summonerId"]
    coach = read(f"summoners/{player}/coaching")
    games = coach["recentGames"]
    coverage = coach["coverage"]
    require(0 <= coverage["recentTimelineGames"] <= coverage["recentAnalyzedGames"] <= coverage["recentKnownGames"],
            "Coaching coverage exceeds its source population")
    game = next((g for g in games if g["hasTimeline"] and g["materialized"]), None)
    review = None
    if game:
        review = read(f"summoners/{player}/coaching/matches/" + urllib.parse.quote(game["matchId"], safe=""))
        require(review["game"]["matchId"] == game["matchId"], "Coaching returned a different match")
        times = [f["timestampMs"] for f in review["frames"]]
        require(review["status"] == "ready" and times and times == sorted(set(times)), "Invalid captured coaching timeline")
    record("coaching", [coverage, games, coach["metrics"], review], len(games))
    return results


def main():
    parser = argparse.ArgumentParser(description="Check public analytical cohorts and compare APIs serving identical source data.")
    parser.add_argument("--api", required=True, help="Public API prefix ending in /lol")
    parser.add_argument("--patch", required=True)
    parser.add_argument("--champion", type=int, default=103)
    parser.add_argument("--profile", nargs=3, default=["na", "Kronic", "NA1"], metavar=("REGION", "NAME", "TAG"))
    parser.add_argument("--reference-api", help="Reference API prefix serving the same fixed corpus")
    args = parser.parse_args()
    results = verify(args.api, args.patch, args.champion, args.profile)
    print(json.dumps({"patch": args.patch, "checks": results}, sort_keys=True))
    if args.reference_api:
        reference = verify(args.reference_api, args.patch, args.champion, args.profile)
        differences = [feature for feature in results if results[feature] != reference[feature]]
        require(not differences, "Cohort evidence differs for " + ", ".join(differences))


if __name__ == "__main__":
    main()
