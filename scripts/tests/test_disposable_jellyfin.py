"""Tests for disposable Jellyfin lifecycle and timing commands."""
import argparse
import contextlib
import importlib.util
import io
import json
import pathlib
import socket
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('disposable', pathlib.Path(__file__).parents[1] / 'disposable-jellyfin.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class LibraryTimingTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = pathlib.Path(temp.name).resolve()
        self.dll = self.root / 'Jellyfin.Plugin.MetaTagger/bin/Release/net10.0/Jellyfin.Plugin.MetaTagger.dll'
        self.dll.parent.mkdir(parents=True)
        self.dll.write_bytes(b'build')
        self.movies = 2
        self.scanned = 2
        self.writes = 2
        self.enterContext(patch('subprocess.run', self.docker))
        self.enterContext(patch('urllib.request.urlopen', self.jellyfin))

    def command(self, *args, port=None):
        if port is None:
            with socket.socket() as probe:
                probe.bind(('127.0.0.1', 0))
                port = probe.getsockname()[1]
        self.port = str(port)
        argv = ['disposable', 'time-library', '--port', self.port, *args]
        output = io.StringIO()
        self.stderr = io.StringIO()
        with patch.object(module, 'ROOT', self.root), patch('sys.argv', argv), \
                contextlib.redirect_stdout(output), contextlib.redirect_stderr(self.stderr):
            try:
                module.main()
            except SystemExit as error:
                return error.code, output.getvalue()
        return 0, output.getvalue()

    def docker(self, command, **kwargs):
        if '/usr/lib/jellyfin-ffmpeg/ffmpeg' in command:
            media = pathlib.Path(command[command.index('-v') + 1].removesuffix(':/media'))
            (media / 'generated-sample.mp4').write_bytes(b'generated movie')
        if 'inspect' in command:
            directory, = (self.root / '.jellyfin-test').iterdir()
            meta = json.loads((directory / 'disposable.json').read_text())
            inspection = {'Config': {'Labels': {module.LABEL: meta['id']}},
                          'HostConfig': {'PortBindings': {'8096/tcp': [{'HostIp': '127.0.0.1', 'HostPort': self.port}]}},
                          'Mounts': [{'Source': str(directory / 'config'), 'Destination': '/config'}]}
            return SimpleNamespace(stdout=json.dumps([inspection]))
        return SimpleNamespace(stdout='container-id')

    def jellyfin(self, request, **kwargs):
        path = request.selector.split('?')[0]
        data = None
        if path == '/System/Info/Public':
            data = {'Version': '12.0.0'}
        elif path == '/Users/AuthenticateByName':
            data = {'AccessToken': 'local', 'User': {'Id': 'admin'}}
        elif path.endswith('/Configuration'):
            data = {}
        elif path == '/ScheduledTasks':
            data = [{'Key': key, 'Id': key} for key in
                    ('RefreshLibrary', 'MetaTaggerPreviewTags', 'MetaTaggerApplyTags')]
        elif path.startswith('/ScheduledTasks/Running/'):
            self.running = path.split('/')[-1]
        elif path.startswith('/ScheduledTasks/'):
            data = {'State': 'Idle', 'LastExecutionResult': {'Status': 'Completed'}}
        elif path == '/Items':
            data = {'TotalRecordCount': self.movies}
        elif path == '/MetaTagger/Preview':
            preview = self.running == 'MetaTaggerPreviewTags'
            data = {'Summary': {'PreviewOnly': preview, 'Outcome': 'Completed', 'Invocation': self.running,
                                'ItemsScanned': self.scanned,
                                'ElapsedMilliseconds': 12.5 if preview else 91.25,
                                'EstimatedWrites': 2, 'WritesApplied': 0 if preview else self.writes}}
        return io.BytesIO(json.dumps(data).encode())

    def test_reports_the_count_and_elapsed_time_of_each_run(self):
        status, output = self.command('--size=2')
        self.assertEqual(0, status)
        self.assertEqual(['Synthetic library: 2 movies', 'Preview: 2 items scanned in 12.5 ms',
                          'Apply: 2 items scanned in 91.25 ms'], output.splitlines()[-3:])

    def test_incomplete_import_stops_before_preview(self):
        self.movies = 1
        with self.assertRaises(RuntimeError):
            self.command('--size', '2')
        self.assertEqual('RefreshLibrary', self.running)

    def test_incomplete_preview_stops_before_apply(self):
        self.scanned = 1
        with self.assertRaises(RuntimeError):
            self.command('--size', '2')
        self.assertEqual('MetaTaggerPreviewTags', self.running)

    def test_partial_apply_cannot_pass_as_a_full_timing_run(self):
        self.writes = 1
        with self.assertRaises(RuntimeError):
            self.command('--size', '2')
        self.assertEqual('MetaTaggerApplyTags', self.running)

    def test_nonpositive_size_exits_before_creating_state(self):
        self.assertEqual((2, ''), self.command('--size=0'))
        self.assertIn('--size', self.stderr.getvalue())
        self.assertEqual((2, ''), self.command('--size', '-1'))
        self.assertFalse((self.root / '.jellyfin-test').exists())

    def test_missing_release_dll_exits_before_creating_state_or_running_docker(self):
        self.dll.unlink()
        with patch('subprocess.run', side_effect=AssertionError('Docker ran without a Release DLL')):
            self.assertEqual((1, ''), self.command('--size=2'))
        self.assertIn('Release DLL', self.stderr.getvalue())
        self.assertIn('./scripts/build.sh', self.stderr.getvalue())
        self.assertFalse((self.root / '.jellyfin-test').exists())

    def test_time_library_rejects_busy_port_before_creating_state_or_running_docker(self):
        with socket.create_server(('127.0.0.1', 0)) as listener, \
                patch('subprocess.run', side_effect=AssertionError('Docker ran with a busy port')):
            port = listener.getsockname()[1]
            self.assertEqual((1, ''), self.command('--size=2', port=port))
        self.assertIn(str(port), self.stderr.getvalue())
        self.assertIn('--port', self.stderr.getvalue())
        self.assertFalse((self.root / '.jellyfin-test').exists())

    def test_time_library_can_reuse_a_port_in_time_wait(self):
        with socket.create_server(('127.0.0.1', 0)) as listener:
            address = listener.getsockname()
            with socket.create_connection(address) as client:
                connection, _ = listener.accept()
                connection.close()
                client.recv(1)  # Wait for the server to close first so its port enters TIME_WAIT.

        status, output = self.command('--size=2', port=address[1])
        self.assertEqual(0, status, self.stderr.getvalue())
        self.assertIn('Synthetic library: 2 movies', output)

    def test_create_generated_rejects_busy_port_before_creating_state_or_running_docker(self):
        stderr = io.StringIO()
        with socket.create_server(('127.0.0.1', 0)) as listener, \
                patch('subprocess.run', side_effect=AssertionError('Docker ran with a busy port')), \
                patch.object(module, 'ROOT', self.root), contextlib.redirect_stderr(stderr):
            port = listener.getsockname()[1]
            with self.assertRaises(SystemExit) as error:
                module.create_generated(argparse.Namespace(port=port))
        self.assertEqual(1, error.exception.code)
        self.assertIn(str(port), stderr.getvalue())
        self.assertIn('--port', stderr.getvalue())
        self.assertFalse((self.root / '.jellyfin-test').exists())

    def test_requested_movies_have_local_media_and_tag_sources(self):
        self.command('--size', '2')
        movies = sorted(self.root.glob('.jellyfin-test/*/media/**/*.nfo'))
        self.assertEqual(2, len(movies))
        first = ET.parse(movies[0])
        self.assertEqual('Adventure', first.findtext('genre'))
        self.assertEqual('PG', first.findtext('mpaa'))
        self.assertEqual('2024', first.findtext('year'))
        self.assertEqual('Workshop Pictures', first.findtext('studio'))
        self.assertNotEqual(first.findtext('title'), ET.parse(movies[1]).findtext('title'))
        clips = sorted(movies[0].parent.glob('*.mp4'))
        self.assertEqual([movies[0].stem, movies[1].stem], [clip.stem for clip in clips])
        self.assertEqual(b'generated movie', clips[0].read_bytes())
        self.assertTrue(clips[0].samefile(clips[1]))


class ReusableServerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = pathlib.Path(self.temp.name).resolve()
        self.directory = self.root / '.jellyfin-test' / 'generated'
        self.directory.mkdir(parents=True)
        self.meta = {'purpose': module.LABEL, 'id': 'fixture',
                     'container': 'jellyfin-plugin-meta-tagger', 'url': 'http://127.0.0.1:8097',
                     'serverVersion': '12.0.0'}
        (self.directory / 'disposable.json').write_text(json.dumps(self.meta))
        self.inspected = {'Config': {'Labels': {module.LABEL: 'fixture'}},
                          'HostConfig': {'PortBindings': {'8096/tcp': [{'HostIp': '127.0.0.1', 'HostPort': '8097'}]}},
                          'Mounts': [{'Source': str(self.directory / 'config'), 'Destination': '/config'}]}
        self.calls = []

    def docker(self, *args):
        self.calls.append(args)
        if args[0] == 'ps':
            return 'jellyfin-plugin-meta-tagger\n'
        if args[0] == 'inspect':
            return json.dumps([self.inspected])
        if args[0] in {'start', 'update'}:
            return ''
        self.fail('Unexpected Docker mutation: ' + repr(args))

    def create(self, port=8097):
        with patch.object(module, 'ROOT', self.root), patch.object(module, 'docker', self.docker), \
                patch.object(module.Server, 'wait_ready', return_value={'Version': '12.0.0'}), \
                contextlib.redirect_stdout(io.StringIO()):
            return module.create(argparse.Namespace(port=port, server_version='12.0.0'))

    def test_repeated_create_starts_same_server_without_creating_another(self):
        self.assertEqual(self.directory, self.create())
        self.assertEqual(self.directory, self.create())
        self.assertIn(('start', 'jellyfin-plugin-meta-tagger'), self.calls)
        self.assertEqual([self.directory], list((self.root / '.jellyfin-test').iterdir()))

    def test_reuse_rejects_a_different_port_without_modifying_server(self):
        with self.assertRaisesRegex(RuntimeError, '8097'):
            self.create(port=18107)
        self.assertTrue(all(call[0] in {'ps', 'inspect'} for call in self.calls))

    def test_name_collision_with_unlabelled_server_is_never_started(self):
        self.inspected['Config']['Labels'] = {}
        with self.assertRaisesRegex(RuntimeError, 'label'):
            self.create()
        self.assertTrue(all(call[0] in {'ps', 'inspect'} for call in self.calls))


class InstallationFixtureResetTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = pathlib.Path(self.temp.name)
        self.config = self.directory / 'config'
        self.config.mkdir()
        self.server = SimpleNamespace(directory=self.directory,
            meta={'container': 'disposable-fixture', 'image': 'jellyfin/jellyfin:12.0'},
            wait_ready=Mock(), login=Mock())
        self.calls = []

    def docker(self, *args):
        self.calls.append(args)
        if args[0] == 'run':
            self.assertIn('--rm', args)
            self.assertEqual('none', args[args.index('--network') + 1])
            self.assertEqual('0:0', args[args.index('--user') + 1])
            self.assertEqual(f'type=bind,source={self.config},target=/config',
                             args[args.index('--mount') + 1])
            self.assertEqual('/config', args[args.index('--workdir') + 1])
            # Simulate container root access, then execute the actual cleanup shell.
            for path in self.config.rglob('*'):
                if path.is_dir():
                    path.chmod(0o755)
            command = args[args.index('jellyfin/jellyfin:12.0') + 1:]
            subprocess.run(['/bin/sh', *command], cwd=self.config, check=True)
        else:
            self.assertIn(args[0], {'stop', 'start'})

    def test_reset_removes_protected_plugin_evidence_and_preserves_other_files(self):
        task_id = str(module.uuid.UUID(bytes_le=module.hashlib.md5(
            'Jellyfin.Plugin.MetaTagger.ScheduledTagTask'.encode('utf-16le')).digest()))
        removed = ['plugins/configurations/Jellyfin.Plugin.MetaTagger.xml',
                   'plugins/configurations/Jellyfin.Plugin.MetaTagger.xml.backup',
                   f'config/ScheduledTasks/{task_id}.js', f'data/ScheduledTasks/{task_id}.js',
                   'plugins/Jellyfin.Plugin.MetaTagger/meta-tagger-state.json',
                   'plugins/Jellyfin.Plugin.MetaTagger_0.1.0/runs/record.json',
                   'plugins/Meta Tagger_0.1.0/Jellyfin.Plugin.MetaTagger.dll']
        retained = ['plugins/configurations/OtherPlugin.xml',
                    'config/ScheduledTasks/other.js', 'data/ScheduledTasks/other.js',
                    'plugins/OtherPlugin/data.json', 'data/library.db']
        for name in removed + retained:
            path = self.config / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(name)
        directories = [path for path in self.config.rglob('*') if path.is_dir()]
        def restore_permissions():
            for path in directories:
                if path.exists():
                    path.chmod(0o755)
        self.addCleanup(restore_permissions)
        for path in directories:
            path.chmod(0o555)
        with self.assertRaises(PermissionError):
            (self.config / removed[0]).unlink()

        with patch.object(module, 'docker', self.docker):
            module.reset_plugin_installation_fixture(self.server)
            module.reset_plugin_installation_fixture(self.server)

        self.assertTrue(all(not (self.config / name).exists() for name in removed))
        for name in retained:
            self.assertEqual(name, (self.config / name).read_text())
        self.assertEqual(['stop', 'run', 'start'] * 2, [call[0] for call in self.calls])
        self.assertEqual(2, self.server.wait_ready.call_count)
        self.assertEqual(2, self.server.login.call_count)

    def test_reset_restarts_server_when_cleanup_container_fails(self):
        def fail_cleanup(*args):
            self.calls.append(args)
            if args[0] == 'run':
                raise subprocess.CalledProcessError(1, 'docker run')
        with patch.object(module, 'docker', fail_cleanup):
            with self.assertRaises(subprocess.CalledProcessError):
                module.reset_plugin_installation_fixture(self.server)
        self.assertEqual(['stop', 'run', 'start'], [call[0] for call in self.calls])
        self.server.wait_ready.assert_called_once()
        self.server.login.assert_called_once()


if __name__ == '__main__':
    unittest.main()
