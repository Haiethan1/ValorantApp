import glob, hashlib, json, os, shutil, subprocess, sys, tempfile
b = sys.argv[1]
impl = {'blood': b+'/blood', 'dotnet': b+'/jit/RoundReplayCli', 'aot': b+'/aot/RoundReplayCli'}
def run(cmd): 
    r = subprocess.run(cmd, capture_output=True, timeout=120); return r.returncode, r.stdout
tmp = tempfile.mkdtemp(dir=sys.argv[2])
print('## fixtures, batch 1')
for f in sorted(glob.glob('ValorantAppTests/MockJsonResponse/**/*.json', recursive=True) + glob.glob('contracts/round-replay/v1/*.input.json')):
    lst = tmp+'/list'; open(lst,'w').write(os.path.abspath(f)+'\n')
    res = {n: run([c,'batch','1',lst]) for n,c in impl.items()}
    sig = {n:(x[0], hashlib.sha256(x[1]).hexdigest()[:12], x[1].count(b'\n'), x[1][:40] if x[0] else b'') for n,x in res.items()}
    same = len({(s[1]) for s in sig.values()}) == 1
    print('SAME' if same else 'DIFF', os.path.basename(f), {n:(s[0],s[2],s[3]) for n,s in sig.items()})
print('## contract-silent cases, convert 0 1')
def doc(player='{"puuid":"a","team":"Red"},{"puuid":"b","team":"Blue"}', stats='', meta='{"map":"X"}', extra=''):
    return '{"data":[{"metadata":%s,"players":{"all_players":[%s]},"rounds":[{"player_stats":[%s]%s}]}]}' % (meta, player, stats, extra)
cases = {
 'valid control': doc(),
 'player_stats puuid missing': doc(stats='{}'),
 'player_stats puuid empty': doc(stats='{"player_puuid":""}'),
 'empty killer and victim puuid': doc(stats='{"player_puuid":"a","kill_events":[{"killer_puuid":"","victim_puuid":""}]}'),
 'wrong type in a read field': doc(meta='{"map":5}'),
 'wrong type in an unread field': doc(meta='{"map":"X","mode":5}'),
 'unpaired surrogate escape': doc(meta='{"map":"\\ud800"}'),
 'unpaired surrogate, unread field': doc(meta='{"map":"X","other":"\\ud800"}'),
 'leading byte order mark': '\ufeff'+doc(),
 'nesting 65 levels, unread field': doc(meta='{"map":"X","d":%s}' % ('['*61+']'*61)),
 'nesting 60 levels, unread field': doc(meta='{"map":"X","d":%s}' % ('['*56+']'*56)),
 'duplicate key, last wins': doc(meta='{"map":"X","map":"Y"}'),
 'invalid UTF-8 in unread field': None,
}
for name, text in cases.items():
    p = tmp+'/c.json'
    data = doc(meta='{"map":"X","o":"Q"}').encode().replace(b'Q', b'\xff') if text is None else text.encode()
    open(p,'wb').write(data)
    res = {n: run([c,'convert',p,'0','1']) for n,c in impl.items()}
    same = len({(x[1], x[0]==0) for x in res.values()}) == 1
    print('SAME' if same else 'DIFF', name, {n:(x[0], x[1][:60] if x[0] else hashlib.sha256(x[1]).hexdigest()[:8]) for n,x in res.items()})
shutil.rmtree(tmp)
