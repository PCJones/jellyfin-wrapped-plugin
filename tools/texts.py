#!/usr/bin/env python3
"""All slide texts of all users as plain text, and what a change did to them. Read them before showing a text to the owner.

    python3 tools/texts.py "Deine Filme"     every variant of one slide, with the duration until the last element appears
    python3 tools/texts.py --save            remember the current state (data/texts.json)
    python3 tools/texts.py --diff            what changed since --save: markup, texts and durations per slide
Use --save before and --diff after moving a slide to YAML: "identical" must be shown for everything you did not want to change."""
import argparse, collections, html, json, os, re, statistics, sys, tempfile
from urllib.parse import unquote
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check_layout as cl
SNAP = cl.ROOT + '/data/texts.json'
def slides():
    """{user id: [slide html]} – built by the real page, all users in one browser run"""
    uids = [f[:-5] for f in sorted(os.listdir(cl.ROOT + '/out')) if f.endswith('.json') and f != 'meta.json']
    stats = {u: json.load(open(f'{cl.ROOT}/out/{u}.json')) for u in uids}
    run = ("const ALL = " + json.dumps(stats).replace('</', '<\\/') + ";setTimeout(() => { const o = {}; for (const u in ALL) o[u] = [...buildSlides(ALL[u])];"
           "document.body.setAttribute('data-result', encodeURIComponent(JSON.stringify({ o, e: window.__errors }))); }, 2500);")
    with tempfile.TemporaryDirectory() as tmp:
        os.chmod(tmp, 0o755); open(tmp + '/t.html', 'w').write(cl.page(uids[0], 'phone', run))
        m = re.search('data-result="([^"]+)"', cl.chrome(tmp, 't.html', 'phone', '--virtual-time-budget=15000', '--dump-dom'))
    if not m: sys.exit('page did not load')
    r = json.loads(unquote(html.unescape(m[1]))); [print('✗ console:', e) for e in sorted(set(r['e']))]
    return r['o']
title = lambda x: html.unescape(re.sub('<[^>]+>', '', re.search('class="kicker"[^>]*>(.*?)</div>', x, re.S)[1])).strip()
norm = lambda x: re.sub(r'\s+', ' ', x)
def text(x): return norm(html.unescape(re.sub('<[^>]+>', ' ', re.sub(r'<div class="kicker".*?</div>', '', re.split(r'<div class="foot', x)[0], count=1, flags=re.S)))).strip()
def seconds(x):
    auto = [int(v) for v in re.findall(r'data-auto="(\d+)"', x)]; hold = [int(a) + max(0, int(b) - 900) for a, b in re.findall(r'data-auto="(\d+)" data-hold="(\d+)"', x)]
    return max(auto + hold + [0]) / 1000
def main():
    ap = argparse.ArgumentParser(); ap.add_argument('slide', nargs='?'); ap.add_argument('--save', action='store_true'); ap.add_argument('--diff', action='store_true'); a = ap.parse_args()
    now = slides()
    if a.save: json.dump(now, open(SNAP, 'w')); print('saved', sum(map(len, now.values())), 'slides'); return
    if a.diff:
        old = json.load(open(SNAP)); D = collections.defaultdict(lambda: [0, 0, [], [], None])
        for u in now:
            o, n = {title(x): x for x in old.get(u, [])}, {title(x): x for x in now[u]}
            for t in {**o, **n}:
                d = D[t]
                if t in o and t in n and norm(o[t]) == norm(n[t]): d[0] += 1
                else: d[1] += 1; d[4] = d[4] or (u[:5], text(o.get(t, '')) or '–', text(n.get(t, '')) or '–')
                if t in o: d[2].append(seconds(o[t]))
                if t in n: d[3].append(seconds(n[t]))
        for t, (same, diff, so, sn, ex) in D.items():
            s = f'{statistics.median(so):.1f} → {statistics.median(sn):.1f} s' if so and sn else ''
            print(f"{'identical' if not diff else f'{diff} changed':12} {t:32} {s}"); ex and print('     e.g.', ex[0], '\n       old:', ex[1][:300], '\n       new:', ex[2][:300])
        tot = lambda S: statistics.median(sum(seconds(x) for x in l) for l in S.values()); print(f'whole story, typical user: {tot(old):.0f} → {tot(now):.0f} s'); return
    if not a.slide: sys.exit(__doc__)
    for u in now:
        for x in now[u]:
            if a.slide.lower() in title(x).lower(): print(u[:5], f'{seconds(x):4.1f} s', text(x))
if __name__ == '__main__': main()
