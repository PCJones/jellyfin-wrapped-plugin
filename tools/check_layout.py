#!/usr/bin/env python3
"""Layout check for ALL users, slides and typical screens. Run after every change to slides, texts, CSS or the engine.

    python3 tools/check_layout.py                      all users, all screens (about 1-2 minutes)
    python3 tools/check_layout.py --slide "Dein Match" only slides whose title contains this text
    python3 tools/check_layout.py --shot 1a2b3 15      screenshot of slide 15 for one user on every screen (tools/shots/)

Exit code 1 = at least one problem. Nothing is "only a hint": fix the cause in the engine, not on the single slide.
Needs docker (image zenika/alpine-chrome). Reads out/*.json and web/, changes nothing."""
import argparse, collections, glob, json, os, re, subprocess, sys, tempfile
from concurrent.futures import ThreadPoolExecutor
from urllib.parse import unquote
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__))); WEB = ROOT + '/web/'
# name: (width, height, font, text zoom). Android enlarges text by the system font size; Windows uses a wide, heavy Segoe UI (≈ Open Sans).
SCREENS = {
    'phone-large-text': (412, 822, 'Roboto', 1.15),      # real test phone of the owner
    'phone': (390, 844, 'Roboto', 1),
    'phone-small': (360, 640, 'Roboto', 1),
    'phone-huge-text': (412, 822, 'Roboto', 1.3),
    'desktop-windows': (1920, 1080, 'Open Sans', 1),
}
CHECK = r"""
const problems = [];
const visible = e => e.getClientRects().length && !e.closest('.board-more, .cut, [hidden], .off, .teaser');
const clip = (q, e) => { let { left, right, top, bottom } = q; const f = parseFloat(getComputedStyle(e).fontSize) * .36, m = (top + bottom) / 2; top = m - f; bottom = m + f;
  for (let p = e; p && !p.classList.contains('slide'); p = p.parentElement) if (getComputedStyle(p).overflowX !== 'visible') { const b = p.getBoundingClientRect(); left = Math.max(left, b.left); right = Math.min(right, b.right); }
  return { left, right, top, bottom, width: right - left, height: bottom - top }; };
const textRects = e => { const r = document.createRange(); r.selectNodeContents(e); return [...r.getClientRects()].filter(x => x.width > 1).map(x => clip(x, e)).filter(x => x.width > 1); };
const lines = e => { const ys = textRects(e).map(r => r.bottom).sort((a, b) => a - b); let n = 0, last = -99; const h = parseFloat(getComputedStyle(e).fontSize) * .6; for (const y of ys) if (y - last > h) { n++; last = y; } return n; };
document.querySelectorAll('.slide').forEach((s, i) => {
  const title = s.querySelector('.kicker')?.textContent.trim() || '?', add = (kind, what) => problems.push([title, kind, String(what).replace(/\s+/g, ' ').slice(0, 70)]);
  const teaser = s.querySelector('.teaser'); if (teaser) { if (teaser.scrollWidth > teaser.clientWidth + 1) add('teaser too wide', teaser.textContent); teaser.remove(); }
  s.classList.add('play', 'kick'); endState(s, 99); fitShuf(s);
  const all = sel => [...s.querySelectorAll(sel)].filter(visible), box = s.getBoundingClientRect();
  // 1 fits on the screen
  if (s.scrollHeight > s.clientHeight + 1) add('taller than the screen', (s.scrollHeight - s.clientHeight) + 'px');
  // 2 must stay on one line
  for (const e of all('.board .h > span:first-child, .top20, .stat span, .pst > span, .kicker, .yml, .ymd, .yv, .ybv, .li .v, .board .r, .big:has(small)')) if (lines(e) > 1) add('wraps', e.textContent);
  for (const e of all('.stat b, .pst > b')) if (lines(e) > 2) add('more than 2 lines', e.textContent);
  // 3 nothing sticks out or is cut off without "…"
  for (const e of all('.hero *, .foot *')) {
    if (!e.childNodes.length || ![...e.childNodes].some(n => n.nodeType === 3 && n.textContent.trim())) continue;
    for (const r of textRects(e)) if (r.right > box.right - 4 || r.left < box.left + 4) { add('sticks out', e.textContent); break; }
    if (e.clientWidth && e.scrollWidth > e.clientWidth + 2 && getComputedStyle(e).overflowX !== 'visible' && getComputedStyle(e).textOverflow !== 'ellipsis') add('cut off', e.textContent);
  }
  // 4 things side by side line up: same label / row = same height
  for (const g of all('.grid2, .posters, .boards2, .ymini')) {
    const rows = {}; for (const c of [...g.children].filter(visible)) (rows[Math.round(c.getBoundingClientRect().top / 4)] ??= []).push(c);
    for (const row of Object.values(rows)) for (const sel of [':scope > span', ':scope > .h', '.x:not(.cut) > span:first-child', '.ymh', '.brow']) {
      const cols = row.map(c => [...c.querySelectorAll(sel)].filter(visible).map(e => e.getBoundingClientRect().bottom));
      for (let k = 0; k < Math.min(...cols.map(c => c.length)); k++) if (Math.max(...cols.map(c => c[k])) - Math.min(...cols.map(c => c[k])) > 2) { add('not level', row.map(c => c.querySelectorAll(sel)[k].textContent).join(' | ')); break; }
    }
  }
  // 4b bars are as high as their numbers say (the smallest one has a minimum height)
  for (const g of all('.ych')) {
    const bars = [...g.querySelectorAll('.ycol')].map(c => [parseFloat(c.querySelector('.yv').textContent.replace(/\./g, '').replace(',', '.')), c.querySelector('.yb').offsetHeight]), m = bars.reduce((p, q) => q[0] > p[0] ? q : p);
    for (const [v, h] of bars) if (v > m[0] * .05 && Math.abs(h / m[1] - v / m[0]) > .06) { add('bars do not match the numbers', bars.map(x => x[0] + ' h = ' + x[1] + 'px').join(', ')); break; }
  }
  // 4c counters end on their number, with its decimals
  for (const c of all('.cnt')) { const want = nf(+c.dataset.n, +(c.dataset.dec || 0)); if (c.textContent !== want) add('counter ends on the wrong number', c.textContent + ' instead of ' + want); }
  // 5 texts do not touch or overlap
  const texts = []; const w = document.createTreeWalker(s, NodeFilter.SHOW_TEXT); let n;
  while (n = w.nextNode()) { const e = n.parentElement; if (!n.textContent.trim() || !visible(e) || e.closest('svg')) continue; const r = document.createRange(); r.selectNodeContents(n);
    for (const q0 of r.getClientRects()) { const q = clip(q0, e); if (q.width > 1) texts.push([q, e, n.textContent.trim()]); } }
  for (let a = 0; a < texts.length; a++) for (let b = a + 1; b < texts.length; b++) {
    const [p, pe, pt] = texts[a], [q, qe, qt] = texts[b]; if (pe === qe || pe.contains(qe) || qe.contains(pe)) continue;
    const x = Math.min(p.right, q.right) - Math.max(p.left, q.left), y = Math.min(p.bottom, q.bottom) - Math.max(p.top, q.top), h = Math.min(p.height, q.height);
    if (x > 1 && y > h * .2) add('overlaps', pt + ' / ' + qt);
  }
  for (const h of all('.board .h')) { const t = h.querySelector('span'), b = h.querySelector('button'); if (b && visible(b) && b.getBoundingClientRect().left - textRects(t).reduce((m, r) => Math.max(m, r.right), 0) < 6) add('touches button', t.textContent); }
  // 6 readable
  for (const e of all('.hero *, .foot *')) if ([...e.childNodes].some(n => n.nodeType === 3 && n.textContent.trim()) && parseFloat(getComputedStyle(e).fontSize) < MINPX && !e.closest('svg')) { add('tiny text', parseFloat(getComputedStyle(e).fontSize).toFixed(1) + 'px ' + e.textContent); }
  // 7 opened list ("Top 20 anzeigen"): one continuous table, own row only once, both tables level
  if (s.querySelector('.board-more')) {
    s.classList.add('board-open', 'expanded');
    const tables = s.querySelector('.boards2') ? [0, 1].map(k => [...s.querySelectorAll('.boards2')].map(b => b.children[k]).filter(Boolean)) : [[...s.querySelectorAll('.board')]];
    const tops = tables.map(parts => parts.flatMap(p => [...p.querySelectorAll('.x')]).filter(x => x.firstElementChild?.getClientRects().length).map(x => {
      const c = [...x.children]; return { place: +c[0].textContent || 99, me: x.classList.contains('me'), y: c[0].getBoundingClientRect().top, t: x.textContent }; }));
    for (const rows of tops) {
      if (rows.filter(r => r.me).length > 1) add('open list: own row twice', rows.find(r => r.me).t);
      rows.slice(1).forEach((r, k) => { if (r.place < rows[k].place) add('open list: wrong order', rows[k].t + ' → ' + r.t); });
      const gaps = rows.slice(1).map((r, k) => r.y - rows[k].y); if (gaps.length && Math.max(...gaps) > Math.min(...gaps) * 1.5) add('open list: gap', rows[gaps.indexOf(Math.max(...gaps))].t);
    }
    if (tops.length === 2) for (let k = 0; k < Math.min(tops[0].length, tops[1].length); k++) if (Math.abs(tops[0][k].y - tops[1][k].y) > 2) { add('open list: not level', tops[0][k].t + ' | ' + tops[1][k].t); break; }
    s.classList.remove('board-open', 'expanded');
  }
});
document.body.setAttribute('data-result', encodeURIComponent(JSON.stringify({ problems, errors: window.__errors, slides: S.length })));
"""
def page(uid, screen, after):
    w, h, font, zoom = SCREENS[screen]; d = json.load(open(f'{ROOT}/out/{uid}.json')); src = open(WEB + 'index.html').read()
    files = {f[len(WEB) + 7:]: open(f).read() for f in glob.glob(WEB + 'slides/*.yaml')}
    cfg = json.load(open(ROOT + '/out/meta.json')); js = lambda o: json.dumps(o).replace('</', '<\\/')
    stub = f"""<script>window.__errors = []; {{ const c = console.error; console.error = (...a) => {{ window.__errors.push(a.join(' ')); c(...a); }}; }} addEventListener('error', e => window.__errors.push(e.message));
localStorage.setItem('jellyfin_credentials', JSON.stringify({{ Servers: [{{ AccessToken: 'x', UserId: 'y' }}] }}));
window.fetch = async u => {{ const m = String(u).match(/^slides\\/(.+)$/), F = {js(files)}; if (m) return {{ status: F[m[1]] ? 200 : 404, text: async () => F[m[1]] }};
  return {{ status: 200, ok: true, json: async () => String(u).includes('api/config') ? {js(cfg)} : {{ user: {{ id: '{uid}', name: 'x', admin: false }}, stats: {js(d)} }} }}; }};</script>"""
    style = f"<style>* {{ font-family:'{font}' !important; animation:none !important; transition:none !important; }} #stage > * {{ font-size:calc(min(4.3cqw, 2cqh) * {zoom}) !important; }}</style>"
    inline = lambda f: '<script>' + open(WEB + f).read() + '</script>'
    src = src.replace('<script src="vendor/js-yaml.min.js"></script>', inline('vendor/js-yaml.min.js'))
    src = src.replace('<script src="slides.js"></script>', inline('slides.js') + ''.join(inline(f[len(WEB):]) for f in glob.glob(WEB + 'slides/custom/*.js')))
    return src.replace('</head>', style + '</head>', 1).replace('<script>\nconst $', stub + '<script>\nconst $', 1).replace('</body>', f'<script>{after}</script></body>', 1)
def chrome(tmp, name, screen, *args, image='zenika/alpine-chrome'):
    w, h = SCREENS[screen][:2]
    return subprocess.run(['docker', 'run', '--rm', '-v', f'{tmp}:/s', '-v', f'{ROOT}/tools/fonts:/usr/share/fonts/wrapped:ro', image, '--no-sandbox', '--headless', '--disable-gpu', '--hide-scrollbars',
                           f'--window-size={w},{h}', *args, f'file:///s/{name}'], capture_output=True, text=True).stdout
def check(job):
    uid, screen, tmp = job; name = f'{uid}-{screen}.html'
    open(f'{tmp}/{name}', 'w').write(page(uid, screen, 'const MINPX = 9; setTimeout(() => document.fonts.ready.then(() => {' + CHECK + '}), 3000);'))
    m = re.search('data-result="([^"]+)"', chrome(tmp, name, screen, '--virtual-time-budget=6000', '--dump-dom')); os.remove(f'{tmp}/{name}')
    return uid, screen, json.loads(unquote(m[1])) if m else None
OLD = '83'   # Jellyfin Media Player 1.x has Chromium 83. A single newer command leaves the page black or lets slides disappear silently
def check_old(tmp, uids):
    """Same slides and no script errors in the oldest browser. A few users are enough, together they have every slide."""
    # the player also puts its own objects on window, while our page is loading (native/nativeshell.js): none of our global names may be one of these
    shell = "for (const n of ['api', 'apiPromise', 'initCompleted', 'NativeShell', 'jmpInfo', 'qt', 'QWebChannel', 'mpvVideoPlayer', 'mpvAudioPlayer', 'jmpInputPlugin', 'jmpUpdatePlugin']) window[n] = {};"
    run = (shell + "setTimeout(() => document.body.setAttribute('data-result', encodeURIComponent(JSON.stringify({ n: [...document.querySelectorAll('.slide')].map(s => (s.querySelector('.kicker') || {}).textContent), errors: window.__errors }))), 4000);")
    bad = []
    for uid in uids:
        open(tmp + '/old.html', 'w').write(page(uid, 'phone', run)); res = []
        for image in ('zenika/alpine-chrome', 'zenika/alpine-chrome:' + OLD):
            m = re.search('data-result="([^"]+)"', chrome(tmp, 'old.html', 'phone', '--virtual-time-budget=6000', '--dump-dom', image=image)); res.append(json.loads(unquote(m[1])) if m else {'n': [], 'errors': ['no result']})
        missing = [t for t in res[0]['n'] if t not in res[1]['n']]
        if missing or res[1]['errors']: bad.append(f"✗ Chromium {OLD}: {uid[:5]} {len(res[1]['n'])} of {len(res[0]['n'])} slides · " + ' | '.join(sorted(set(res[1]['errors'])))[:300])
    return bad
def main():
    ap = argparse.ArgumentParser(); ap.add_argument('--slide'); ap.add_argument('--shot', nargs=2, metavar=('USER', 'NUMBER')); a = ap.parse_args()
    uids = [os.path.basename(f)[:-5] for f in sorted(glob.glob(ROOT + '/out/*.json')) if not f.endswith('meta.json')]
    with tempfile.TemporaryDirectory() as tmp:
        os.chmod(tmp, 0o755)
        if a.shot:
            uid = next(u for u in uids if u.startswith(a.shot[0])); os.makedirs(ROOT + '/tools/shots', exist_ok=True); os.chmod(tmp, 0o777)
            for sc in SCREENS:
                open(f'{tmp}/p.html', 'w').write(page(uid, sc, "setTimeout(() => setInterval(() => { try { finishNow(slideEl()); } catch {} }, 400), 2000);"))
                chrome(tmp, f'p.html#s={a.shot[1]}', sc, '--virtual-time-budget=26000', '--run-all-compositor-stages-before-draw', '--screenshot=/s/p.png')
                out = f'{ROOT}/tools/shots/{uid[:5]}-{a.shot[1]}-{sc}.png'; open(out, 'wb').write(open(f'{tmp}/p.png', 'rb').read()); print(out)
            return 0
        stats = {u: json.load(open(f'{ROOT}/out/{u}.json'))['tiles'] for u in uids}; most = sorted(uids, key=lambda u: -len(stats[u]))[:3]   # users with the most slides
        old = check_old(tmp, most)
        with ThreadPoolExecutor(6) as ex: results = list(ex.map(check, [(u, s, tmp) for s in SCREENS for u in uids]))
    found = collections.defaultdict(lambda: [set(), set(), []]); dead = 0; errors = set()
    for uid, sc, r in results:
        if not r: dead += 1; continue
        errors |= set(r['errors'])
        for title, kind, what in r['problems']:
            if a.slide and a.slide.lower() not in title.lower(): continue
            f = found[(title, kind)]; f[0].add(uid); f[1].add(sc); f[2].append(what)
    for (title, kind), (us, scs, ex) in sorted(found.items()): print(f"✗ {title}: {kind} · {len(us)} users · {', '.join(sorted(scs))}\n    " + '\n    '.join(sorted(set(ex), key=len, reverse=True)[:4]))
    for e in sorted(errors): print('✗ console:', e)
    for o in old: print(o)
    if dead: print(f'✗ {dead} pages could not be checked')
    ok = not (found or errors or dead or old); print(f"{'✓ all good' if ok else '✗ problems found'}: {len(uids)} users × {len(SCREENS)} screens, {len(most)} users in Chromium {OLD}"); return 0 if ok else 1
if __name__ == '__main__': sys.exit(main())
