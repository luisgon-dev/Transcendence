"""Read-only public smoke test for the populated part of a patch."""
import argparse
import json
import re
import time
from html.parser import HTMLParser
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlsplit
from urllib.request import urlopen

RANK = "EMERALD_PLUS"
QUEUE = "RANKED_SOLO_DUO"


class ChampionLinks(HTMLParser):
    def __init__(self, html):
        super().__init__()
        self.links = {}
        self.feed(html)

    def handle_starttag(self, tag, attrs):
        if tag != "a":
            return
        url = urlsplit(dict(attrs).get("href") or "")
        match = re.fullmatch(r"/lol/champions/(\d+)/?", url.path)
        if not match or url.netloc or url.scheme:
            return
        query = parse_qs(url.query)
        if query.get("rankTier", [RANK]) != [RANK] or set(query) - {"rankTier", "role"}:
            raise ValueError(f"unexpected default filters on {url.path}?{url.query}")
        path = url._replace(fragment="").geturl()
        self.links[path] = (int(match[1]), query.get("role", [None])[0])


def read(url):
    for attempt in range(3):
        time.sleep(0.6)
        try:
            with urlopen(url, timeout=20) as response:
                return response.read().decode()
        except HTTPError as error:
            if attempt == 2 or error.code not in (429, 502, 503, 504):
                raise
            time.sleep(5 * (attempt + 1))


def profile_errors(data, champion, role, patch):
    selection = data.get("patchSelection") or {}
    if selection.get("state") != "Ready" or selection.get("effectivePatch") != patch or selection.get("activePatch") != patch:
        yield "wrong or unpublished patch"
    if data.get("queueFamily") != QUEUE or data.get("effectiveRole") != role:
        yield "wrong queue or effective role"
    grade = data.get("grade") or {}
    if grade.get("rankScope") != RANK or not grade.get("games"):
        yield "grade"
    if not any(r["role"] == role and r["games"] > 0 for r in (data.get("winRates") or {}).get("byRoleTier", [])):
        yield "win rates"
    if not any(r["patch"] == patch and r["games"] > 0 for r in (data.get("trend") or {}).get("points", [])):
        yield "trend"
    scope = dict(championId=champion, role=role, patch=patch, region="ALL", rankTier=RANK, queueFamily=QUEUE)
    for name in ("builds", "matchups"):
        section = data.get(name) or {}
        state = data.get(name + "State")
        if state != "Ready":
            yield f"{name} {state}"
        elif any(section.get(key) != value for key, value in scope.items()):
            yield f"{name} wrong scope"
        elif name == "matchups":
            if not any(r["games"] > 0 for r in section.get("allMatchups", [])):
                yield "no matchups"
        else:
            if not any(r["games"] > 0 and any(r["items"]) for r in section.get("builds", [])):
                yield "no items"
            if not any(r["games"] > 0 and any(r["items"]) for r in section.get("startingItems") or []):
                yield "no starting items"
            skills = section.get("skillOrder") or {}
            start = skills.get("firstThree") or ""
            priority = (skills.get("maxOrder") or "").split(">")
            if not re.fullmatch("[QWER]{3}", start) or not start.startswith({221: "Q", 268: "W"}.get(champion, "")):
                yield "levels 1–3"
            basics = set("QWER" if champion == 77 else "QWE")
            if not set(priority) <= basics or len(priority) != len(set(priority)) or len(priority) < 2:
                yield "max order"


def page_errors(html, potions=0):
    for marker in ('id="builds"', 'aria-label="Champion matchups"', "Recommended setup", "Starting Items", "Levels 1–3", "Max order"):
        if marker not in html:
            yield f"missing {marker}"
    if potions and 'alt="Health Potion"' not in html:
        yield "missing Health Potion"
    elif potions > 1 and f"×{potions}" not in html:
        yield "missing Health Potion quantity"
    for message in ("No builds are available", "Too few games match", "No matchup stats", "still being calculated"):
        if message in html:
            yield message


def scan(web, api, expected_patch):
    board = json.loads(read(f"{api}/tierlist?rankTier={RANK}"))
    patch = board["patch"]
    if expected_patch and patch != expected_patch:
        raise ValueError(f"expected patch {expected_patch}, got {patch}")
    if board["sample"]["isEarlyPatchWindow"] and not expected_patch:
        print(f"Skipping early patch {patch}")
        return False
    if (board["rankTier"], board["region"], board["queueFamily"]) != (RANK, "ALL", QUEUE):
        raise ValueError("expected a populated mid-patch default tier list")
    roles = {r["championId"]: r["role"] for r in board["entries"] if r["games"] > 0}
    if not roles or len(roles) != len(board["entries"]):
        raise ValueError("empty, duplicate or zero-game tier list entries")

    failures = []
    pages = {}
    for path in ("/", "/lol", "/lol/tierlist"):
        links = ChampionLinks(read(web + path)).links
        if not links:
            failures.append(f"{path} no champion links")
        if path == "/lol/tierlist":
            for key in sorted(set(roles.items()) - set(links.values())):
                failures.append(f"{key} missing tier list link")
        pages.update(links)
    print(f"Patch {patch}, {len(roles)} default profiles, {len(pages)} linked pages", flush=True)
    profiles = {(c, ""): role for c, role in roles.items()}
    for champion, role in pages.values():
        if champion not in roles:
            failures.append(f"{champion} linked outside tier list")
        if role and role != roles.get(champion):
            profiles[champion, role] = role

    def check(url, validate):
        try:
            issues = list(validate(read(url)))
            if issues:
                failures.append(f"{url} {', '.join(issues)}")
        except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
            failures.append(f"{url} {error}")

    potions = {}

    def inspect_profile(body):
        data = json.loads(body)
        starters = (data.get("builds") or {}).get("startingItems") or []
        potions[champion, role] = max((row["items"].count(2003) for row in starters[:2]), default=0)
        return profile_errors(data, champion, role, patch)

    for (champion, explicit), role in sorted(profiles.items()):
        url = f"{api}/champions/{champion}/profile?rankTier={RANK}&includeOptionalSections=false"
        if explicit:
            url += f"&role={explicit}"
        check(url, inspect_profile)
    for path, (champion, role) in sorted(pages.items()):
        count = potions.get((champion, role or roles.get(champion)), 0)
        check(web + path, lambda body: page_errors(body, count))
    if not any(potions.values()):
        failures.append("no Health Potions in any opening buys")
    print(f"Health Potions in {sum(n > 0 for n in potions.values())} profiles, multiple in {sum(n > 1 for n in potions.values())}")
    for failure in failures:
        print("FAIL", failure)
    print(f"Checked {len(profiles)} profiles and {len(pages)} pages, {len(failures)} failures")
    return bool(failures)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--patch", help="Require this patch to be the active default")
    parser.add_argument("--web", default="https://transcend.kronic.one")
    parser.add_argument("--api", default="https://api.kronic.one/api/lol/analytics")
    args = parser.parse_args()
    raise SystemExit(scan(args.web.rstrip("/"), args.api.rstrip("/"), args.patch))
