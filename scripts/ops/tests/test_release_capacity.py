from copy import deepcopy
import json
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import Mock

from test_release import ReleaseFixture, deploy, module, ROOT

capacity = module("release_capacity", ROOT / "scripts/ops/release_capacity.py")


class CapacityRuntime:
    def __init__(self, fixture, slot):
        self.bundle = fixture.bundle.resolve()
        self.state = fixture.state
        self.env_file = fixture.env
        self.project = "transcendence"
        self.manifest = deploy.load_manifest(self.bundle)
        self.release = self.manifest["release"]
        self.attempt = self.state / "attempts" / self.release
        self.attempt.mkdir(parents=True)
        self.environment = {}
        self.command = ["docker", "compose", "--env-file", str(self.env_file)]
        self.slot = "trn-slot-" + self.manifest["revision"][:12] if slot else None
        self.config = fixture.config()
        self.env_file.write_text("UNRELATED='private$keep'\nTRN_SPLIT_PROFILE_READS=true\n")
        self.values = {component: {} for component in self.config["services"]}
        defaults = ["true", "false", "true", "0", "", "2500", "true", "true", "60", "64"]
        for (variable, components), default in zip(capacity.SWITCHES.values(), defaults):
            for c in components:
                self.config["services"][c]["environment"][variable] = default
        for c in self.manifest["images"]:
            self.values[c] = dict(self.config["services"][c]["environment"], PRIVATE="private$keep")
        self.restarts = []
        self.failures = []
        self.unexpected_env = False
        deployed = self.attempt / "deployed.json"
        deploy.write_json(deployed, self.config)
        if self.slot:
            names = {self.slot + "-" + c: self.config["services"][c] for c in ("web", "webapi")}
            deploy.write_json(self.attempt / "candidate.json", {"services": names})
        (self.state / "current").symlink_to(self.bundle, target_is_directory=True)
        deploy.write_json(self.state / "current.json", dict(release=self.release, config=str(deployed), candidate=self.slot,
                          mode="blue-green" if slot else "replace"))

    def cid(self, key):
        return "container-" + key

    def inspect(self, key):
        component = key.removeprefix((self.slot or "") + "-")
        if self.slot and component != "service":
            assert key.startswith(self.slot + "-")
        return {"Image": self.manifest["images"][component], "Config": {
            "Env": [k + "=" + v for k, v in self.values[component].items()]}, "State": {"Health": {"Status": "healthy"}}}

    def wait(self, names):
        assert len(names) == 1

    def run(self, argv):
        assert argv[:3] == ["docker", "image", "inspect"]
        return argv[3]

    def compose(self, *args):
        if args[0] == "config":
            config = deepcopy(self.config)
            path = Path(self.command[self.command.index("--env-file") + 1])
            for line in path.read_text().splitlines():
                key, _, val = line.partition("=")
                if key in capacity.SWITCHES:
                    var, components = capacity.SWITCHES[key]
                    for c in components:
                        config["services"][c]["environment"][var] = val
            if self.unexpected_env and path != self.env_file:
                config["services"]["service"]["environment"]["PRIVATE"] = "unexpected"
            return json.dumps(config)
        assert args[:-1] == ("up", "-d", "--no-deps", "--no-build", "--pull", "never", "--force-recreate")
        key = args[-1]
        overlay = json.loads(Path(self.command[-1]).read_text())
        component = key.removeprefix((self.slot or "") + "-")
        self.values[component] = {k: v.replace("$$", "$") for k, v in overlay["services"][key]["environment"].items()}
        self.restarts.append(key)
        if self.failures and self.failures.pop(0):
            raise RuntimeError("container readiness failure")
        return ""


class CapacityTests(ReleaseFixture):
    def apply(self, engine, *settings, recover=False, probe=None):
        args = SimpleNamespace(action="recover-capacity" if recover else "capacity", set_capacity=settings,
                               base_url="https://web", api_url="https://api", profile_path="/profile")
        capacity.change_capacity(engine, args, deploy.write_json, probe or Mock())

    def test_blue_green_uses_only_affected_slots_and_preserves_runtime_secrets(self):
        engine = CapacityRuntime(self, True)
        probe = Mock()
        self.apply(engine, "TRN_SPLIT_PROFILE_READS=false", probe=probe)
        self.assertEqual(engine.restarts, [engine.slot + "-web"])
        self.assertEqual(engine.values["web"]["PRIVATE"], "private$keep")
        self.assertEqual(probe.call_count, 2)
        probe.assert_called_with("https://web", engine.manifest["revision"], "/profile", route=engine.slot, api_url="https://api")
        for file, name in (("deployed.json", "web"), ("candidate.json", engine.slot + "-web")):
            env = json.loads((engine.attempt / file).read_text())["services"][name]["environment"]
            self.assertEqual(env["TRN_SPLIT_PROFILE_READS"], "false")
        self.assertEqual(self.env.read_text(), "UNRELATED='private$keep'\nTRN_SPLIT_PROFILE_READS=false\n")
        self.apply(engine, "TRN_SPLIT_PROFILE_READS=false")
        self.assertEqual(len(engine.restarts), 1)

    def test_worker_wal_budget_is_changed_as_a_unit(self):
        engine = CapacityRuntime(self, True)
        self.apply(engine, "MAINTENANCE_WRITE_WINDOW_SECONDS=90", "MAINTENANCE_WRITE_WINDOW_MIB=80")
        self.assertEqual(engine.restarts, ["service"])
        self.assertEqual(engine.values["service"]["StorageMaintenance__WriteBudget__WindowSeconds"], "90")
        self.assertEqual(engine.values["service"]["StorageMaintenance__WriteBudget__MegabytesPerWindow"], "80")

    def test_failed_adoption_restores_files_and_only_changed_containers(self):
        engine = CapacityRuntime(self, True)
        before = {p: p.read_bytes() for p in (engine.attempt / "candidate.json", engine.attempt / "deployed.json", self.env)}
        values = deepcopy(engine.values)
        engine.failures = [False, True]
        with self.assertRaisesRegex(RuntimeError, "readiness failure"):
            self.apply(engine, "PRO_PLAYRATE_PROJECTION_ENABLED=true", "BUILD_LAB_CAPACITY_AWARE_SCHEDULING=false")
        self.assertEqual(engine.values, values)
        self.assertEqual(set(engine.restarts), {"service", engine.slot + "-webapi"})
        self.assertEqual(before, {p: p.read_bytes() for p in before})
        self.assertFalse((engine.state / "capacity-transaction.json").exists())

    def test_interruption_requires_explicit_recovery_and_replace_mode_is_supported(self):
        engine = CapacityRuntime(self, False)
        with self.assertRaises(KeyboardInterrupt):
            self.apply(engine, "CHAMPION_BUILD_PARTITION_ID=103", "CHAMPION_BUILD_PARTITION_ROLE=MIDDLE",
                       "CHAMPION_BUILD_PARTITION_MAX_ROWS=3000", probe=Mock(side_effect=[None, KeyboardInterrupt]))
        self.assertTrue((engine.state / "capacity-transaction.json").exists())
        with self.assertRaisesRegex(RuntimeError, "awaiting recovery"):
            self.apply(engine, "TRN_SPLIT_PROFILE_READS=false")
        self.apply(engine, recover=True)
        self.assertEqual(engine.restarts, ["service", "service"])
        self.assertEqual(engine.values["service"]["Analytics__ClickHouse__BuildPartitionChampionId"], "0")
        self.assertFalse((engine.state / "capacity-transaction.json").exists())

    def test_refuses_env_drift_wrong_release_and_unrelated_rendered_changes(self):
        engine = CapacityRuntime(self, True)
        with self.assertRaises(ValueError):
            self.apply(engine, "CHAMPION_BUILD_PARTITION_ID=103")
        engine.unexpected_env = True
        with self.assertRaisesRegex(ValueError, "unrelated"):
            self.apply(engine, "TRN_SPLIT_PROFILE_READS=false")
        engine.unexpected_env = False
        engine.values["web"]["TRN_SPLIT_PROFILE_READS"] = "false"
        with self.assertRaisesRegex(ValueError, "retained"):
            self.apply(engine, "TRN_SPLIT_PROFILE_READS=false")
        engine.release += "-old"
        with self.assertRaisesRegex(ValueError, "active signed"):
            self.apply(engine, "TRN_SPLIT_PROFILE_READS=false")
        self.assertFalse(engine.restarts)
        self.assertFalse((engine.state / "capacity-transaction.json").exists())

    def test_validates_capacity_values_and_preserves_private_env(self):
        for settings in (["DATABASE_PASSWORD=x"], ["TRN_SPLIT_PROFILE_READS=yes"], ["CHAMPION_BUILD_PARTITION_ID=-1"],
                         ["MAINTENANCE_WRITE_WINDOW_SECONDS=0"], ["MAINTENANCE_WRITE_WINDOW_MIB=4097"],
                         ["CHAMPION_BUILD_PARTITION_MAX_ROWS=20001"], ["CHAMPION_BUILD_PARTITION_ROLE=FAKE"],
                         ["TRN_SPLIT_PROFILE_READS=false", "TRN_SPLIT_PROFILE_READS=true"]):
            with self.assertRaises(ValueError):
                capacity.parse_settings(settings)
        with self.assertRaises(ValueError):
            capacity.with_settings(b"TRN_SPLIT_PROFILE_READS=true\nTRN_SPLIT_PROFILE_READS=false\n", {"TRN_SPLIT_PROFILE_READS": "true"})
