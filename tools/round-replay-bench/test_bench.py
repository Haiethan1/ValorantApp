import contextlib
import importlib.util
import io
import json
import os
import pathlib
import signal
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

HERE = pathlib.Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('bench', HERE / 'bench.py')
bench = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bench)

FAKE = r'''import json, os, pathlib, sys, time
root = pathlib.Path(%r)
a = sys.argv[1:]
if a[0] == 'convert':
    manifest = json.loads((root/'contracts/round-replay/v1/manifest.json').read_text())
    for case in manifest['convertCases']:
        i = case['input']
        if pathlib.Path(a[1]) == root/i['path'] and a[2:] == [str(i['matchIndex']), str(i['round'])]:
            if 'error' in case:
                print(json.dumps({'error':case['error']}, separators=(',',':')), end=''); sys.exit(1)
            obj = json.loads((root/case['expected']).read_text(encoding='utf-8-sig'))
            print(json.dumps(obj, ensure_ascii=True, sort_keys=True, separators=(',',':')), end=''); sys.exit(0)
    sys.exit(3)
if os.environ.get('BENCH_TEST_LOG'):
    with open(os.environ['BENCH_TEST_LOG'], 'a') as f: f.write(pathlib.Path(sys.argv[0]).stem + '\n')
# misbehave only on the dataset, so the scored runs (not the cold launch) are what must catch it
scored = pathlib.Path(a[2]).parent.name != 'cold'
if %r == 'timeout' and scored: time.sleep(30)
paths = pathlib.Path(a[2]).read_text().splitlines()
for n in range(int(a[1])):
    if n == int(a[1])-1:
        for path in paths:
            for match in json.loads(pathlib.Path(path).read_text())['data']:
                for r in match['rounds']:
                    print(%r if scored else 'same')
    print('pass_ns 1000', file=sys.stderr)
if %r == 'fail' and scored: sys.exit(5)
'''

class BenchTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.dir = pathlib.Path(self.temp.name)
        self.out = self.dir/'out'

    def tearDown(self):
        self.temp.cleanup()

    def run_bench(self, variant='ok', timeout='10', repetitions='1', env=None):
        impl = []
        for name in ('blood','dotnet','aot'):
            mode = variant if name == 'blood' else 'ok'
            script = self.dir/(name+'.py')
            script.write_text(FAKE % (str(bench.ROOT), mode, 'different' if mode == 'mismatch' else 'same', mode))
            impl += ['--impl', name+'='+sys.executable+' '+str(script)]
        args = [sys.executable, '-I', str(HERE/'bench.py'), '--skip-build', '--sizes', '1', '--repetitions', repetitions, '--warmups', '0', '--passes', '1', '--timeout', timeout, '--out', str(self.out)] + impl
        return subprocess.run(args, capture_output=True, text=True, env=env)

    def test_success_and_failures_preserve_latest(self):
        p = self.run_bench()
        self.assertEqual(0, p.returncode, p.stderr)
        latest = (self.out/'latest.json').read_bytes()
        self.assertIsNotNone(json.loads(latest)['ratios'])
        self.assertFalse(list(self.out.glob('tmp-*')))
        for mode, timeout in [('mismatch','10'), ('fail','10'), ('timeout','5')]:
            p = self.run_bench(mode, timeout)
            self.assertNotEqual(0, p.returncode, mode)
            failed = json.loads((self.out/'latest-failed.json').read_text())
            self.assertEqual('failed', failed['status'])
            self.assertIsNone(failed['ratios'])
            self.assertIn('output mismatch' if mode == 'mismatch' else 'blood warm failed', failed['failures'][0])
            self.assertNotIn('ratios vs dotnet', p.stdout)
            self.assertEqual(latest, (self.out/'latest.json').read_bytes())
            self.assertFalse(list(self.out.glob('tmp-*')))

    def test_generator_determinism_and_golden(self):
        first = self.dir/'first'; first.mkdir()
        second = self.dir/'second'; second.mkdir()
        _, a = bench.dataset(first, 2, 'fixed')
        _, b = bench.dataset(second, 2, 'fixed')
        self.assertEqual(a, b)
        self.assertEqual('c979bed6e656d8e3bcbfbf65739cd4bba4d158f440ddbe6ad5e3f4dc5ebc693b', a['sha256'])

    def test_rotation(self):
        log = self.dir/'order'
        env = dict(os.environ, BENCH_TEST_LOG=str(log))
        p = self.run_bench(repetitions='3', env=env)
        self.assertEqual(0, p.returncode, p.stderr)
        calls = log.read_text().splitlines()
        self.assertEqual(['dotnet', 'blood', 'dotnet', 'aot'], calls[:4])
        groups = [calls[i] for i in range(4, len(calls), 3)]
        self.assertEqual(['blood','dotnet','aot','dotnet','aot','blood','aot','blood','dotnet'], groups)

    def test_interrupt_cleans_tmp(self):
        impl = []
        log = self.dir/'order'
        for name in ('blood', 'dotnet', 'aot'):
            mode = 'timeout' if name == 'blood' else 'ok'
            script = self.dir/(name+'.py')
            script.write_text(FAKE % (str(bench.ROOT), mode, 'same', mode))
            impl += ['--impl', name+'='+sys.executable+' '+str(script)]
        args = [sys.executable, '-I', str(HERE/'bench.py'), '--skip-build', '--sizes', '1', '--repetitions', '1', '--out', str(self.out)] + impl
        proc = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=dict(os.environ, BENCH_TEST_LOG=str(log)))
        deadline = time.monotonic()+15
        while time.monotonic() < deadline:
            if log.exists() and 'blood' in log.read_text().splitlines(): break
            if proc.poll() is not None: break
            time.sleep(.05)
        self.assertIsNone(proc.poll())
        proc.send_signal(signal.SIGTERM)
        proc.communicate(timeout=10)
        self.assertNotEqual(0, proc.returncode)
        self.assertEqual('failed', json.loads((self.out/'latest-failed.json').read_text())['status'])
        self.assertFalse(list(self.out.glob('tmp-*')))

    def test_stale_and_stress(self):
        self.out.mkdir()
        stale = self.out/'tmp-stale'; stale.mkdir()
        os.utime(stale, (time.time()-90000, time.time()-90000))
        self.assertEqual(0, self.run_bench().returncode)
        self.assertFalse(stale.exists())
        p = subprocess.run([sys.executable, '-I', str(HERE/'bench.py'), '--sizes', '100000'], capture_output=True)
        self.assertNotEqual(0, p.returncode)

    def test_stress_timeout_preflight_and_estimate(self):
        args = ['bench.py', '--skip-build', '--sizes', '100000,1000000', '--stress', '--out', str(self.out)]
        sample = dict(exit=0, output_bytes=100, elapsed_ns=10_000_000)
        stdout, stderr = io.StringIO(), io.StringIO()
        with mock.patch.object(bench, 'version', return_value=None), \
             mock.patch.object(bench, 'gate'), \
             mock.patch.object(bench, 'dataset', return_value=(self.dir/'list.txt', {})) as dataset, \
             mock.patch.object(bench, 'invoke', return_value=sample) as invoke, \
             mock.patch.object(bench.shutil, 'disk_usage') as disk_usage, \
             contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            disk_usage.return_value.free = 0
            with mock.patch.object(sys, 'argv', args + ['--estimate']):
                self.assertEqual(0, bench.main(), stderr.getvalue())
            disk_usage.assert_not_called()
            self.assertIn('longest process about 9000 s', stdout.getvalue())
            self.assertIn('--timeout 3600 s', stdout.getvalue())

            dataset.reset_mock()
            invoke.reset_mock()
            disk_usage.return_value.free = 10**12
            with mock.patch.object(sys, 'argv', args):
                self.assertEqual(1, bench.main())
            self.assertIn('increase --timeout', stderr.getvalue())
            dataset.assert_called_once_with(mock.ANY, 10, '475')
            invoke.assert_called_once()

if __name__ == '__main__': unittest.main()
