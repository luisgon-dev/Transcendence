import errno
import importlib.util
import io
import json
import os
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('native_backup', Path(__file__).parents[1] / 'release_pg_backup.py')
native = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native)


def entry(number, parent=None, time=None):
    return dict(id=f'{number:064x}', time=time or f'2026-{number:02d}-01T00:00:00Z', tags=[
        native.TAG, 'trn-verified', 'trn-system:fixture',
        'trn-kind:' + ('full' if parent is None else 'incremental'),
        'trn-parent:' + (f'{parent:064x}' if parent is not None else 'none')])


class NativeImageTests(unittest.TestCase):
    index = native.CURRENT_INDEX
    child = native.LEGACY_CHILDREN[index, native.PLATFORM]

    def fixture(self):
        info = dict(image="postgres@" + self.index, platform=native.PLATFORM)
        official = native.OFFICIAL + "@" + self.index
        root = dict(Descriptor=dict(digest=self.index, mediaType=native.OCI_INDEX),
                    RepoDigests=["my.registry/postgres@" + self.index, info["image"]])
        child = dict(Descriptor=dict(digest=self.child, mediaType=native.OCI_MANIFEST, annotations={
            "org.opencontainers.image.url": "https://hub.docker.com/_/postgres",
            "org.opencontainers.image.source": "https://github.com/docker-library/postgres.git#rev:path",
        }), Os="linux", Architecture="amd64")
        return info, official, root, child

    def test_exact_cached_index_and_platform_are_used_not_first_repo_digest(self):
        info, official, root, child = self.fixture()
        with tempfile.TemporaryDirectory() as tmp:
            engine = native.NativeBackups(Mock(), tmp)
            with patch.object(engine, "call", side_effect=[json.dumps(root), json.dumps(child)]) as call:
                self.assertEqual(engine.cached_image(info), official)
                self.assertEqual(call.call_args_list[0].args[0][:4], ["docker", "image", "inspect", official])
                self.assertEqual(call.call_args_list[1].args[0][:6],
                                 ["docker", "image", "inspect", "--platform", native.PLATFORM, official])
            with patch.object(native.os, "getuid", create=True, return_value=0), \
                 patch.object(native.os, "getgid", create=True, return_value=0):
                command = engine.tool(official, tmp, ["pg_verifybackup"])
                self.assertIn("--pull=never", command)
                self.assertEqual(command[-6:], ["ionice", "-c", "2", "-n", "7", "pg_verifybackup"])

    def test_offline_archive_uses_content_address_never_a_tag(self):
        info, _, root, child = self.fixture()
        root.update(Id=self.index, RepoDigests=[])
        with tempfile.TemporaryDirectory() as tmp:
            engine = native.NativeBackups(Mock(), tmp)
            with patch.object(engine, "call", side_effect=[
                RuntimeError("official reference not retained by archive"), json.dumps(root), json.dumps(child)
            ]) as call:
                self.assertEqual(engine.cached_image(info, recovery=True), self.index)
                self.assertEqual(call.call_args_list[1].args[0][3], self.index)
                self.assertEqual(call.call_args_list[2].args[0][5], self.index)
            root["Id"] = self.child
            with patch.object(engine, "call", side_effect=[
                RuntimeError("official reference unavailable"), json.dumps(root)
            ]), self.assertRaisesRegex(ValueError, "official OCI index"):
                engine.cached_image(info, recovery=True)

    def test_source_image_survives_eviction_without_repeated_exports(self):
        info, official, root, child = self.fixture()
        digest = self.index.removeprefix("sha256:")
        with tempfile.TemporaryDirectory() as tmp:
            engine = native.NativeBackups(Mock(), tmp)
            archive = Path(tmp) / "source-images" / (digest + ".tar")
            archived_tag = native.OFFICIAL + ":trn-backup-" + digest
            cached = True
            commands = []

            def docker(args):
                nonlocal cached
                commands.append(args[2])
                if args[2] == "inspect":
                    if not cached:
                        raise RuntimeError("No such image")
                    return json.dumps(child if "--platform" in args else root)
                if args[2] == "tag":
                    self.assertEqual(args[3:], [official, archived_tag])
                elif args[2] == "save":
                    self.assertEqual(args[-1], archived_tag)
                    Path(args[4]).write_bytes(b"archive")
                elif args[2] == "load":
                    self.assertEqual(args[3:], ["--input", str(archive)])
                    cached = True
                else:
                    self.fail(str(args))

            with patch.object(engine, "call", side_effect=docker):
                engine.ensure_source_image(info)
                self.assertEqual(archive.read_bytes(), b"archive")
                engine.ensure_source_image(info)
                cached = False
                engine.ensure_source_image(info)
            self.assertEqual(commands, ["inspect", "inspect", "tag", "save", "inspect", "inspect",
                                        "inspect", "load", "inspect", "inspect"])

    def test_failed_source_export_leaves_no_partial_archive(self):
        info, _, root, child = self.fixture()
        with tempfile.TemporaryDirectory() as tmp:
            engine = native.NativeBackups(Mock(), tmp)

            def interrupted(args):
                if args[2] == "inspect":
                    return json.dumps(child if "--platform" in args else root)
                if args[2] == "save":
                    Path(args[4]).write_bytes(b"incomplete")
                    raise RuntimeError("export interrupted")

            with patch.object(engine, "call", side_effect=interrupted), self.assertRaisesRegex(RuntimeError, "export interrupted"):
                engine.ensure_source_image(info)
            self.assertEqual(list((Path(tmp) / "source-images").iterdir()), [])

    def test_reloaded_source_image_must_match_the_running_manifest(self):
        info, _, root, child = self.fixture()
        child["Descriptor"]["digest"] = self.index
        with tempfile.TemporaryDirectory() as tmp:
            engine = native.NativeBackups(Mock(), tmp)
            directory = Path(tmp) / "source-images"
            directory.mkdir()
            (directory / (self.index.removeprefix("sha256:") + ".tar")).touch()
            with patch.object(engine, "call", side_effect=[
                RuntimeError("No such image"), b"", json.dumps(root), json.dumps(child)
            ]), self.assertRaisesRegex(ValueError, "official platform manifest"):
                engine.ensure_source_image(info)

    def test_rejects_untrusted_references_and_unknown_legacy_indexes_without_docker(self):
        info, _, _, _ = self.fixture()
        for invalid in (dict(info, image="postgres:18.7-alpine"),
                        dict(info, image="mirror.example/postgres@" + self.index),
                        dict(info, image="postgres@sha256:" + "1" * 64),
                        dict(info, image_manifest="sha256:" + "1" * 64),
                        dict(info, platform="linux/arm64")):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                native.image_identity(invalid)

    def test_rejects_wrong_repository_index_and_child(self):
        for fault in ("repository", "index", "child", "architecture", "annotation", "unavailable"):
            info, _, root, child = self.fixture()
            if fault == "repository":
                root["RepoDigests"].pop()
            if fault == "index":
                root["Descriptor"]["digest"] = self.child
            if fault == "child":
                child["Descriptor"]["digest"] = self.index
            if fault == "architecture":
                child["Architecture"] = "arm64"
            if fault == "annotation":
                child["Descriptor"]["annotations"].clear()
            with self.subTest(fault=fault), tempfile.TemporaryDirectory() as tmp:
                engine = native.NativeBackups(Mock(), tmp)
                with patch.object(engine, "call", side_effect=[
                    json.dumps(root), RuntimeError("missing platform") if fault == "unavailable" else json.dumps(child)
                ]), self.assertRaises((ValueError, RuntimeError)):
                    engine.cached_image(info)


class NativeRetentionTests(unittest.TestCase):
    def test_expiration_keeps_every_incremental_dependency_in_recent_full_chains(self):
        catalog = [entry(1), entry(2, 1), entry(3, 2), entry(4), entry(5, 4), entry(6), entry(7, 6)]
        self.assertEqual(native.retention(catalog, 2), [f'{n:064x}' for n in (1, 2, 3)])

    def test_latest_recovery_point_preserves_its_base_even_after_another_full(self):
        catalog = [entry(1), entry(2), entry(3, 1)]
        self.assertEqual(native.retention(catalog, 1), [])

    def test_missing_parent_fails_closed(self):
        with self.assertRaisesRegex(ValueError, 'missing'):
            native.retention([entry(2, 1)])

    def test_cycle_fails_closed(self):
        with self.assertRaisesRegex(ValueError, 'cycle'):
            native.retention([entry(1, 2), entry(2, 1)])

    def test_unknown_or_ambiguous_catalog_tags_cannot_expire_data(self):
        for tags in ([], ['trn-kind:full', 'trn-kind:incremental', 'trn-parent:none']):
            with self.assertRaises(ValueError):
                native.retention([dict(id='a' * 64, time='2026-01-01', tags=tags)])


class RecoveryStartupTests(unittest.TestCase):
    def test_startup_reports_an_oom_exit_without_waiting_for_the_deadline(self):
        with tempfile.TemporaryDirectory() as temp:
            engine = native.NativeBackups(Mock(), Path(temp))
            engine.api.command_timeout.return_value = 60
            exited = Mock(returncode=0, stdout="false 137 true unhealthy")
            with patch.object(native.subprocess, "run", return_value=exited), patch.object(native.time, "sleep") as sleep:
                with self.assertRaisesRegex(RuntimeError, "exit 137, OOM true"):
                    engine.wait_for_recovery("test-recovery")
            sleep.assert_not_called()

    def test_transient_inspection_failures_and_long_wal_replay_can_reach_readiness(self):
        with tempfile.TemporaryDirectory() as temp:
            engine = native.NativeBackups(Mock(), Path(temp))
            engine.api.command_timeout.return_value = 60
            observations = [
                native.subprocess.TimeoutExpired("docker inspect", 15),
                Mock(returncode=1, stderr="Cannot connect to the Docker daemon: dial unix /run/docker.sock: no such file or directory"),
                Mock(returncode=0, stdout="true 0 false unhealthy"),
                Mock(returncode=0, stdout="true 0 false healthy")
            ]
            with patch.object(native.subprocess, "run", side_effect=observations) as inspect, patch.object(native.time, "sleep"):
                engine.wait_for_recovery("test-recovery")
            self.assertEqual(inspect.call_count, len(observations))

    def test_unreachable_daemon_cannot_extend_the_restore_deadline(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        engine = native.NativeBackups(Mock(), Path(temp.name))
        engine.api.command_timeout.return_value = 10
        with patch.object(native.time, "monotonic", side_effect=[0, 0, 10, 10]), patch.object(native.time, "sleep"), \
             patch.object(native.subprocess, "run", side_effect=native.subprocess.TimeoutExpired("docker inspect", 10)) as inspect:
            with self.assertRaisesRegex(RuntimeError, "exceeded"):
                engine.wait_for_recovery("recovery")
        self.assertEqual(inspect.call_args.kwargs["timeout"], 10)

    def test_missing_container_fails_before_the_deadline(self):
        with tempfile.TemporaryDirectory() as temp:
            engine = native.NativeBackups(Mock(), Path(temp))
            engine.api.command_timeout.return_value = 60
            with patch.object(native.subprocess, "run", return_value=Mock(returncode=1, stderr="No such object: recovery")):
                with self.assertRaisesRegex(RuntimeError, "disappeared"):
                    engine.wait_for_recovery("recovery")


class RecoveryDirectoryTests(unittest.TestCase):
    def test_full_snapshot_needs_no_combined_copy(self):
        with tempfile.TemporaryDirectory() as temp:
            workspace = Path(temp)
            engine = native.NativeBackups(Mock(), workspace)
            with patch.object(engine, "call") as run:
                data = engine.recovery_directory("image", workspace, [workspace / "input-0"])
            self.assertEqual(data, workspace / "input-0")
            run.assert_not_called()

    def test_incrementals_can_recover_on_filesystems_without_hard_links(self):
        with tempfile.TemporaryDirectory() as temp:
            workspace = Path(temp)
            inputs = [workspace / "input-0", workspace / "input-1"]
            engine = native.NativeBackups(Mock(), workspace)
            with patch.object(os, "link", side_effect=OSError(errno.EOPNOTSUPP, "unsupported")), patch.object(engine, "call") as run:
                output = engine.recovery_directory("image", workspace, inputs)
            self.assertEqual(output, workspace / "combined")
            self.assertEqual(run.call_args.args[0][-6:], ["pg_combinebackup", "--copy", "--output",
                                                          str(output), *map(str, inputs)])


class NativeExtractionTests(unittest.TestCase):
    def test_archive_traversal_and_links_are_rejected_before_any_extraction(self):
        for name, kind in (('../escape', tarfile.REGTYPE), ('/escape', tarfile.REGTYPE),
                           ('link', tarfile.SYMTYPE), ('link', tarfile.LNKTYPE), ('device', tarfile.CHRTYPE)):
            with self.subTest(name=name, kind=kind), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                archive = root / 'data.tar'
                with tarfile.open(archive, 'w') as output:
                    good = tarfile.TarInfo('good')
                    good.size = 1
                    output.addfile(good, io.BytesIO(b'x'))
                    bad = tarfile.TarInfo(name)
                    bad.type = kind
                    bad.linkname = '../escape'
                    output.addfile(bad)
                target = root / 'output'
                target.mkdir()
                with self.assertRaises(ValueError):
                    native.safe_extract(archive, target)
                self.assertEqual(list(target.iterdir()), [])

    def test_regular_recovery_files_are_private(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            archive = root / 'data.tar.gz'
            with tarfile.open(archive, 'w:gz') as output:
                member = tarfile.TarInfo('PG_VERSION')
                member.size = 2
                member.mode = 0o4777
                output.addfile(member, io.BytesIO(b'18'))
            target = root / 'output'
            target.mkdir()
            native.safe_extract(archive, target)
            self.assertEqual((target / 'PG_VERSION').read_bytes(), b'18')
            self.assertEqual((target / 'PG_VERSION').stat().st_mode & 0o7777, 0o600)

    def test_public_secrets_fail_before_contacting_postgres(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            secret = root / 'application.env'
            secret.write_text('fixture')
            secret.chmod(0o644)
            engine = native.NativeBackups(None, root)
            with patch.dict(os.environ, {'TRN_BACKUP_APP_ENV_FILE': str(secret)}), patch.object(engine, 'source') as source:
                with self.assertRaisesRegex(ValueError, 'private file'):
                    engine.backup(full=True)
                source.assert_not_called()


class NativeBackupGuardTests(unittest.TestCase):
    def test_full_backup_preserves_longer_or_unlimited_summary_retention(self):
        for minutes, changed in [(0, False), (1440, True), (20160, False), (40320, False)]:
            with self.subTest(minutes=minutes), tempfile.TemporaryDirectory() as tmp:
                engine = native.NativeBackups(Mock(), Path(tmp))
                with patch.object(engine, "sql", side_effect=[str(minutes)] + [""] * (1 + changed) + ["on"]) as sql:
                    engine.prepare_source()
                    commands = [c.args[0] for c in sql.call_args_list]
                    self.assertEqual("ALTER SYSTEM SET wal_summary_keep_time = '14d';" in commands, changed)

    def test_walsender_exit_between_discovery_and_ionice_is_safe(self):
        with tempfile.TemporaryDirectory() as temporary:
            engine = native.NativeBackups(Mock(), Path(temporary))
            application = 'trn-native-backup-001122aabbcc'
            seen = set()
            with patch.object(engine, 'sql', side_effect=['123', '']), \
                 patch.object(engine, 'call', side_effect=RuntimeError('ionice failed')) as ionice:
                engine.lower_backup_priority(application, seen)
                ionice.assert_called_once()
                self.assertEqual(seen, set())

    def test_ionice_failure_for_active_walsender_still_fails_backup(self):
        with tempfile.TemporaryDirectory() as temporary:
            engine = native.NativeBackups(Mock(), Path(temporary))
            application = 'trn-native-backup-001122aabbcc'
            with patch.object(engine, 'sql', return_value='123'), \
                 patch.object(engine, 'call', side_effect=RuntimeError('ionice failed')):
                with self.assertRaisesRegex(RuntimeError, 'ionice failed'):
                    engine.lower_backup_priority(application, set())

    def test_successful_walsender_priority_change_is_not_repeated(self):
        with tempfile.TemporaryDirectory() as temporary:
            engine = native.NativeBackups(Mock(), Path(temporary))
            application = 'trn-native-backup-001122aabbcc'
            seen = set()
            with patch.object(engine, 'sql', return_value='123'), patch.object(engine, 'call') as ionice:
                engine.lower_backup_priority(application, seen)
                engine.lower_backup_priority(application, seen)
                ionice.assert_called_once_with(['docker', 'exec', '--user', 'postgres', engine.container,
                                                'ionice', '-c', '2', '-n', '7', '-p', '123'])
                self.assertEqual(seen, {123})

    def test_daily_without_a_verified_parent_never_starts_a_full_scan(self):
        with tempfile.TemporaryDirectory() as temporary:
            engine = native.NativeBackups(Mock(), Path(temporary))
            with patch.dict(os.environ, {'TRN_BACKUP_APP_ENV_FILE': ''}), \
                 patch.object(engine, 'source', return_value={'system': 'fixture'}), \
                 patch.object(engine, 'catalog', return_value=[]), \
                 patch.object(native.subprocess, 'Popen') as process:
                with self.assertRaisesRegex(ValueError, 'refusing an unexpected full'):
                    engine.backup()
                process.assert_not_called()
                engine.api.metric.assert_not_called()

    def test_pending_snapshots_are_never_incremental_parents(self):
        api = Mock()
        verified = entry(1)
        pending = entry(2, 1)
        pending['tags'].remove('trn-verified')
        pending['tags'].append('trn-pending')
        api.run.return_value = json.dumps([verified, pending]).encode()
        with tempfile.TemporaryDirectory() as temporary:
            engine = native.NativeBackups(api, Path(temporary))
            self.assertEqual(engine.catalog('fixture'), [verified])


if __name__ == '__main__':
    unittest.main()
