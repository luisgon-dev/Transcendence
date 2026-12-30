import base64
from copy import copy, deepcopy
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import tempfile

SWITCHES = {
    "TRN_SPLIT_PROFILE_READS": ("TRN_SPLIT_PROFILE_READS", ("web",)),
    "PRO_PLAYRATE_PROJECTION_ENABLED": ("Analytics__Compute__UseProPlayrateProjection", ("service", "webapi")),
    "BUILD_LAB_CAPACITY_AWARE_SCHEDULING": ("Analytics__BuildLab__CapacityAwareScheduling", ("service",)),
    "CHAMPION_BUILD_PARTITION_ID": ("Analytics__ClickHouse__BuildPartitionChampionId", ("service",)),
    "CHAMPION_BUILD_PARTITION_ROLE": ("Analytics__ClickHouse__BuildPartitionRole", ("service",)),
    "CHAMPION_BUILD_PARTITION_MAX_ROWS": ("Analytics__ClickHouse__BuildPartitionMaxRows", ("service",)),
    "RANKED_REFRESH_INDEX_ENABLED": ("Jobs__ChampionAnalyticsIngestion__RankedRefreshIndexEnabled", ("service",)),
    "MAINTENANCE_WRITE_BUDGET_ENABLED": ("StorageMaintenance__WriteBudget__Enabled", ("service",)),
    "MAINTENANCE_WRITE_WINDOW_SECONDS": ("StorageMaintenance__WriteBudget__WindowSeconds", ("service",)),
    "MAINTENANCE_WRITE_WINDOW_MIB": ("StorageMaintenance__WriteBudget__MegabytesPerWindow", ("service",)),
}

NUMERIC_LIMITS = {
    "MAINTENANCE_WRITE_WINDOW_SECONDS": (1, 86400),
    "MAINTENANCE_WRITE_WINDOW_MIB": (1, 4096),
    "CHAMPION_BUILD_PARTITION_ID": (0, 2147483647),
    "CHAMPION_BUILD_PARTITION_MAX_ROWS": (1, 20000),
}


def parse_settings(values):
    settings = {}
    for pair in values:
        key, sep, value = pair.partition("=")
        if not sep or key not in SWITCHES or key in settings:
            raise ValueError("Provide each supported capacity key exactly once")
        if key == "CHAMPION_BUILD_PARTITION_ROLE":
            if value not in ("", "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"):
                raise ValueError("Unsupported champion build partition role")
        elif key in NUMERIC_LIMITS:
            minimum, maximum = NUMERIC_LIMITS[key]
            if not re.fullmatch(r"0|[1-9][0-9]{0,9}", value) or not minimum <= int(value) <= maximum:
                raise ValueError(f"{key} must be an integer between {minimum} and {maximum}")
        elif value not in ("true", "false"):
            raise ValueError("Boolean capacity switches require true or false")
        settings[key] = value
    if not settings:
        raise ValueError("At least one capacity setting is required")
    return settings


def replace_private(path, content):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as stream:
        temp = Path(stream.name)
        try:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        except BaseException:
            temp.unlink(missing_ok=True)
            raise
    try:
        temp.replace(path)
    finally:
        temp.unlink(missing_ok=True)


def with_settings(original, settings):
    result = original
    for key, value in settings.items():
        name = key.encode()
        assignment = name + b"=" + value.encode()
        lines = re.compile(rb"(?m)^([ \t]*(?:export[ \t]+)?" + name + rb"[ \t]*=)([^\r\n]*)")
        found = list(lines.finditer(result))
        if len(found) > 1:
            raise ValueError(f"Ambiguous duplicate assignments for {key} in the application env file")
        if found:
            line = found[0]
            scalar = re.fullmatch(rb"([ \t]*)(?:[A-Za-z0-9_]*|'[A-Za-z0-9_]*'|\"[A-Za-z0-9_]*\")([ \t]*(?:#.*)?)", line[2])
            if not scalar:
                raise ValueError(f"Use a literal value for {key} in the application env file")
            result = result[:line.start()] + line[1] + scalar[1] + value.encode() + scalar[2] + result[line.end():]
        else:
            if result and not result.endswith(b"\n"):
                result += b"\n"
            result += assignment + b"\n"
    return result


def runtime_env(container):
    return dict(item.split("=", 1) for item in container["Config"]["Env"])


def location(engine, candidate, component):
    if candidate and component != "service":
        return engine.attempt / "candidate.json", candidate, candidate + "-" + component
    return engine.attempt / "deployed.json", engine.project, component


def scoped_engine(engine, project, config):
    active = copy(engine)
    active.command = ["docker", "compose", "--project-directory", str(engine.bundle), "-p", project, "-f", str(config)]
    return active


def apply_runtime(engine, candidate, targets, write_json):
    for component, target in targets.items():
        path, project, key = location(engine, candidate, component)
        active = scoped_engine(engine, project, path)
        container = active.inspect(key) if active.cid(key) else None
        if container is None or runtime_env(container) != target["environment"] or container["Image"] != target["image"]:
            overlay = engine.attempt / "capacity-container.json"
            write_json(overlay, {"services": {key: {"environment": {
                name: value.replace("$", "$$") for name, value in target["environment"].items()
            }}}})
            try:
                launcher = copy(active)
                launcher.command = active.command + ["-f", str(overlay)]
                launcher.compose("up", "-d", "--no-deps", "--no-build", "--pull", "never", "--force-recreate", key)
            finally:
                overlay.unlink(missing_ok=True)
        active.wait([key])
        actual = active.inspect(key)
        if actual["Image"] != target["image"] or runtime_env(actual) != target["environment"]:
            raise RuntimeError(f"Unexpected effective image or environment on {component}")


def change_capacity(engine, args, write_json, wait_for_public):
    state = json.loads((engine.state / "current.json").read_text())
    deployed = engine.attempt / "deployed.json"
    if ((engine.state / "current").resolve() != engine.bundle or state["release"] != engine.release
            or Path(state["config"]).resolve() != deployed.resolve()):
        raise ValueError("Capacity changes require the active signed release")
    candidate = state.get("candidate")
    if (state["mode"], candidate) not in (("replace", None), ("blue-green", "trn-slot-" + engine.manifest["revision"][:12])):
        raise ValueError("Unrecognized active release slot")
    journal = engine.state / "capacity-transaction.json"
    paths = [deployed] + ([engine.attempt / "candidate.json"] if candidate else [])

    def probe():
        wait_for_public(args.base_url, engine.manifest["revision"], args.profile_path,
                        route=candidate, api_url=args.api_url)

    def restore(record):
        if record["release"] != engine.release or record["candidate"] != candidate or record["envFile"] != str(engine.env_file):
            raise ValueError("Recovery must use the original active release, slot and env file")
        original_env = base64.b64decode(record["env"])
        if engine.env_file.read_bytes() not in (original_env, with_settings(original_env, record["settings"])):
            raise RuntimeError("Application env changed outside this capacity transaction. Reconcile the file before recovery.")
        for path in paths:
            replace_private(path, base64.b64decode(record["files"][path.name]))
        replace_private(engine.env_file, original_env)
        apply_runtime(engine, candidate, record["targets"], write_json)
        probe()
        (engine.attempt / "capacity-history" / (record["startedAtUtc"].replace(":", "-") + ".json")).unlink(missing_ok=True)
        (engine.attempt / "capacity-container.json").unlink(missing_ok=True)
        journal.unlink()

    if args.action == "recover-capacity":
        restore(json.loads(journal.read_text()))
        return
    if journal.exists():
        raise RuntimeError("A capacity change is awaiting recovery")
    settings = parse_settings(args.set_capacity)
    if any(key in engine.environment and engine.environment[key] != value for key, value in settings.items()):
        raise ValueError("An exported environment value conflicts with the requested application setting")
    originals = {p.name: p.read_bytes() for p in paths}
    configs = {p.name: json.loads(originals[p.name]) for p in paths}
    old_env = engine.env_file.read_bytes()
    new_env = with_settings(old_env, settings)
    changes = {}
    for name, value in settings.items():
        variable, components = SWITCHES[name]
        for component in components:
            changes.setdefault(component, {})[variable] = value
    with tempfile.NamedTemporaryFile(dir=engine.env_file.parent) as preview:
        preview.write(new_env)
        preview.flush()
        preview_engine = copy(engine)
        preview_engine.command = list(engine.command)
        preview_engine.command[preview_engine.command.index("--env-file") + 1] = preview.name
        preview_engine.environment = {k: v for k, v in engine.environment.items() if k not in settings}
        expected = json.loads(engine.compose("config", "--format", "json"))
        for component, overrides in changes.items():
            expected["services"][component]["environment"].update(overrides)
        if expected != json.loads(preview_engine.compose("config", "--format", "json")):
            raise ValueError("Application env would alter unrelated Compose configuration or fail to adopt the capacity setting")
    before = {}
    for component, overrides in changes.items():
        path, project, key = location(engine, candidate, component)
        canonical = configs[deployed.name]["services"][component]
        service = configs[path.name]["services"][key]
        digest = engine.manifest["images"][component]
        if canonical["image"] != digest or service["image"] != digest:
            raise ValueError("Retained service image differs from the signed manifest")
        container = scoped_engine(engine, project, path).inspect(key)
        image = engine.run(["docker", "image", "inspect", digest, "--format", "{{.Id}}"]).strip()
        current = runtime_env(container)
        if container["Image"] != image or container["State"].get("Health", {}).get("Status") != "healthy":
            raise ValueError(f"{component} is unhealthy or running a different release")
        if any(k not in current or service["environment"].get(k) != current[k]
               or canonical["environment"].get(k) != current[k] for k in overrides):
            raise ValueError(f"Capacity environment differs from the retained configuration for {component}")
        before[component] = {"image": image, "environment": current}
        canonical["environment"].update(overrides)
        service["environment"].update(overrides)
    worker = configs[deployed.name]["services"]["service"]["environment"]
    if int(worker.get("Analytics__ClickHouse__BuildPartitionChampionId", 0)) and not worker.get("Analytics__ClickHouse__BuildPartitionRole"):
        raise ValueError("An enabled champion build partition requires a role")
    targets = deepcopy(before)
    for component, overrides in changes.items():
        targets[component]["environment"].update(overrides)
    probe()
    record = {"startedAtUtc": datetime.now(timezone.utc).isoformat(), "release": engine.release, "candidate": candidate, "envFile": str(engine.env_file),
              "env": base64.b64encode(old_env).decode(), "targets": before, "settings": settings,
              "files": {name: base64.b64encode(content).decode() for name, content in originals.items()}}
    write_json(journal, record)
    try:
        for path in paths:
            if configs[path.name] != json.loads(originals[path.name]):
                write_json(path, configs[path.name])
        apply_runtime(engine, candidate, targets, write_json)
        probe()
        if engine.env_file.read_bytes() != old_env:
            raise RuntimeError("Application env changed during capacity adoption")
        if new_env != old_env:
            replace_private(engine.env_file, new_env)
        prior = {name: before[components[0]]["environment"][variable] for name, (variable, components) in SWITCHES.items() if name in settings}
        write_json(engine.attempt / "capacity-history" / (record["startedAtUtc"].replace(":", "-") + ".json"), {
            "release": engine.release, "slot": candidate, "appliedAtUtc": datetime.now(timezone.utc).isoformat(),
            "previous": prior, "settings": settings, "services": list(targets)})
        journal.unlink()
    except Exception:
        restore(record)
        raise
