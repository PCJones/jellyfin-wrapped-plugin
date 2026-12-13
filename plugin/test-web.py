"""Page and API of the plugin in the test Jellyfin: same files as web/, right answers, right permissions."""
import base64, glob, hashlib, hmac, json, os, re, shutil, urllib.error, urllib.request
B = 'http://127.0.0.1:8097'; H = 'MediaBrowser Client="t", Device="t", DeviceId="t", Version="1"'; STORE = 'test-config/data/data/wrapped'; bad = 0
def raw(path, token=None, body=None):
    r = urllib.request.Request(B + path, data=None if body is None else json.dumps(body).encode(), headers={'Content-Type': 'application/json', 'Authorization': f'MediaBrowser Token="{token}"' if token else H} if token or body else {})
    try:
        with urllib.request.urlopen(r, timeout=30) as x: return x.status, x.read(), x
    except urllib.error.HTTPError as e: return e.code, e.read(), e
def js(*a): s, d, _ = raw(*a); return s, json.loads(d) if d[:1] == b'{' else {}
def check(name, ok, info=''):
    global bad; bad += not ok; print('✓' if ok else '✗', name, '' if ok else info)
def login(n, p): d = js('/Users/AuthenticateByName', None, {'Username': n, 'Pw': p})[1]; return d['AccessToken'], d['User']['Id']
admin, aid = login('test', 'test'); plain, pid = login('plain', 'plain')
src = sorted(f for f in glob.glob('reference/out/*.json') if 'meta' not in f)[:2]
shutil.rmtree(STORE, ignore_errors=True); os.makedirs(STORE); shutil.copy('reference/out/meta.json', STORE)
shutil.copy(src[0], f'{STORE}/{aid}.json'); shutil.copy(src[1], f'{STORE}/{pid}.json'); A, P = (json.load(open(f)) for f in src)
files = [f[7:] for f in glob.glob('../web/**/*', recursive=True) if os.path.isfile(f) and not re.search(r'v[12]\.html|compare|texte|README', f)]
check(f'{len(files)} page files identical', all(raw('/wrapped/' + f)[1] == open('../web/' + f, 'rb').read() for f in files), [f for f in files if raw('/wrapped/' + f)[0] != 200])
s, d, x = raw('/wrapped'); check('/wrapped → /wrapped/ shows the page', x.geturl() == B + '/wrapped/' and d == open('../web/index.html', 'rb').read(), x.geturl())
print('  types:', {f.rsplit('.')[-1]: raw('/wrapped/' + f)[2].headers['Content-Type'] for f in files})
check('old pages are gone', raw('/wrapped/v1.html')[0] == 404); check('no way out of the folder', raw('/wrapped/..%2f..%2fmeta.json')[0] in (400, 404))
check('config public', js('/wrapped/api/config') == (200, {**json.load(open('reference/out/meta.json')), 'sharing': 'anyone', 'disabled_slides': []}), js('/wrapped/api/config'))
check('me without login → 401', raw('/wrapped/api/me')[0] == 401); check('me with wrong token → 401', raw('/wrapped/api/me', 'abc')[0] == 401)
s, m = js('/wrapped/api/me', plain); check('user: own review, no user list', s == 200 and m['stats'] == P and m['user'] == {'id': pid, 'name': 'plain', 'admin': False} and 'users' not in m, m.get('user'))
s, m = js('/wrapped/api/me', admin); check('admin: own review and user list', s == 200 and m['stats'] == A and m['user']['admin'] and [u['name'] for u in m['users']] == ['plain', 'test'], m.get('users'))
check('user must not read others', raw('/wrapped/api/stats?user=' + aid, plain)[0] == 403); check('admin reads others', js('/wrapped/api/stats?user=' + pid, admin) == (200, {'stats': P}))
check('bad user id → 400', raw('/wrapped/api/stats?user=../meta', admin)[0] == 400)
c = js('/wrapped/api/sharelink', plain)[1].get('code'); sec = re.search('<ShareSecret>(.*?)<', open(glob.glob('test-config/data/plugins/configurations/*Wrapped.xml')[0]).read())[1]
check('story link code as before', c == base64.urlsafe_b64encode(hmac.new(sec.encode(), pid.encode(), hashlib.sha256).digest())[:22].decode(), c)
check('no links for others', raw('/wrapped/api/sharelink?user=' + aid, plain)[0] == 403); check('admin links for others', js('/wrapped/api/sharelink?user=' + pid, admin)[1].get('code') == c)
s, m = js('/wrapped/api/shared?c=' + c); check('story link works without login', s == 200 and m['stats'] == P and not m['user']['admin']); check('wrong link → 404', raw('/wrapped/api/shared?c=' + 'a' * 22)[0] == 404)
check('poster search needs login or link', [raw('/wrapped/api/poster?t=x')[0], raw('/wrapped/api/poster?t=x', plain)[0], raw(f'/wrapped/api/poster?t=x&c={c}')[0], raw('/wrapped/api/poster?t=x&c=' + 'a' * 22)[0]] == [401, 200, 200, 404])
G = re.search(r'new\("([0-9a-f-]{36})"\)', open('Jellyfin.Plugin.Wrapped/Plugin.cs').read())[1]; XML = glob.glob('test-config/data/plugins/configurations/*Wrapped.xml')[0]
check('settings file only for the server', oct(os.stat(XML).st_mode)[-3:] == '600', oct(os.stat(XML).st_mode))
P = f'/Plugins/{G}/Configuration'
def conf(**k): c = js(P, admin)[1]; c.update(k); assert raw(P, admin, c)[0] == 204; return js(P, admin)[1]
xml = lambda k: re.search(f'<{k}>(.*?)</{k}>', open(XML).read())
conf(TracearrApiKey='tkey', SeerrApiKey='skey'); c2 = conf(ServerName='TestFlix')
check('keys are never sent back', c2['TracearrApiKey'] == c2['SeerrApiKey'] == c2['ShareSecret'] == '' and c2['TracearrKeySet'] and c2['SeerrKeySet'], c2)
check('keys survive saving other settings', xml('TracearrApiKey')[1] == 'tkey' and xml('SeerrApiKey')[1] == 'skey' and xml('ShareSecret')[1] == sec)
S = lambda t=None: raw('/wrapped/api/shared?c=' + c, t)[0]; L = lambda: raw('/wrapped/api/sharelink', plain)[0]; W = lambda t=None: raw('/wrapped/api/poster?t=x&c=' + c, t)[0]
for mode, want in {'users': [401, 200, 200, 401, 200], 'off': [404, 404, 403, 404, 404], 'nonsense': [404, 404, 403, 404, 404], 'anyone': [200, 200, 200, 200, 200]}.items():
    conf(Sharing=mode); got = [S(), S(admin), L(), W(), W(admin)]; check(f'sharing "{mode}" (link without login, with login, new link, posters)', got == want, got)
conf(ShareSecret='new'); check('new secret: old link dead, new one works', S() == 404 and raw('/wrapped/api/shared?c=' + js('/wrapped/api/sharelink', plain)[1]['code'])[0] == 200)
s, sl = js('/wrapped/api/slides', admin); ids = [x['id'] for x in sl['slides']]; deck = open('../web/slides/deck.yaml').read(); order = re.findall(r'^  - (\w+)', deck.split('legacy:')[0], re.M)
check('every slide has a name, same order', ids == [i for i in order if i != 'first_last'], set(order) ^ set(ids)); st = js('/wrapped/api/status', admin)[1]; check('last updated for admins only', st['users'] == 2 and st['year'] == 2026 and st['updated'][:2] == '20' and raw('/wrapped/api/status', plain)[0] == 403, st)
check('slide list for admins only', raw('/wrapped/api/slides', plain)[0] == 403)
for b, want in {'off': (0, 0), 'admins': (1, 0), 'everyone': (1, 1), 'nonsense': (0, 0)}.items():
    conf(Banner=b); got = tuple(len(js('/wrapped/api/tile', t)[1]) for t in (admin, plain)); check(f'banner "{b}" (admin, user)', got == want, got)
conf(DisabledSlides=['days', 'from_the_future']); check('switched off slides reach the page', js('/wrapped/api/config')[1]['disabled_slides'] == ['days', 'from_the_future']); conf(DisabledSlides=[])
print('ALL GOOD' if not bad else f'{bad} PROBLEMS')
