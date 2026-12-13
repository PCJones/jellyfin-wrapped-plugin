# Slide definitions

`deck.yaml` sets the order. Each slide is one file `<id>.yaml`. Changes are live after a page reload, there is no build step.
Keys, file names and comments are English; shown texts are in the language of the users.
Pauses, animation, font size and fitting to the screen are handled by the engine, not by the slide file.

## Slide

| Key | Meaning |
|---|---|
| `enabled` | `false` switches the slide off (default `true`) |
| `title` | heading, appears last |
| `teaser` | optional question shown on its own before the slide builds up |
| `when` | condition; the slide is left out if it is false or the data is missing |
| `data` | path to the part of the stats that placeholders refer to (the rest of the stats stays reachable) |
| `steps` | content, one after another |
| `leaderboards` | one or two rankings at the bottom: `{ data, title, unit }` |
| `share: true` | "share story" button at the bottom |
| `custom` | use `custom/<name>.js` instead of `steps` |

## Steps

| Step | Keys | Result |
|---|---|---|
| `count` | expression, `unit: { one, other }`, `decimals` | big number that counts up |
| `headline` | text | big words instead of a number, e.g. a title |
| `text` / `note` | text | normal / grey sentence |
| `fact` | text, `icon` | line with an icon |
| `point` | text, optional `text` | coloured dash, bold line, grey line below |
| `list` | expression, `heading`, `value`, `limit`, `min_items`, `reveal: countdown` | top list with posters; `{shown}` = visible rows |
| `each` | list, `only`, `by`, `points` | one `point` per list item, texts chosen by the field `by`; see `movies.yaml` |
| `heading` | text | headline that stands alone first, then shrinks |
| `tiles` | list of `{ value, label, when, above }`, `every` (ms) | tiles in two columns; long values shrink to one line automatically |
| `posters` | two of `{ poster, value, label, title }`, `every` (ms) | posters side by side, `value` stands on the poster |
| `html` | markup | anything else |

For every step: `when` (condition), `optional: true` (dropped first when a list gets too short),
`timing` (`main`, `say`, `topic`, `about`) to override the default pause.

## Texts and conditions

- Placeholders: `{episodes}`, `{marathon.title}`, `{year}`, `{server}`, `{user}`. Numbers get thousands separators.
- Filters: `{date|date}`, `{hours|round}`, `{score|decimal}` (7 → 7,0), `{id|raw}`, `{hour|clock}`, `{min|duration}`, `{wday|weekday}`, `{examples|join}`, `{title|quote}` (title inside a sentence, also works for lists), `{others|quote_and}` („A“ und „B“), `{names|and}` (A und B), `{plays|plural:Folge:Folgen}`.
- Instead of one string: a list of parts, or `choose:` (first part whose `when` is true). Parts are strings or `{ when, text }`.
- Conditions: paths, numbers, `'strings'`, `+ - * /`, `== != < <= > >=`, `and`, `or`, `not`, parentheses.
- Calculations belong into `build_stats.py`, not into the slide.

## Custom slides

`custom: months` loads `custom/months.js`, which calls `registerSlide('months', ({ stats, data, year, server, user }) => html)`.
Return markup from `slide(...)` (free timing) or `flow(...)` (engine timing), or `null` to skip the slide.

A broken definition only removes that slide; the reason is in the browser console.

## Writing texts

Read "Texte auf den Folien" in `HANDOFF.md` first. Short version: the bold line of a fact is a full sentence that is clear
at first reading, titles inside sentences are quoted, the grey line adds one detail and at most one quip.

## Layout

Never fix a wrapped, cut off or crooked element on a single slide. The engine has one table for that (`ONE_LINE` in `index.html`).
After every change run `python3 tools/check_layout.py`. It renders all slides of all users on five screens and must end with "all good".
