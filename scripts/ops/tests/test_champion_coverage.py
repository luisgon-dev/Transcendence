import importlib.util
import json
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("coverage_check", Path(__file__).resolve().parents[1] / "check_champion_coverage.py")
coverage = importlib.util.module_from_spec(spec)
spec.loader.exec_module(coverage)


def zeri():
    scope = dict(championId=221, role="BOTTOM", patch="16.24", rankTier=coverage.RANK, queueFamily=coverage.QUEUE, region="ALL")
    return dict(queueFamily=coverage.QUEUE, effectiveRole="BOTTOM",
                patchSelection=dict(state="Ready", effectivePatch="16.24", activePatch="16.24"),
                grade=dict(games=13885, rankScope=coverage.RANK),
                winRates=dict(byRoleTier=[dict(role="BOTTOM", games=13885)]),
                trend=dict(points=[dict(patch="16.24", games=13885)]),
                buildsState="Ready", matchupsState="Ready",
                builds=dict(**scope, builds=[dict(games=20, items=[3095])],
                            startingItems=[dict(games=18, items=[1086, 2003, 2003])],
                            skillOrder=dict(firstThree="QEQ", maxOrder="Q>W>E")),
                matchups=dict(**scope, allMatchups=[dict(games=27)]))


class ChampionCoverageTests(unittest.TestCase):
    def errors(self, data):
        return list(coverage.profile_errors(data, 221, "BOTTOM", "16.24"))

    def test_mid_patch_checks_data_even_when_all_states_are_ready(self):
        data = zeri()
        self.assertEqual([], self.errors(data))
        data["builds"]["builds"] = []
        data["builds"]["skillOrder"]["firstThree"] = "EWQ"
        data["matchups"]["allMatchups"] = []
        self.assertEqual(["no items", "levels 1–3", "no matchups"], self.errors(data))
        data["builds"]["rankTier"] = "ALL"
        data["matchupsState"] = "Preparing"
        self.assertEqual(["builds wrong scope", "matchups Preparing"], self.errors(data))
        data["buildsState"] = "Unavailable"
        self.assertIn("builds Unavailable", self.errors(data))

    @patch("builtins.print")
    def test_scans_home_only_links_and_direct_defaults_and_deduplicates_fragments(self, output):
        board = dict(patch="16.24", sample=dict(isEarlyPatchWindow=False), rankTier=coverage.RANK, region="ALL",
                     queueFamily=coverage.QUEUE, entries=[dict(championId=221, role="BOTTOM", games=13885)])
        tier = "/lol/champions/221?role=BOTTOM&amp;rankTier=EMERALD_PLUS"
        pages = {
            "api/tierlist?rankTier=EMERALD_PLUS": json.dumps(board),
            "web/": '<a href="/lol/champions/221?role=BOTTOM">Zeri</a>',
            "web/lol": '<a href="/lol/champions/221?role=BOTTOM">Zeri</a>',
            "web/lol/tierlist": f'<a href="{tier}">Zeri</a><a href="{tier}#matchups">Matchups</a>',
            "api/champions/221/profile?rankTier=EMERALD_PLUS&includeOptionalSections=false": json.dumps(zeri()),
            "web/lol/champions/221?role=BOTTOM": ('id="builds" aria-label="Champion matchups" Recommended setup '
                                                   'Levels 1–3 Max order Starting Items <img alt="Health Potion">×2')
        }
        pages["web/lol/champions/221?role=BOTTOM&rankTier=EMERALD_PLUS"] = pages["web/lol/champions/221?role=BOTTOM"]
        with patch.object(coverage, "read", side_effect=pages.__getitem__) as read:
            self.assertFalse(coverage.scan("web", "api", "16.24"))
            self.assertEqual(len(pages), read.call_count)
            page = pages["web/lol/champions/221?role=BOTTOM"]
            self.assertEqual(["missing Health Potion quantity"], list(coverage.page_errors(page.replace("×2", ""), 2)))
            self.assertEqual(["missing Health Potion"], list(coverage.page_errors(page.replace("Health Potion", ""), 2)))
            pages["web/lol/champions/221?role=BOTTOM"] = "No builds are available"
            self.assertTrue(coverage.scan("web", "api", "16.24"))
            pages["web/lol/champions/221?role=BOTTOM"] = pages["web/lol/champions/221?role=BOTTOM&rankTier=EMERALD_PLUS"]
            pages["web/lol/tierlist"] = "<p>Empty</p>"
            self.assertTrue(coverage.scan("web", "api", "16.24"))
            with self.assertRaises(ValueError):
                coverage.scan("web", "api", "16.23")
            board["sample"]["isEarlyPatchWindow"] = True
            pages["api/tierlist?rankTier=EMERALD_PLUS"] = json.dumps(board)
            read.reset_mock()
            self.assertFalse(coverage.scan("web", "api", None))
            read.assert_called_once()
