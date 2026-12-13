# Wrapped for Jellyfin

> [!WARNING]
> # ⚠️ Vibe Code Warning! ⚠️
> **This app is completely vibe coded.**
> A lot of (human!) work (probably too much...) went into all the different stats, slides and their texts, but the code was written entirely by an AI (Opus 5.5).
> Use it at your own risk.

A yearly review for every user of your Jellyfin server: an animated story about hours, series, movies, rankings and quirks of the year, in the style of Spotify Wrapped.

- Every user sees only their own story at `https://your-jellyfin/wrapped/` (below the base URL, if you have set one in Jellyfin), with the normal Jellyfin login. Admins can look at all of them.
- Stories can be shared by link, if you allow it.
- A banner on the home page leads there (optional).
- **The slides are in German** (English is on the roadmap). Settings and code are in English.

## Screenshots

<p><img src="docs/watchtime.png" width="32%" alt="Watchtime"> <img src="docs/months.png" width="32%" alt="Your year in months"> <img src="docs/series.png" width="32%" alt="Your series"></p>
<p><img src="docs/ratings.png" width="32%" alt="Ratings of your movies"> <img src="docs/years.png" width="32%" alt="Year by year"> <img src="docs/summary.png" width="32%" alt="Summary"></p>

The banner on the home page:

<img src="docs/banner.png" width="100%" alt="Banner on the Jellyfin home page">

*Invented server, users and numbers.*

## Requirements

| | Needed for |
|---|---|
| **Jellyfin 12.4** | required. Built for this version, not tested with others |
| **[Tracearr](https://github.com/connorgallopo/Tracearr)** | required, main source of the playback history |
| **Playback Reporting** (Jellyfin plugin) | required, fills gaps in the history. Set its data retention to at least two years, the default deletes old data much earlier |
| **Seerr / Jellyseerr** | required: requests, box office, ratings |
| **[File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation)** (Jellyfin plugin) | *optional*, only for the banner on the home page |

Good to know: rankings and comparisons with "the typical user" need a few active users. Very small servers work, but some sentences will sound odd.

## Getting started

1. In Jellyfin open *Dashboard → Plugins → Repositories* and add
   `https://raw.githubusercontent.com/PCJones/jellyfin-wrapped-plugin/main/manifest.json`
2. Install *Wrapped* from the catalogue and restart Jellyfin.
3. Open *Dashboard → Wrapped* (in the menu under *Plugins*), enter the server name and the addresses and API keys of Tracearr and Seerr, save.
4. Press **Update now** and wait a few minutes. Your story is at `/wrapped/`.
5. Have a look at all slides, switch off what you don't like, then set the banner to *Everyone*.

The banner on the home page needs *File Transformation*, from the repository `https://www.iamparadox.dev/jellyfin/plugins/manifest.json`.

The data is never updated automatically, only when you press *Update now*. API keys are stored unencrypted in the settings file of the plugin.

## Slides

The slides are YAML files in `web/slides/`:

- `deck.yaml`: the order of the slides and their names in the settings
- `<id>.yaml`: one slide, with its conditions, numbers and texts

A small example:

```yaml
when: binge                  # only for users who have this data
data: binge                  # placeholders refer to this part of the user's statistics
title: Binge-Rekord          # heading, appears last

steps:                       # appear one after another
  - count: episodes          # big number that counts up
    unit: { one: Folge an einem Tag, other: Folgen an einem Tag }
  - text: "{title}, am {date|date}."
  - when: rank               # every step can have a condition
    fact: "<b>Platz&nbsp;{rank}</b> bei den meisten Folgen"
    icon: "#"

leaderboards:
  - { data: binge, title: Meiste Folgen / Tag }
```

Timing, animation and fitting to the screen are done by the engine. All keys, steps and filters: [`web/slides/README.md`](web/slides/README.md). A few older slides are still written in JavaScript in `web/index.html` (list `legacy` in `deck.yaml`).

The YAML files are part of the plugin: after changing them, build it again and restart Jellyfin.

## Roadmap

- **English slides**, and a way to add other languages
- **Your own slides:** change, add and reorder slides in the settings. Whatever you customized is yours, plugin updates never overwrite it; "Reset to default" brings the original back
- Later: several presets with export and import, a preview while editing, a hint when an update brings new slides
- Move the older slides that are still written in JavaScript to YAML, so that they can be customized too
- **Tracearr or Playback Reporting:** one of the two is enough (both stay recommended)
- **Seerr optional**
- **Small servers:** hide slides and comparisons when there is too little data or there are too few users

## Build

Needs only Docker, the tests also Python 3:

```sh
cd plugin
./build.sh          # → plugin/dist/Wrapped/Jellyfin.Plugin.Wrapped.dll
./test-server.sh    # empty Jellyfin with the plugin on http://127.0.0.1:8097
python3 test-setup.py && python3 test-faults.py keep && python3 test-browser.py
```
