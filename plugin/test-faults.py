"""Scheduled task in the test Jellyfin against fake Tracearr and Seerr that misbehave. Run after test-setup.py; the fakes run inside the network of the test container."""
import glob, json, os, re, sqlite3, subprocess, sys, time
exec(open('test-setup.py').read().split('if not call(')[0])
FAKE = r'''
import json, sys, time
from http.server import *
MODE = {'m': 'ok'}; SEEN = []; D = lambda i: 99 if i == 100 else i   # plays 99 and 100 start in the same second
plays = [dict(id=str(i), startedAt=f'2026-0{1+D(i)%9}-{1+D(i)%27:02d}T18:00:00.123Z', stoppedAt=f'2026-0{1+D(i)%9}-{1+D(i)%27:02d}T20:00:00.123Z', durationMs=7200000, progressMs='7200000', totalDurationMs='7200000', watched=True,
  mediaType='movie', mediaTitle=f'Movie {i}', showTitle=None, seasonNumber=None, episodeNumber=None, year=2020, user={'username': ['TEST', 'plain', 'ghost'][i % 3]}, player='p', platform='web') for i in range(150)]
class H(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        p, m = self.path, MODE['m']; code, o, head = 200, {}, {}
        if p.startswith('/mode/'): MODE['m'] = p[6:]; SEEN.clear(); o = {}
        elif p == '/seen': o = SEEN
        elif p.startswith('/stolen'): SEEN.append(dict(self.headers)); o = {}
        elif p.startswith('/api/v1/public/history'):
            if m == 'tracearr-500': code = 500
            elif m == 'tracearr-once' and not SEEN: SEEN.append(1); code = 502
            else:
                q = dict(a.split('=') for a in p.split('?')[1].split('&')); n, k = int(q['pageSize']), int(q['page']); L = plays
                if q['startDate'] == q['endDate']: L = [x for x in plays if x['startedAt'][:10] == q['startDate']]
                elif k == 2: L = plays[:100] + [plays[99]] + plays[101:]   # play 100 is missing, 99 comes twice; same day, see dates
                o = {'data': L[(k - 1) * n:k * n], 'meta': {'pageSize': n, 'total': len(L)}}
        elif m == 'redirect': code = 302; head = {'Location': 'http://127.0.0.1:9001/stolen'}
        elif m == 'key': code = 403
        elif m == 'hang': time.sleep(25)
        elif p.startswith('/api/v1/request'): o = {'results': [{'createdAt': '2026-03-01T00:00:00.000Z', 'type': 'movie', 'media': None, 'requestedBy': None}], 'pageInfo': {'results': 1}}
        elif m == 'seerr-dies': code = 500
        elif p.startswith('/api/v1/discover'): o = {'results': []}
        b = json.dumps(o).encode(); self.send_response(code); [self.send_header(*h) for h in head.items()]; self.send_header('Content-Length', len(b)); self.end_headers(); self.wfile.write(b)
ThreadingHTTPServer(('0.0.0.0', 9000 + int(sys.argv[1])), H).serve_forever()
'''
NET = ['docker', 'run', '--rm', '--network', 'container:wrapped-test-jellyfin']; names = []
for i in (0, 1): subprocess.run(NET[:2] + ['-d', '--name', f'wrapped-test-fake{i}'] + NET[2:] + ['python:3.13-alpine', 'python', '-c', FAKE, str(i)], check=True, capture_output=True)
def fake(path, port=0): return json.loads(subprocess.run(['docker', 'exec', f'wrapped-test-fake{port}', 'wget', '-qO-', f'http://127.0.0.1:{9000 + port}{path}'], capture_output=True, text=True).stdout)
time.sleep(4)
db = 'test-config/data/data/playback_reporting.db'; con = sqlite3.connect(db); con.execute('create table if not exists PlaybackActivity (DateCreated DATETIME, UserId TEXT, ItemId TEXT, ItemType TEXT, ItemName TEXT, PlaybackMethod TEXT, ClientName TEXT, DeviceName TEXT, PlayDuration INT)'); con.commit(); con.close()
T = call('/Users/AuthenticateByName', {'Username': 'test', 'Pw': 'test'})[1]['AccessToken']; G = re.search(r'new\("([0-9a-f-]{36})"\)', open('Jellyfin.Plugin.Wrapped/Plugin.cs').read())[1]; P = f'/Plugins/{G}/Configuration'
BASE = dict(Year=2026, ServerName='TestFlix', TimeZone='Europe/Berlin', HistoryStart='', TracearrUrl='http://127.0.0.1:9000', TracearrApiKey='tkey', SeerrUrl='http://127.0.0.1:9000/', SeerrApiKey='skey', MinHours=10, CompareUser='')
STORE = 'test-config/data/data/wrapped'; bad = 0
def run(mode='ok', **cfg):
    fake('/mode/' + mode); c = call(P, token=T)[1]; c.update(BASE); c.update(cfg); s = call(P, c, T)[0]
    if s != 204: return 'NOT SAVED', str(s), 0
    t = next(x for x in call('/ScheduledTasks', token=T)[1] if x['Key'] == 'WrappedBuild'); old = (t.get('LastExecutionResult') or {}).get('StartTimeUtc'); t0 = time.time(); call('/ScheduledTasks/Running/' + t['Id'], {}, T)
    while time.time() - t0 < 150:
        time.sleep(1); r = call('/ScheduledTasks/' + t['Id'], token=T)[1]
        if r['State'] == 'Idle' and r['LastExecutionResult'] and r['LastExecutionResult']['StartTimeUtc'] != old: break
    r = r['LastExecutionResult']; return r['Status'], r.get('ErrorMessage'), round(time.time() - t0)
def state(): return {os.path.basename(f): open(f).read() for f in sorted(glob.glob(STORE + '/*.json'))}
def case(name, want, *a, **k):
    global bad; before = state(); s, e, sec = run(*a, **k); ok = s == want and (want == 'Completed' or state() == before); bad += not ok; print('✓' if ok else '✗', f'{name}: {s}, {sec} s |', (e or '')[:150])
try:
    case('normal', 'Completed'); print('  files:', len(state())); lost = 'plays recovered' in subprocess.run('docker logs wrapped-test-jellyfin 2>&1 | grep "1 plays recovered"', shell=True, capture_output=True, text=True).stdout; bad += not lost; print('✓' if lost else '✗', 'play left out between two pages is recovered')
    case('Tracearr fails once', 'Completed', 'tracearr-once')
    case('Tracearr down', 'Failed', 'tracearr-500'); case('wrong Seerr key', 'Failed', 'key'); case('Seerr hangs', 'Failed', 'hang'); case('Seerr dies after the requests', 'Failed', 'seerr-dies')
    case('Seerr redirects', 'Failed', 'redirect'); got = fake('/seen', 1); bad += bool(got); print('✓' if not got else '✗', 'key not sent to the redirect target', got)
    for n, c in {'year 0': {'Year': 0}, 'time zone': {'TimeZone': 'Berlin'}, 'date': {'HistoryStart': '1.1.2024'}, 'address': {'TracearrUrl': 'tracearr:3000'}, 'markup in the name': {'ServerName': '<b>x'}, 'year without data': {'Year': 2030}}.items(): case('setting ' + n, 'Failed', **c)
    c = call(P, token=T)[1]; c.update(BASE, Year=2027, Banner='everyone'); call(P, c, T); print('tile after changing the year only:', call('/wrapped/api/tile', token=T)[1])
    for show, want in ((False, 'p***n'), (True, 'plain')):
        case(f'names shown: {show}', 'Completed', ShowNames=show); me = call('/Users/Me', token=T)[1]['Id']; names = {r['name'] for r in json.loads(state()[me + '.json'])['tiles']['watchtime']['board']}; bad += names != {'test', want}; print('✓' if names == {'test', want} else '✗', ' ', names)
finally:
    if 'keep' in sys.argv: fake('/mode/ok'); c = call(P, token=T)[1]; c.update(BASE); call(P, c, T)   # leave everything running to try the settings page by hand
    else: subprocess.run(['docker', 'rm', '-f', 'wrapped-test-fake0', 'wrapped-test-fake1'], capture_output=True)
print('ALL GOOD' if not bad else f'{bad} PROBLEMS')
