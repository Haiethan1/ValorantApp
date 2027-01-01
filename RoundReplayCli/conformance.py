#!/usr/bin/env python3
"""Run the v1 corpus against one or more shell-quoted CLI commands."""
import json
import pathlib
import shlex
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
MANIFEST = json.loads((ROOT / 'contracts/round-replay/v1/manifest.json').read_text())

def canonical(path):
    return json.dumps(json.loads((ROOT / path).read_text(encoding='utf-8-sig')), ensure_ascii=False, sort_keys=True, separators=(',', ':')).encode()

def main():
    if len(sys.argv) < 2:
        print('usage: python3 -I RoundReplayCli/conformance.py "command" ["command" ...]', file=sys.stderr)
        return 2
    commands = [shlex.split(c) for c in sys.argv[1:]]
    failures = []
    def run(args, expected, label):
        results = []
        for cmd in commands:
            try:
                p = subprocess.run(cmd + args, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
                results.append((p.returncode, p.stdout))
            except OSError as exc:
                failures.append(f'{label}: unable to run {cmd[0]}: {exc}')
        if results and (any(r != results[0] for r in results) or expected is not None and any(r != expected for r in results) or expected is None and any(r[0] != 0 for r in results)):
            failures.append(f'{label}: {results!r} expected {expected!r}')
    cases = {c['id']: c for c in MANIFEST['convertCases']}
    for case in cases.values():
        i = case['input']; args = [i['path'], str(i['matchIndex']), str(i['round'])]
        error = case.get('error')
        expected = (1, ('{"error":"' + error + '"}').encode()) if error else (0, canonical(case['expected']))
        run(['convert'] + args, expected, case['id'] + '/convert')
        run(['analyze'] + args, expected if error else None, case['id'] + '/analyze')
        if not error:
            for command in commands:
                result = subprocess.run(command + ['analyze'] + args, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
                try:
                    parsed = json.loads(result.stdout)
                    if result.stdout != json.dumps(parsed, ensure_ascii=False, sort_keys=True, separators=(',', ':')).encode():
                        failures.append(case['id'] + '/analyze: noncanonical output')
                except (ValueError, UnicodeError):
                    failures.append(case['id'] + '/analyze: invalid JSON')
        if not error:
            run(['validate', case['expected']], (0, b''), case['id'] + '/validate')
            run(['compare', case['expected'], case['expected']], (0, b''), case['id'] + '/compare')
    for case in json.loads((ROOT / 'RoundReplayCli/analysis-cases.json').read_text(encoding='utf-8')):
        args = [case['input'], str(case['matchIndex']), str(case['round'])]
        run(['analyze'] + args, (0, case['expected'].encode('utf-8')), case['input'] + '/hand-checked-analysis')
    for case in MANIFEST['readCases']:
        run(['validate', case['replay']], (1, ('{"error":"' + case['error'] + '"}').encode()), case['id'])
    for case in MANIFEST['rejectCases']:
        actual = case['actual']
        validation = subprocess.run(commands[0] + ['validate', actual], cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
        run(['compare', cases[case['convertCase']]['expected'], actual], (1, validation.stdout), case['id'])
    for failure in failures: print(failure, file=sys.stderr)
    print(f'{len(failures)} failures' if failures else 'Conformance passed')
    return bool(failures)

if __name__ == '__main__':
    sys.exit(main())
