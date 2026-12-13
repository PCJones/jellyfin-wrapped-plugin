"""Settings page, banner and story in a real browser, without and with a base URL. Needs the test server with test-setup.py, test-web.py and `test-faults.py keep` run before."""
import glob, hashlib, io, json, os, re, subprocess, sys, time, urllib.request, zipfile
FT = ('https://github.com/IAmParadox27/jellyfin-plugin-file-transformation/releases/download/3.0.3.0/Release-12.4.0.zip', '6fb4ddc8dc5324ea4e587f8549618748')
D = 'test-config/data/plugins/File Transformation_3.0.3.0'; B = 'http://127.0.0.1:8097'; NAME = 'wrapped-test-jellyfin'
JS = r'''
const BASE = process.argv[2] === '-' ? '' : process.argv[2], H = 'http://127.0.0.1:8096'; let n = 0, bad = 0; const w = {}, errs = [];
const check = (name, ok, info = '') => { bad += !ok; console.log(ok ? '✓' : '✗', name, ok ? '' : info); };
const b = new WebSocket((await (await fetch('http://127.0.0.1:9223/json/version')).json()).webSocketDebuggerUrl); await new Promise(r => b.onopen = r);
b.onmessage = e => { const m = JSON.parse(e.data); if (m.id) w[m.id](m.result || m.error); else if (m.method === 'Runtime.exceptionThrown' && !/ChunkLoadError/.test(m.params.exceptionDetails.exception?.description)) errs.push(   // Jellyfin's own files, aborted when the test leaves a page
    m.params.exceptionDetails.exception?.description?.slice(0, 160)); };
const send = (method, params = {}, sessionId) => new Promise(r => { const id = ++n; w[id] = r; setTimeout(() => r({ error: "timeout" }), 60000); b.send(JSON.stringify({ id: n, method, params, sessionId })); }), sleep = t => new Promise(r => setTimeout(r, t));
async function tab(ctx) {
  const { targetId } = await send('Target.createTarget', { url: 'about:blank', browserContextId: ctx }), { sessionId: S } = await send('Target.attachToTarget', { targetId, flatten: true }); await send('Runtime.enable', {}, S); await send('Page.enable', {}, S);
  const ev = async x => { const r = await send('Runtime.evaluate', { expression: x, returnByValue: true, awaitPromise: true }, S); return r.exceptionDetails ? 'ERR ' + r.exceptionDetails.exception?.description : r.result?.value; };
  return { ev, go: async (u, ms = 5000) => { await send('Page.navigate', { url: 'about:blank' }, S); await send('Page.navigate', { url: H + u }, S); await sleep(ms); } };
}
async function login(user) {
  const { browserContextId: ctx } = await send('Target.createBrowserContext'), t = await tab(ctx); await t.go(BASE + '/web/#/login', 8000);
  await t.ev(`document.querySelector('.btnManual')?.click(); document.querySelector('#txtManualName').value = '${user}'; document.querySelector('#txtManualPassword').value = '${user}'; document.querySelector('.manualLoginForm button[type=submit]').click()`); await sleep(7000); return { ctx, ...t };
}
const F = q => `document.querySelector('#WrappedConfigPage ${q}')`, settings = async t => { await t.ev("location.hash = '#/home'"); await sleep(2000); await t.ev("location.hash = '#/configurationpage?name=Wrapped'"); await sleep(5000); };
const save = async t => { await t.ev(F('button[type=submit]') + '.click()'); await sleep(3000); };
const a = await login('test'); const banner = "document.querySelector('#jfWrappedTile')?.href";
await settings(a);
check('settings are filled in', await a.ev(F('#ServerName') + '.value') === 'TestFlix' && await a.ev("document.querySelectorAll('#WrappedSlides input').length") >= 20, await a.ev(F('#ServerName') + '?.value'));
check('built-in genres are shown', /Comedy, Crime[^]*Kids = Family/.test(await a.ev(F('#WrappedGenres') + '.textContent')) && /Anime/.test(await a.ev(F('#WrappedIgnored') + '.textContent')));
check('links', await a.ev("[...document.querySelectorAll('a[data-wrapped]')].map(x => x.href).join(' ')") === `${H}${BASE}/wrapped/ ${H}${BASE}/wrapped/?dev=gallery`, await a.ev("[...document.querySelectorAll('a[data-wrapped]')].map(x => x.href).join(' ')"));
check('last updated', /^\d.*Wrapped 2026, \d+ users/.test(await a.ev(F('#WrappedUpdated') + '.textContent')), await a.ev(F('#WrappedUpdated') + '.textContent'));
const c = await tab(a.ctx); await c.go(BASE + '/web/#/home', 6000); await settings(c);   // second settings page, opened before the first one saves
await a.ev(`${F('#Banner')}.value = 'off'`); await save(a); const d = await tab(a.ctx); await d.go(BASE + '/web/#/home', 7000); const before = await d.ev(banner);
await a.ev(`${F('#Banner')}.value = 'everyone'; ${F('#Sharing')}.value = 'users'; ${F('[data-slide=genres]')}.checked = false`); await save(a);
await c.ev(`${F('#MinHours')}.value = 12; ${F('[data-slide=binge]')}.checked = false`); await save(c); await settings(a);
check('two open pages do not undo each other', [await a.ev(F('#Banner') + '.value'), await a.ev(F('#Sharing') + '.value'), await a.ev(F('#MinHours') + '.value'), await a.ev(F('[data-slide=genres]') + '.checked'), await a.ev(F('[data-slide=binge]') + '.checked')].join() === 'everyone,users,12,false,false');
await d.ev("location.hash = '#/mypreferencesmenu'"); await sleep(2500); await d.ev("location.hash = '#/home'"); await sleep(4000); check('banner appears without reloading', !before && await d.ev(banner) === `${H}${BASE}/wrapped/`, before + ' / ' + await d.ev(banner));
await a.ev(`${F('#MinHours')}.value = 10; ${F('[data-slide=genres]')}.checked = true; ${F('[data-slide=binge]')}.checked = true; ${F('#Sharing')}.value = 'anyone'`); await save(a);
await a.ev(F('#WrappedUpdate') + '.click()'); await sleep(8000); check('update now', await a.ev(F('#WrappedState') + '.textContent') === '' && await a.ev(F('#WrappedUpdate') + '.disabled') === false, await a.ev(F('#WrappedState') + '.textContent'));
const u = await login('plain'); await sleep(2000); check('banner for a normal user', await u.ev(banner) === `${H}${BASE}/wrapped/`, await u.ev(banner));
await u.ev("document.querySelector('#jfWrappedTile')?.click()"); await sleep(5000); check('banner opens the story', await u.ev('location.pathname') === BASE + '/wrapped/' && await u.ev("document.querySelectorAll('.slide').length") > 3, await u.ev('location.href'));
await sleep(1500); const link = await u.ev('prepShare()'); check('story link', String(link).startsWith(`${H}${BASE}/wrapped/?s=`), link);
check('way back', /location.href = BASE \+ '\/web/.test(await u.ev('leave.toString()')) && await u.ev('BASE') === BASE); check('poster address', await u.ev("img('x')") === `${BASE}/Items/x/Images/Primary?fillHeight=360&quality=85`);
const { browserContextId: g } = await send('Target.createBrowserContext'), guest = await tab(g); await guest.go(link.slice(H.length)); check('story link without login', await guest.ev("document.querySelectorAll('.slide').length") > 3, await guest.ev('document.body.innerText'));
await a.go(BASE + '/wrapped/?dev=gallery', 8000); check('gallery', /All slides[\s\S]*1\/\d+/.test(await a.ev('document.body.innerText')), await a.ev("document.body.innerText.slice(0, 200)"));
await a.go(BASE + '/web/#/home', 6000); await settings(a); await a.ev("document.querySelectorAll('#WrappedSlides input').forEach(i => { i.checked = i.dataset.slide === 'watch_party'; })"); await save(a);
await u.go(BASE + '/wrapped/'); check('no slide left: message instead of a black page', /keine Folien/.test(await u.ev('document.body.innerText')), await u.ev('document.body.innerText'));
await a.go(BASE + '/wrapped/?dev=gallery', 6000); check('gallery without slides', /No slides/.test(await a.ev('document.body.innerText')), await a.ev('document.body.innerText.slice(0, 200)'));
await a.go(BASE + '/web/#/home', 6000); await settings(a); await a.ev("document.querySelectorAll('#WrappedSlides input').forEach(i => { i.checked = true; })"); await save(a);
check('no script errors', !errs.length, errs.join(' | ')); console.log(bad ? bad + ' PROBLEMS' : 'ALL GOOD'); process.exit(bad ? 1 : 0);
'''
def up(base):
    f = 'test-config/network.xml'; s = re.sub(r'\s*<BaseUrl\s*/>|\s*<BaseUrl>.*?</BaseUrl>', '', open(f).read()); s = s.replace('</NetworkConfiguration>', f'<BaseUrl>{base}</BaseUrl></NetworkConfiguration>'); assert base in s and '<BaseUrl>' in s; open(f, 'w').write(s)
    fakes = [x for x in ('wrapped-test-fake0', 'wrapped-test-fake1')]; subprocess.run(['docker', 'restart', NAME], capture_output=True, check=True)
    for i in range(60):
        try: urllib.request.urlopen(f'{B}{base}/System/Info/Public', timeout=2).read(); break
        except Exception: time.sleep(2)
    subprocess.run(['docker', 'restart', '-t', '1', *fakes], capture_output=True, check=True); time.sleep(5)   # they share the network of the server
if not os.path.isdir(D):
    z = urllib.request.urlopen(FT[0]).read(); assert hashlib.md5(z).hexdigest() == FT[1], 'File Transformation: wrong checksum'
    os.makedirs(D); zipfile.ZipFile(io.BytesIO(z)).extractall(D)
code = 0
for base in ('', '/jellyfin'):
    print(f'--- base URL "{base}"'); up(base)
    subprocess.run(['docker', 'run', '-d', '--rm', '--name', 'wrapped-test-chrome', '--network', 'container:' + NAME, 'zenika/alpine-chrome', '--headless', '--no-sandbox', '--disable-gpu', '--disable-dev-shm-usage', '--remote-debugging-port=9223', 'about:blank'], check=True, capture_output=True); time.sleep(3)
    try: code |= subprocess.run(['docker', 'run', '--rm', '-i', '--network', 'container:' + NAME, 'node:slim', 'node', '--input-type=module', '-', base or '-'], input=JS, text=True).returncode
    finally: subprocess.run(['docker', 'rm', '-f', 'wrapped-test-chrome'], capture_output=True)
up(''); sys.exit(code)
