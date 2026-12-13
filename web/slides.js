/* Slide definitions: loads web/slides/*.yaml and turns each definition into the steps that flow() understands.
 * Format reference: web/slides/README.md. Timing, layout and animation stay in the engine (index.html).
 * Shown texts are German, everything else (keys, file names, comments) is English. */

// ---------------------------------------------------------------- expressions
// Small, safe expression language for `when`, `count`, `list` …: paths (a.b.0), numbers, 'strings',
// + - * /, == != < <= > >=, and / or / not, parentheses. No access to anything but the slide data.
const Expr = (() => {
  const TOKEN = /\s*(?:(\d+(?:\.\d+)?)|'([^']*)'|([A-Za-z_]\w*(?:\.\w+)*)|(==|!=|<=|>=|[-+*/<>()]))/y;
  const cache = new Map();
  function parse(src) {
    const tokens = []; TOKEN.lastIndex = 0;
    while (TOKEN.lastIndex < src.trimEnd().length) {
      const at = TOKEN.lastIndex, m = TOKEN.exec(src);
      if (!m) throw new Error(`Cannot read expression "${src}" at position ${at}`);
      tokens.push(m[1] !== undefined ? { num: +m[1] } : m[2] !== undefined ? { str: m[2] } : m[3] ? { id: m[3] } : { op: m[4] });
    }
    let i = 0;
    const is = (...ops) => tokens[i] && ops.includes(tokens[i].op ?? tokens[i].id);
    const binary = (next, ...ops) => () => {
      let left = next();
      while (is(...ops)) { const op = tokens[i].op ?? tokens[i].id; i++; const a = left, b = next(); left = s => OPS[op](a, b, s); }
      return left;
    };
    const atom = () => {
      const t = tokens[i++]; if (!t) throw new Error(`Expression "${src}" ends too early`);
      if (t.num !== undefined) return () => t.num;
      if (t.str !== undefined) return () => t.str;
      if (t.op === '(') { const e = or(); if (!is(')')) throw new Error(`Missing ) in "${src}"`); i++; return e; }
      if (t.id) return s => lookup(s, t.id);
      throw new Error(`Unexpected "${t.op}" in "${src}"`);
    };
    const unary = () => { if (is('not')) { i++; const e = unary(); return s => !e(s); } return atom(); };
    const mul = binary(unary, '*', '/'), add = binary(mul, '+', '-'), cmp = binary(add, '==', '!=', '<', '<=', '>', '>=');
    const and = binary(cmp, 'and'), or = binary(and, 'or');
    const e = or(); if (i < tokens.length) throw new Error(`Unexpected rest in expression "${src}"`);
    return e;
  }
  const OPS = {
    and: (a, b, s) => a(s) && b(s), or: (a, b, s) => a(s) || b(s),
    '==': (a, b, s) => a(s) === b(s), '!=': (a, b, s) => a(s) !== b(s), '<': (a, b, s) => a(s) < b(s), '<=': (a, b, s) => a(s) <= b(s),
    '>': (a, b, s) => a(s) > b(s), '>=': (a, b, s) => a(s) >= b(s), '+': (a, b, s) => a(s) + b(s), '-': (a, b, s) => a(s) - b(s),
    '*': (a, b, s) => a(s) * b(s), '/': (a, b, s) => a(s) / b(s),
  };
  // scopes: innermost first (list item, slide data, all stats, globals). The first scope that knows the first part of the path wins.
  const own = (o, k) => o !== null && typeof o === 'object' && Object.prototype.hasOwnProperty.call(o, k);
  const lookup = (scopes, path) => {
    const parts = path.split('.'), scope = scopes.find(o => own(o, parts[0]));
    return parts.reduce((v, k) => own(v, k) ? v[k] : undefined, scope);
  };
  return (src, scopes) => { const k = String(src); if (!cache.has(k)) cache.set(k, parse(k)); return cache.get(k)(scopes); };
})();

// ---------------------------------------------------------------- texts
const FILTERS = {
  date: v => dDate(v),                                  // 2026-08-17 → 17. August
  round: v => nf(Math.round(v)),
  decimal: v => nf(v, 1),                               // 7 → 7,0
  raw: v => String(v),                                  // number without thousands separator
  plural: (v, one, other) => v === 1 ? one : other,     // {n|plural:Folge:Folgen}
};
Object.assign(FILTERS, {
  clock: v => { const m = Math.round(v * 12) * 5; return `${Math.floor(m / 60) % 24}:${String(m % 60).padStart(2, '0')}`; },   // 20.82 → 20:50 (5 min steps)
  duration: v => `${Math.floor(v / 60)} h ${v % 60} min`,                                                                // minutes → 3 h 27 min
  weekday: v => ['Montag', 'Dienstag', 'Mittwoch', 'Donnerstag', 'Freitag', 'Samstag', 'Sonntag'][v],
  quote: v => [].concat(v).map(t => `„${t}“`).join(', '),                                                                // title or list of titles inside a sentence
  and: v => v.join(', ').replace(/, (?=[^,]*$)/, ' und '),                                                                       // A, B und C
  quote_and: v => v.map(t => `„${t}“`).join(', ').replace(/, (?=„[^„]*$)/, ' und '),                                           // „A“, „B“ und „C“
  join: v => v.join(', '),
});
class Html { constructor(html) { this.html = html; } }   // value that is markup already

// "Text with {path} and {path|filter:arg:arg}". Values are escaped, markup in the YAML itself is kept.
function fillText(tpl, scopes, escape = true) {
  return String(tpl).replace(/\{([^{}]+)\}/g, (_, inner) => {
    const [expr, ...filters] = inner.split('|');
    let v = Expr(expr, scopes);
    if (v instanceof Html) return v.html;
    if (v === undefined || v === null) throw new Error(`No value for {${inner}}`);
    for (const f of filters) {
      const [name, ...args] = f.split(':'); if (!FILTERS[name]) throw new Error(`Unknown filter "${name}"`);
      v = FILTERS[name](v, ...args);
    }
    if (typeof v === 'number') v = nf(v);
    return escape ? esc(v) : String(v);
  });
}
// A text is a string, a list of parts (joined) or { choose: [...] } (first part whose `when` holds). Parts: string or { when, text }.
function renderText(t, scopes, escape = true) {
  if (t === undefined || t === null) return '';
  if (Array.isArray(t)) return t.map(p => renderText(p, scopes, escape)).join('');
  if (typeof t === 'object') {
    if (t.choose) return renderText(t.choose.find(p => p.when === undefined || Expr(p.when, scopes)), scopes, escape);
    return t.when === undefined || Expr(t.when, scopes) ? renderText(t.text, scopes, escape) : '';
  }
  return fillText(t, scopes, escape);
}

// ---------------------------------------------------------------- building blocks
// block name → function that returns a flow() step. `timing` in the YAML overrides the default kind.
const BLOCKS = {
  count(s, sc) {
    const n = Expr(s.count, sc), dur = countDurN(n);
    return { kind: 'count', cd: dur, el: bigCount(n, renderText(n === 1 ? s.unit.one : s.unit.other, sc), dur, s.decimals) };
  },
  headline: (s, sc) => ({ kind: 'main', el: `<div class="big"@A style="font-size:3.2em">${renderText(s.headline, sc)}</div>` }),   // big words instead of a number
  text: (s, sc) => ({ kind: 'say', el: `<div class="sub"@A>${renderText(s.text, sc)}</div>` }),
  note: (s, sc) => ({ kind: 'say', el: `<div class="note"@A>${renderText(s.note, sc)}</div>` }),
  fact: (s, sc) => ({ kind: 'say', el: eq(s.icon, renderText(s.fact, sc)) }),
  point: (s, sc) => ({ kind: 'topic', el: addl(renderText(s.point, sc), renderText(s.text, sc)) }),
  // tiles with a big value and a small label, one after another: [{ value, label, when, above }]. `above` = extra line on top, value is larger then
  tiles(s, sc) {
    const t = s.tiles.filter(x => x.when === undefined || Expr(x.when, sc)), gap = s.every ?? GRAPH_ROW;
    return { kind: 'say', dur: (t.length - 1) * gap, el: [[`<div class="grid2">${t.map((x, i) => `<div class="stat" data-auto="@T${i * gap}">${x.above ? `<span>${renderText(x.above, sc)}</span>` : ''}<b${x.above ? ' style="font-size:2.2em"' : ''}>${renderText(x.value, sc)}</b><span>${renderText(x.label, sc)}</span></div>`).join('')}</div>`, 'static']] };
  },
  // two posters side by side, one after the other: [{ poster, value, label, title }]. `value` stands on the poster
  posters(s, sc) {
    const gap = s.every ?? 1200;
    return { kind: 'topic', dur: (s.posters.length - 1) * gap, el: [[`<div class="posters">${s.posters.map((x, i) => `<div class="pst" data-auto="@T${i * gap}"><div class="poster" ${bg(Expr(x.poster, sc))}><i>${renderText(x.value, sc)}</i></div><span>${renderText(x.label, sc)}</span><b>${renderText(x.title, sc)}</b></div>`).join('')}</div>`, 'static']] };
  },
  heading: (s, sc) => ({ kind: 'main', el: `<h2@A>${renderText(s.heading, sc)}</h2>` }),   // large on its own, shrinks when a list or tiles follow
  html: (s, sc) => ({ kind: 'say', el: `<div@A>${renderText(s.html, sc)}</div>` }),
  // one `point` per list item. `each` = list, `only` = condition per item, `by` = field that selects the texts in `points`
  each: (s, sc) => (Expr(s.each, sc) || []).filter(x => s.only === undefined || Expr(s.only, [x])).map(x => {
    const def = s.points[x[s.by]], scopes = [x, ...sc];
    return def && (def.when === undefined || Expr(def.when, scopes)) ? BLOCKS.point(def, scopes) : null;
  }),
  list(s, sc) {
    const items = (Expr(s.list, sc) || []).slice(0, s.limit ?? 10); if (items.length < (s.min_items ?? 1)) return null;
    const shown = new Html(`<span class="topn">${items.length}</span>`);   // the engine updates it when rows do not fit
    const calm = s.reveal === 'countdown', gap = calm ? GRAPH_ROW : undefined;   // countdown: titles fade in from the bottom up; default: they drop in at random
    return { kind: 'topic', dur: DROP(items.length, gap).settled, el: [
      listHead(renderText(s.heading, [{ shown }, ...sc])),
      `<div class="shuf${items.length > 5 ? ' dense' : ''}"@A data-fx="drop"${calm ? ` data-order="countdown" data-gap="${gap}"` : ''}>${rowsHtml(items, x => renderText(s.value, [x, ...sc]), calm ? { cls: () => '' } : {})}</div>`] };
  },
};

// ---------------------------------------------------------------- slides
const DECK = { order: [], slides: {}, off: new Set(), sharing: true };   // off: slides switched off in the settings of the server
const CUSTOM_SLIDES = {};
// Used by web/slides/custom/<name>.js: build(ctx) returns slide markup (from flow() or slide()), or null to skip the slide.
function registerSlide(name, build) { CUSTOM_SLIDES[name] = build; }

function renderSlide(def, stats, globals) {
  let scopes = [stats, globals];
  if (def.when !== undefined && !Expr(def.when, scopes)) return null;
  const data = def.data === undefined ? null : Expr(def.data, scopes); if (data) scopes = [data, ...scopes];
  if (def.custom) return CUSTOM_SLIDES[def.custom]({ stats, data, ...globals });
  const steps = def.steps.flatMap(s => {
    if (s.when !== undefined && !Expr(s.when, scopes)) return null;
    const type = Object.keys(BLOCKS).find(k => k !== 'text' && k !== 'heading' && k in s) ?? ['heading', 'text'].find(k => k in s);   // `point` also has a `text`, `list` a `heading`
    if (!type) throw new Error(`Unknown step: ${JSON.stringify(s)}`);
    const step = BLOCKS[type](s, scopes);
    if (Array.isArray(step)) return step;
    return step && { ...step, ...(s.timing && { kind: s.timing }), ...(s.optional && { optional: true }) };
  });
  if (!steps.some(Boolean)) return null;
  const boards = (def.leaderboards || []).map(b => { const o = Expr(b.data, scopes); return o && [o, renderText(b.title, scopes, false), b.unit ? ` ${b.unit}` : '']; }).filter(Boolean);   // a single one uses the full width
  return flow({ teaser: renderText(def.teaser, scopes), kicker: renderText(def.title, scopes), steps,
    foot: def.share && DECK.sharing ? '<div class="foot sharebar"@A><button class="top20 share" type="button">Story teilen ↗</button></div>' : boards.length > 1 ? boardsPair(boards) : boards[0] ? board(...boards[0]) : '' });
}
// A broken definition must never take the whole story down: skip that slide and say why in the console.
function renderSlideSafe(id, stats, globals) {
  try { return renderSlide(DECK.slides[id], stats, globals); } catch (e) { console.error(`Slide "${id}": ${e.message}`); return null; }
}

async function loadDeck() {
  const get = async f => { const r = await fetch('slides/' + f); if (r.status !== 200) throw new Error(`slides/${f}: HTTP ${r.status}`); return jsyaml.load(await r.text()); };
  const deck = await get('deck.yaml'), legacy = new Set(deck.legacy || []);
  await Promise.all(deck.order.filter(id => !legacy.has(id)).map(async id => {
    try {
      const def = await get(id + '.yaml'); if (def.enabled === false) return;
      if (def.custom && !CUSTOM_SLIDES[def.custom]) await new Promise((ok, fail) => {
        const s = document.createElement('script'); s.src = `slides/custom/${def.custom}.js`; s.onload = ok; s.onerror = () => fail(new Error(`slides/custom/${def.custom}.js not found`)); document.head.appendChild(s); });
      DECK.slides[id] = def;
    } catch (e) { console.error(`Slide "${id}": ${e.message}`); }
  }));
  DECK.order = deck.order;
}
