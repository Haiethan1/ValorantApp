#!/usr/bin/env python3
"""Deterministic, local round-replay comparison."""
import argparse
import collections
import datetime
import hashlib
import json
import math
import os
import pathlib
import platform
import random
import resource
import shlex
import shutil
import signal
import statistics
import subprocess
import sys
import tempfile
import threading
import time

ROOT = pathlib.Path(__file__).resolve().parents[2]
GENERATOR_VERSION = 1
CHILD = None


def compact(value):
    return json.dumps(value, sort_keys=True, separators=(',', ':'), ensure_ascii=True).encode()


def generate(seed, index, counts):
    rng = random.Random(f'{seed}:{index}')
    pick = lambda n: int(rng.random() * n)
    ids = ['synthetic-%d' % i for i in range(10)]
    players = [dict(puuid=p, team='Blue' if i < 5 else 'Red', character='Agent%d' % i) for i, p in enumerate(ids)]
    rounds = []
    nrounds = 13 + pick(12)
    counts['rounds_per_match'][str(nrounds)] += 1
    for _ in range(nrounds):
        stats = [dict(player_puuid=p, economy=dict(loadout_value=1000 + pick(4000), spent=pick(4000), remaining=pick(5000), weapon=dict(id='rifle', name='Rifle')), kill_events=[]) for p in ids]
        alive = list(range(10))
        nkills = 4 + pick(6)
        counts['kills_per_round'][str(nkills)] += 1
        for k in range(nkills):
            candidates = [x for x in alive if len(alive) == 2 or sum((y < 5) == (x < 5) for y in alive) > 1]
            victim = candidates[pick(len(candidates))]
            alive.remove(victim)
            opponents = [x for x in alive if (x < 5) != (victim < 5)]
            actor = opponents[pick(len(opponents))]
            assistants = [x for x in alive if x != actor and (x < 5) == (actor < 5)]
            snapshots = [dict(player_puuid=ids[x], location=dict(x=pick(10000), y=pick(10000)), view_radians=pick(6000)/1000) for x in alive + [victim]]
            stats[actor]['kill_events'].append(dict(kill_time_in_round=1000 + k*4000, killer_puuid=ids[actor], victim_puuid=ids[victim], assistants=[dict(assistant_puuid=ids[assistants[0]])] if assistants else [], damage_weapon_id='rifle', damage_weapon_name='Rifle', secondary_fire_mode=False, victim_death_location=dict(x=pick(10000), y=pick(10000)), player_locations_on_kill=snapshots))
        plant = rng.random() < .4
        defuse = plant and rng.random() < .5
        r = dict(winning_team='Blue', end_type='Eliminated', bomb_planted=plant, bomb_defused=defuse, player_stats=stats)
        if plant:
            r['plant_events'] = dict(plant_time_in_round=45000, plant_site='A', planted_by=dict(puuid=ids[0]), plant_location=dict(x=0,y=0))
        if defuse:
            r['defuse_events'] = dict(defuse_time_in_round=55000, defused_by=dict(puuid=ids[5]), defuse_location=dict(x=0,y=0))
        rounds.append(r)
        counts['rounds'] += 1
        counts['kills'] += nkills
        counts['plants'] += int(plant)
        counts['defuses'] += int(defuse)
    return dict(metadata=dict(map='Synthetic'), players=dict(all_players=players), rounds=rounds)


def dataset(directory, size, seed):
    counts = dict(matches=size, rounds=0, kills=0, plants=0, defuses=0, rounds_per_match=collections.Counter(), kills_per_round=collections.Counter())
    paths, hashes = [], []
    for start in range(0, size, 10):
        data = compact(dict(data=[generate(seed, i, counts) for i in range(start, min(start+10, size))]))
        p = directory / ('shard-%d.json' % start)
        p.write_bytes(data)
        paths.append(p)
        hashes.append(hashlib.sha256(data).hexdigest())
    counts['events'] = counts['kills'] + counts['plants'] + counts['defuses']
    counts.update(generator_version=GENERATOR_VERSION, seed=seed, sha256=hashlib.sha256(''.join(hashes).encode()).hexdigest())
    listing = directory / 'list.txt'
    listing.write_text(''.join(str(p.resolve()) + '\n' for p in paths))
    return listing, counts


def invoke(command, args, output, timeout, keep=False):
    global CHILD
    start = time.perf_counter_ns()
    with open(output, 'wb') as out, tempfile.TemporaryFile() as err:
        CHILD = subprocess.Popen(command + args, cwd=ROOT, stdout=out, stderr=err)
        timed_out = threading.Event()
        def expire():
            timed_out.set()
            try: CHILD.kill()
            except (ProcessLookupError, AttributeError): pass
        timer = threading.Timer(timeout, expire)
        timer.start()
        try:
            _, status, usage = os.wait4(CHILD.pid, 0)
            CHILD.returncode = os.waitstatus_to_exitcode(status)
        finally:
            timer.cancel()
            timer.join()
            if CHILD.returncode is None:
                CHILD.kill()
                os.wait4(CHILD.pid, 0)
                CHILD.returncode = -9
            code = CHILD.returncode
            CHILD = None
        elapsed = time.perf_counter_ns() - start
        err.seek(0)
        stderr = err.read().decode('utf-8', 'replace')
    digest = hashlib.sha256()
    size = lines = 0
    with output.open('rb') as stream:
        while True:
            chunk = stream.read(1024 * 1024)
            if not chunk: break
            digest.update(chunk)
            size += len(chunk)
            lines += chunk.count(b'\n')
    if not keep: output.unlink()
    return dict(exit=code, timed_out=timed_out.is_set(), elapsed_ns=elapsed, cpu_ns=int((usage.ru_utime + usage.ru_stime)*1e9), peak_rss_bytes=usage.ru_maxrss * (1 if sys.platform == 'darwin' else 1024), output_bytes=size, lines=lines, sha256=digest.hexdigest(), stderr=stderr)


def gate(commands, timeout, tmp):
    manifest = json.loads((ROOT / 'contracts/round-replay/v1/manifest.json').read_text())
    for name, cmd in commands.items():
        for case in manifest['convertCases']:
            i = case['input']
            output = tmp / 'gate.out'
            run = invoke(cmd, ['convert', str(ROOT / i['path']), str(i['matchIndex']), str(i['round'])], output, timeout, keep=True)
            expected = json.dumps(json.loads((ROOT / case['expected']).read_text(encoding='utf-8-sig')), ensure_ascii=False, sort_keys=True, separators=(',', ':')).encode() if 'expected' in case else compact(dict(error=case['error']))
            if output.read_bytes() != expected or (run['exit'] == 0) != ('expected' in case):
                raise ValueError('conformance failed: %s / %s' % (name, case['id']))


def version(cmd):
    try:
        return subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=20, text=True).stdout.strip()
    except (OSError, subprocess.TimeoutExpired):
        return None


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--sizes', default='100')
    parser.add_argument('--seed', default='475')
    parser.add_argument('--stress', action='store_true')
    parser.add_argument('--estimate', action='store_true')
    parser.add_argument('--skip-build', action='store_true')
    parser.add_argument('--impl', action='append', default=[])
    parser.add_argument('--repetitions', type=int, default=5)
    parser.add_argument('--warmups', type=int, default=6)  # .NET needs about 5 passes of 100 matches to finish tiering up
    parser.add_argument('--passes', type=int, default=3)
    parser.add_argument('--timeout', type=float, default=3600, help='seconds per process, including all passes in a warm process (default: 3600)')
    parser.add_argument('--out', type=pathlib.Path, default=ROOT/'tools/bin/round-replay-bench')
    a = parser.parse_args()
    sizes = [int(s) for s in a.sizes.split(',')]
    if any(s < 1 or s > 1000000 for s in sizes) or min(a.repetitions, a.passes, a.timeout) <= 0 or a.warmups < 0:
        parser.error('invalid size or timing parameter')
    if any(s >= 100000 for s in sizes) and not a.stress:
        parser.error('stress sizes require --stress')
    a.out.mkdir(parents=True, exist_ok=True)
    for p in a.out.glob('tmp-*'):
        if p.is_dir() and time.time() - p.stat().st_mtime > 86400:
            shutil.rmtree(p)
    result = dict(schema_version=1, status='failed', started=datetime.datetime.now(datetime.timezone.utc).isoformat(), failures=[], ratios=None, sizes={}, warmups=a.warmups, passes=a.passes, repetitions=a.repetitions, limits=dict(timeout=a.timeout, rlimits={k: resource.getrlimit(getattr(resource,k)) for k in ('RLIMIT_AS','RLIMIT_CPU','RLIMIT_NOFILE')}), os=platform.platform(), cpu=platform.processor(), cores=os.cpu_count(), memory=None, image_size=None, image_size_reason='No image is built', compiler_versions={k: version([k, '--version']) for k in ('blood','dotnet','clang')}, build_commands=[], environment={k: v for k,v in os.environ.items() if k.startswith(('DOTNET_', 'BLOOD_')) and '/' not in v and '\\' not in v})
    result['commit'] = version(['git','rev-parse','HEAD'])
    result['dirty'] = bool(version(['git','status','--porcelain']))
    tmp = pathlib.Path(tempfile.mkdtemp(prefix='tmp-', dir=a.out)).resolve()
    old_handler = signal.signal(signal.SIGTERM, lambda *_: (_ for _ in ()).throw(InterruptedError('SIGTERM')))
    try:
        build = a.out.resolve() / 'build'
        rid = ('osx' if sys.platform == 'darwin' else 'linux') + '-' + ('arm64' if platform.machine().lower() in ('arm64','aarch64') else 'x64')
        commands = {'blood':[str(build/'blood')], 'dotnet':[str(build/'jit'/'RoundReplayCli')], 'aot':[str(build/'aot'/'RoundReplayCli')]}
        for spec in a.impl:
            name, cmd = spec.split('=', 1)
            if name not in commands: raise ValueError('unknown implementation: ' + name)
            commands[name] = shlex.split(cmd)
        runtimes = version(['dotnet', '--list-runtimes']) or ''
        for line in runtimes.splitlines():
            if line.startswith('Microsoft.NETCore.App ') and '[' in line:
                os.environ['DOTNET_ROOT'] = str(pathlib.Path(line.rsplit('[', 1)[1].rstrip(']')).parent.parent)
                break
        else:
            dotnet_path = shutil.which('dotnet')
            if dotnet_path: os.environ['DOTNET_ROOT'] = str(pathlib.Path(os.path.realpath(dotnet_path)).parent)
        if not a.skip_build:
            if build.exists(): shutil.rmtree(build)
            build.mkdir(parents=True)
            builds = [(['blood','build','round_replay.main','--release','-o',str(build/'blood')], ROOT/'tools/round-replay-blood')]
            for name in ('dotnet','aot'):
                cmd = ['dotnet','publish','RoundReplayCli','-c','Release','-r',rid,'-o',str(build/('jit' if name == 'dotnet' else name))]  # `dotnet publish -o .../dotnet` fails with MSB1008
                cmd += ['-p:PublishAot=true'] if name == 'aot' else ['--self-contained','false']
                builds.append((cmd, ROOT))
            for cmd, cwd in builds:
                result['build_commands'].append(cmd)
                subprocess.run(cmd, cwd=cwd, check=True, timeout=a.timeout)
        if sys.platform == 'darwin':
            result['cpu'] = version(['sysctl', '-n', 'machdep.cpu.brand_string'])
            memory = version(['sysctl', '-n', 'hw.memsize'])
            result['memory'] = int(memory) if memory and memory.isdigit() else None
        elif sys.platform.startswith('linux'):
            try:
                for line in pathlib.Path('/proc/cpuinfo').read_text().splitlines():
                    if line.startswith('model name'):
                        result['cpu'] = line.split(':', 1)[1].strip()
                        break
                for line in pathlib.Path('/proc/meminfo').read_text().splitlines():
                    if line.startswith('MemTotal:'):
                        result['memory'] = int(line.split()[1]) * 1024
                        break
            except OSError: pass
        result['binary_sizes'] = {}
        for name, command in commands.items():
            path = pathlib.Path(command[0])
            if name == 'dotnet' and path.exists():
                result['binary_sizes'][name] = sum(p.stat().st_size for p in path.parent.rglob('*') if p.is_file() and p.suffix != '.pdb')
            else:
                result['binary_sizes'][name] = path.stat().st_size if path.is_file() else None
        gate(commands, a.timeout, tmp)
        sample = tmp/'sample'; sample.mkdir()
        listing, counts = dataset(sample, 10, a.seed)
        sampleout = tmp/'sample.out'
        run = invoke(commands['dotnet'], ['batch','1',str(listing)], sampleout, a.timeout)
        if run['exit'] != 0: raise ValueError('sample conversion failed')
        sample_bytes = sum(p.stat().st_size for p in sample.glob('shard-*'))
        for size in sizes:
            ib = sample_bytes*size//10
            ob = run['output_bytes']*size//10
            disk = ib+ob
            # reference time on the sample, scaled to every run of every implementation; process start makes it high
            seconds_per_pass = run['elapsed_ns']/1e9*size/10
            longest = seconds_per_pass * (a.warmups+a.passes)
            seconds = seconds_per_pass * len(commands)*a.repetitions*(a.warmups+a.passes+1)
            print('size %s: estimated input %s output %s peak disk %s bytes, timed runs about %d s (rough upper bound, excludes generation)' % (size,ib,ob,disk,seconds), flush=True)
            print('size %s: longest process about %d s (warm, all passes), --timeout %g s' % (size,math.ceil(longest),a.timeout), flush=True)
            if not a.estimate and longest > a.timeout:
                raise ValueError('size %s: estimated warm process needs %d s; increase --timeout above the estimate' % (size,math.ceil(longest)))
            if not a.estimate and size >= 100000 and shutil.disk_usage(a.out).free < disk*1.2: raise ValueError('insufficient free disk')
        if not a.estimate:
            cold_dir = tmp/'cold'; cold_dir.mkdir()
            cold_counts = dict(rounds=0,kills=0,plants=0,defuses=0,rounds_per_match=collections.Counter(),kills_per_round=collections.Counter())
            cold_match = generate(a.seed, 0, cold_counts); cold_match['rounds'] = cold_match['rounds'][:1]
            cold_file = cold_dir/'one.json'; cold_file.write_bytes(compact(dict(data=[cold_match])))
            cold_list = cold_dir/'list.txt'; cold_list.write_text(str(cold_file)+'\n')
            for name, cmd in commands.items():
                launch = invoke(cmd, ['batch','1',str(cold_list)], tmp/'launch.out', a.timeout)
                if launch['exit']: raise ValueError('cold launch failed: '+name)
            for size in sizes:
                directory = tmp/str(size); directory.mkdir()
                listing, counts = dataset(directory, size, a.seed)
                block = result['sizes'][str(size)] = dict(dataset=counts, implementations={n:{p:[] for p in ('cold','warm','end_to_end')} for n in commands})
                names = list(commands)
                hashes = {}
                for rep in range(a.repetitions):
                    for name in names[rep%len(names):]+names[:rep%len(names)]:
                        for phase in ('cold','warm','end_to_end'):
                            passes = a.warmups+a.passes if phase == 'warm' else 1
                            run = invoke(commands[name], ['batch',str(passes),str(cold_list if phase == 'cold' else listing)], tmp/'run.out', a.timeout)
                            pass_lines = [line for line in run.pop('stderr').splitlines() if line.startswith('pass_ns')]
                            timings = [int(line[8:]) for line in pass_lines if line.startswith('pass_ns ') and line[8:].isdigit()]
                            run['pass_ns'] = timings
                            expected_lines = 1 if phase == 'cold' else counts['rounds']
                            if run['exit'] or run['timed_out'] or len(timings) != passes or len(pass_lines) != passes or run['lines'] != expected_lines:
                                block['implementations'][name][phase].append(run)
                                raise ValueError('%s %s failed or emitted invalid output' % (name,phase))
                            if phase != 'cold':
                                if 'dataset' in hashes and hashes['dataset'] != run['sha256']:
                                    block['implementations'][name][phase].append(run)
                                    raise ValueError('output mismatch: %s %s' % (name, phase))
                                hashes['dataset'] = run['sha256']
                            else:
                                if 'cold' in hashes and hashes['cold'] != run['sha256']:
                                    block['implementations'][name][phase].append(run)
                                    raise ValueError('cold output mismatch: %s' % name)
                                hashes['cold'] = run['sha256']
                            run['pass_ns'] = timings
                            run['score_ns'] = statistics.median(timings[a.warmups:]) if phase == 'warm' else run['elapsed_ns']
                            if phase != 'cold':
                                run['matches_per_second'] = size*1e9/run['score_ns']
                                run['events_per_second'] = counts['events']*1e9/run['score_ns']
                            block['implementations'][name][phase].append(run)
                shutil.rmtree(directory)
                for phases in block['implementations'].values():
                    for phase, runs in phases.items():
                        values = [r['score_ns'] for r in runs]
                        summary = {}
                        for metric in ('elapsed_ns', 'cpu_ns', 'peak_rss_bytes', 'output_bytes', 'score_ns', 'matches_per_second', 'events_per_second'):
                            if metric not in runs[0]: continue
                            samples = [r[metric] for r in runs]
                            summary[metric] = dict(median=statistics.median(samples), min=min(samples), max=max(samples), stdev=statistics.stdev(samples) if len(samples)>1 else 0)
                        phases[phase] = dict(runs=runs, median=statistics.median(values), min=min(values), max=max(values), stdev=statistics.stdev(values) if len(values)>1 else 0, summary=summary)
            result['ratios'] = {size:{name:{phase: impl['dotnet'][phase]['median']/phases[phase]['median'] for phase in ('cold','warm','end_to_end')} for name,phases in impl.items()} for size,block in result['sizes'].items() for impl in [block['implementations']]}
        result['status'] = 'success'
    except (Exception, KeyboardInterrupt) as exc:
        result['failures'].append(str(exc))
        result['ratios'] = None
    finally:
        signal.signal(signal.SIGTERM, old_handler)
        shutil.rmtree(tmp, ignore_errors=True)
        result['finished'] = datetime.datetime.now(datetime.timezone.utc).isoformat()
        if not (a.estimate and result['status'] == 'success'):
            target = a.out / ('latest.json' if result['status'] == 'success' else 'latest-failed.json')
            temp = a.out / (target.name + '.tmp')
            temp.write_text(json.dumps(result, indent=2) + '\n')
            os.replace(temp, target)
    print('status:', result['status'])
    if result['ratios'] is not None:
        print('matches  implementation  cold  warm  end_to_end (ratios vs dotnet)')
        for size, implementations in result['ratios'].items():
            for name, ratios in implementations.items():
                print('%7s  %-14s  %.2f  %.2f  %.2f' % (size, name, ratios['cold'], ratios['warm'], ratios['end_to_end']))
    for failure in result['failures']: print('failure:', failure, file=sys.stderr)
    return 0 if result['status'] == 'success' else 1

if __name__ == '__main__':
    sys.exit(main())
