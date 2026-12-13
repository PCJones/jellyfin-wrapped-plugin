"""First start of the test Jellyfin: finish the wizard (user test / test) and check the plugin settings. Only talks to 127.0.0.1:8097."""
import json, re, urllib.error, urllib.request
B = 'http://127.0.0.1:8097'; H = 'MediaBrowser Client="t", Device="t", DeviceId="t", Version="1"'
def call(path, body=None, token=None, method=None):
    r = urllib.request.Request(B + path, data=None if body is None else json.dumps(body).encode(), method=method or ('GET' if body is None else 'POST'),
                               headers={'Content-Type': 'application/json', 'Authorization': H + (f', Token="{token}"' if token else '')})
    try:
        with urllib.request.urlopen(r, timeout=30) as x: d = x.read(); return x.status, (json.loads(d) if d[:1] in (b'{', b'[') else d.decode()[:200])
    except urllib.error.HTTPError as e: return e.code, None
if not call('/System/Info/Public')[1]['StartupWizardCompleted']:
    call('/Startup/User'); print('wizard', call('/Startup/User', {'Name': 'test', 'Password': 'test'})[0], call('/Startup/Complete', {})[0])
def login(n, p): return call('/Users/AuthenticateByName', {'Username': n, 'Pw': p})[1]['AccessToken']
T = login('test', 'test')
if 'plain' not in [u['Name'] for u in call('/Users', token=T)[1]]: print('plain user', call('/Users/New', {'Name': 'plain', 'Password': 'plain'}, T)[0])
G = re.search(r'new\("([0-9a-f-]{36})"\)', open('Jellyfin.Plugin.Wrapped/Plugin.cs').read())[1]; P = f'/Plugins/{G}/Configuration'
s, c = call(P, token=T); print('read', s, sorted(c)); c.update(Year=2026, ServerName='TestFlix')
print('save', call(P, c, T)[0], call(P, token=T)[1]['ServerName'], 'secrets hidden:', c['ShareSecret'] == c['TracearrApiKey'] == '')
print('not admin:', call(P, token=login('plain', 'plain'))[0], '· no login:', call(P)[0], '· page:', call('/web/ConfigurationPage?name=Wrapped')[0])
