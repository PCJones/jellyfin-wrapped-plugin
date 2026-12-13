using System.Globalization;

namespace Jellyfin.Plugin.Wrapped.Calc;

using D = Dictionary<string, object?>;

/// <summary>A movie or series ("movie" / "series" + title).</summary>
internal readonly record struct TitleKey(string Kind, string Title);

/// <summary>
/// Builds the review of every user. One instance = one calculation.
/// This file: server wide values and Build(); movie facts: Stats.Movies.cs, series facts: Stats.Series.cs, people: Stats.People.cs.
/// Names of other users are masked here already (Mask), except the compare user.
/// </summary>
internal sealed partial class Stats
{
    private const int TitanicMin = 194, LotrExtendedMin = 228 + 235 + 263, SeriesMinEps = 3, AbortMin = 20;
    private static readonly StringComparer Ord = StringComparer.Ordinal;
    private static readonly string[] Cats = ["Serien", "Anime", "Filme"];

    // Genres: Jellyfin delivers names in the language of the metadata, often mixed. Everything becomes one English name first (GenreAlias);
    // only the slides show a translation (GenreShown). Compound genres count for both parts.
    // Both lists are part of the plugin, so updates may extend them. The settings only add to them or override single entries.
    internal static readonly Dictionary<string, string> GenreShown = new()
    {
        ["Action"] = "Action", ["Adventure"] = "Abenteuer", ["Comedy"] = "Komödie", ["Crime"] = "Krimi", ["Documentary"] = "Dokumentarfilm", ["Drama"] = "Drama", ["Family"] = "Familie", ["Fantasy"] = "Fantasy",
        ["Food"] = "Essen & Trinken", ["History"] = "Historie", ["Home and Garden"] = "Haus & Garten", ["Horror"] = "Horror", ["Martial Arts"] = "Kampfsport", ["Music"] = "Musik", ["Mystery"] = "Mystery", ["Reality"] = "Reality",
        ["Romance"] = "Liebesfilm", ["Science Fiction"] = "Science Fiction", ["Sport"] = "Sport", ["Thriller"] = "Thriller", ["Travel"] = "Reisen", ["War"] = "Kriegsfilm", ["Western"] = "Western",
    };
    internal static readonly Dictionary<string, string> GenreAlias = new()
    {
        ["Children"] = "Family", ["Kids"] = "Family", ["War & Politics"] = "War", ["Suspense"] = "Thriller", ["Musical"] = "Music", ["Game Show"] = "Reality", ["Talk Show"] = "Reality", ["Sci-Fi"] = "Science Fiction",
    };
    private readonly Dictionary<string, string> _genreMap = new(GenreAlias);
    private static readonly Dictionary<string, string[]> GenreSplit = new() { ["Sci-Fi & Fantasy"] = ["Science Fiction", "Fantasy"], ["Action & Adventure"] = ["Action", "Adventure"] };
    internal static readonly string[] DefaultIgnored = ["Mini-Series", "TV-Film", "Anime", "Animation", "Indie", "lecture", "Podcast", "News", "Soap"];
    private readonly HashSet<string> _genreSkip = [.. DefaultIgnored];
    private static readonly string[] DeviceTv = ["android tv", "tizen", "webos", "roku", "wholphin", "chromecast", "tvos", "fire tv", "xbox", "playstation", "kodi"];
    private static readonly string[] DeviceMobile = ["android", "ios", "ipados", "streamyfin", "findroid", "infuse", "swiftfin"];

    private readonly Settings _set;
    private readonly DataSet _data;
    private readonly Cleaner _clean;
    private readonly int _year;
    private readonly DateTime _cutoff, _cutoffUtc;
    private readonly string _cutoffIso;
    private readonly Dictionary<string, (string Name, string Id)> _jf;
    private readonly List<string> _users, _comp;
    private readonly HashSet<string> _compSet, _anime;
    private readonly string? _pc;
    private readonly List<Viewing> _v;
    private readonly Groups<string, Session> _s, _s25;
    private readonly Groups<string, Viewing> _vu, _vu25;
    private readonly Dictionary<string, Item> _seriesInfo = [], _movieInfo = [];
    private readonly Counter<string> _epsTotal = new();
    private readonly Dictionary<int, DateOnly> _fromDay = [];
    private readonly Dictionary<int, (Groups<string, Session> S, Groups<string, Viewing> V)> _past = [];
    private readonly List<int> _pastOrder = [];
    private readonly Dictionary<string, HashSet<TitleKey>> _titles = [];
    private readonly Dictionary<TitleKey, Viewing> _rep = [];
    private readonly Dictionary<string, double> _hours, _hours25, _seenCnt, _activeDays, _bingeN, _bingeH, _abortRate = [];
    private readonly Dictionary<string, Counter<string>> _hoursCat;
    private readonly (string Dev, long Pct) _serverDevice;
    private readonly Dictionary<string, (int Days, DateOnly? From)> _streak;
    private readonly Dictionary<string, ((DateOnly Day, string Title) K, double N)?> _binge, _bingeHrs;
    private readonly Dictionary<string, (List<Viewing> Started, List<Viewing> Aborted)> _abort = [];
    private readonly double _abortAvg, _abortMedian;
    private readonly Dictionary<string, List<(int Place, string Title, HashSet<string> Fans, string? Poster)>> _top = [];
    private readonly double[] _monthMedian;
    private readonly Dictionary<string, HashSet<ItemKey>> _seenBefore = [];

    public Stats(DataSet data, Settings settings)
    {
        _set = settings; _data = data; _year = settings.Year;
        foreach (var (en, shown) in GenreShown) _genreMap.TryAdd(shown, en);   // translated metadata back to English
        foreach (string kv in Split(settings.GenreMap, ';')) { string[] p = kv.Split('=', 2); if (p.Length == 2) _genreMap[p[0].Trim()] = _genreMap.GetValueOrDefault(p[1].Trim(), p[1].Trim()); }
        _genreSkip.UnionWith(Split(settings.GenreSkip, ';'));
        _clean = new Cleaner(data, TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZone));
        _jf = data.Meta.Users.ToDictionary(u => u.Key.ToLowerInvariant(), u => (u.Key, u.Value.Id));

        // Users that no longer exist in Jellyfin have no review
        List<Session> Load(int y, DateTime? until = null) => _clean.Load(y, until).Where(x => _jf.ContainsKey(x.User.ToLowerInvariant())).ToList();
        List<Session> sess = Load(_year);
        if (sess.Count == 0) throw new InvalidOperationException($"No playback found in {_year}");
        Moment cut = sess.Select(x => x.T0).Aggregate((a, b) => b > a ? b : a); _cutoff = cut.Wall; _cutoffUtc = cut.Utc; _cutoffIso = cut.Iso();
        _v = Cleaner.Viewings(sess);
        _users = sess.Select(x => x.User).Distinct().Order(Ord).ToList();
        _s = new(sess, x => x.User); _vu = new(_v, v => v.User);

        foreach (Item i in data.Items)
        {
            if (i.Type == "Series") _seriesInfo[Py.Norm(i.Name)] = i;
            else if (i.Type == "Movie") _movieInfo.TryAdd(Py.Norm(i.Name), i);
            else if (i.Type == "Episode" && (i.ParentIndexNumber ?? 0) > 0) _epsTotal.Add(Py.Norm(i.SeriesName));
        }
        var lib = Split(settings.AnimeLibraries, ',').Select(x => x.ToLowerInvariant()).ToHashSet();
        if (lib.Count == 0) lib = data.Meta.Items.Values.Select(v => (v.Lib ?? string.Empty).ToLowerInvariant()).Where(l => l.Contains("anime", StringComparison.Ordinal)).ToHashSet();
        _anime = data.Meta.Items.Values.Where(v => lib.Contains((v.Lib ?? string.Empty).ToLowerInvariant())).Select(v => Py.Norm(v.Name)).ToHashSet();

        // Earlier years, each up to the same moment of the year
        _fromDay[_year] = sess.Min(x => x.T0.Date);
        _s25 = new(); _vu25 = new();
        for (int y = _year - 1; y > _year - 30; y--)
        {
            List<Session> s = Load(y, _cutoff);
            var gs = new Groups<string, Session>(s, x => x.User); var gv = new Groups<string, Viewing>(Cleaner.Viewings(s), v => v.User);
            if (y == _year - 1) { _s25 = gs; _vu25 = gv; }
            if (s.Count == 0) break;
            if (s.Select(x => x.T0.Wall.Month).Distinct().Count() < settings.YearsMinMonths) continue;
            _past[y] = (gs, gv); _pastOrder.Add(y); _fromDay[y] = s.Min(x => x.T0.Date);
        }
        // All episodes seen in earlier years (full years), for rewatches; movies of last year
        int first = data.Plays.Min(x => int.Parse(x.StartedAt[..4], CultureInfo.InvariantCulture));
        var prevMovies = new HashSet<string>();
        for (int y = Math.Min(first, _year - 1); y < _year; y++)
            foreach (Viewing v in Cleaner.Viewings(Load(y)))
            {
                if (v is { Seen: true, IsMovie: false }) { if (!_seenBefore.TryGetValue(v.User, out var set)) _seenBefore[v.User] = set = []; set.Add(v.Key); }
                if (v.IsMovie && y == _year - 1) prevMovies.Add(Py.Norm(v.Title));
            }

        foreach (string u in _users) { var (t, r) = SeenTitles(_vu[u]); _titles[u] = t; foreach (var (k, v) in r) _rep[k] = v; }
        _hours = Per(u => Py.Sum(_s[u].Select(x => x.Dur)));
        _hours25 = _s25.Keys.ToDictionary(u => u, u => Py.Sum(_s25[u].Select(x => x.Dur)));
        _hoursCat = _users.ToDictionary(u => u, _ => new Counter<string>());
        foreach (Viewing v in _v) _hoursCat[v.User].Add(Cat(v), v.Dur);
        _seenCnt = Per(u => _vu[u].Count(v => v.Seen));
        _comp = _users.Where(u => _hours[u] >= settings.MinHours).ToList(); _compSet = [.. _comp];
        _pc = settings.CompareUser.Length > 0 ? _users.FirstOrDefault(u => string.Equals(u, settings.CompareUser, StringComparison.OrdinalIgnoreCase)) : null;

        var main = new Counter<string>(_comp.Select(u => Devices(_s[u]).MostCommon()[0].Key)).MostCommon();
        _serverDevice = main.Count > 0 ? (main[0].Key, Py.Round(100 * main[0].N / main.Sum(x => x.N))) : (string.Empty, 0);
        _streak = _users.ToDictionary(u => u, u => LongestStreak(_s[u].Select(x => x.T0.Date)));   // calendar days; everything else counts TV days
        _activeDays = Per(u => DaysOf(_s[u]));

        // Binge: most episodes of one series in a day; marathon: most hours
        _binge = _users.ToDictionary(u => u, u => First(new Counter<(DateOnly, string)>(_vu[u].Where(v => v.Seen && !v.IsMovie).Select(v => (TvDay(v.Start), v.Title)))));
        _bingeHrs = _users.ToDictionary(u => u, u => { var c = new Counter<(DateOnly, string)>(); foreach (Viewing v in _vu[u]) if (!v.IsMovie) c.Add((TvDay(v.Start), v.Title), v.Dur); return First(c); });
        _bingeN = Per(u => _binge[u]?.N ?? 0); _bingeH = Per(u => _bingeHrs[u]?.N ?? 0);

        // Aborted: started (15 %) but not seen
        foreach (string u in _users)
        {
            var el = _vu[u].Where(v => v.Rt is { } rt && v.Dur >= 0.15 * rt).ToList(); var ab = el.Where(v => !v.Seen).ToList();
            _abort[u] = (el, ab); if (el.Count >= AbortMin) _abortRate[u] = (double)ab.Count / el.Count;
        }
        var rates = _abortRate.Where(x => _compSet.Contains(x.Key)).Select(x => x.Value).ToList();
        _abortAvg = rates.Count > 0 ? Py.Mean(rates) : 0; _abortMedian = Py.Median(rates);

        TopLists();
        _monthMedian = Enumerable.Range(0, 12).Select(i => Py.Round(Py.Median(_comp.Select(u => Monthly(_s[u])[i])), 1)).ToArray();
        InitPeople();
        InitMovies(prevMovies);
        InitSeries();
    }

    public IReadOnlyList<string> Users => _users;
    public DateTime Cutoff => _cutoff;
    public double TotalHours => Py.Sum(_hours.Values);
    public Cleaner Cleaner => _clean;
    /// <summary>Genres the built-in list does not know, shown as they are.</summary>
    public SortedSet<string> UnknownGenres { get; } = new(Ord);

    // ---------- helpers ----------
    private static IEnumerable<string> Split(string s, char sep) => s.Split(sep, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private Dictionary<string, double> Per(Func<string, double> f) => _users.ToDictionary(u => u, f);
    private double MedianOf(Func<string, double> f) => Py.Median(_comp.Select(f));
    private static (T, double)? First<T>(Counter<T> c) where T : notnull => c.Count == 0 ? null : c.MostCommon()[0];
    private string Name(string u) => _jf[u.ToLowerInvariant()].Name;
    private string Masked(string u) => _set.ShowNames ? Name(u) : Mask(Name(u));

    private static string Mask(string name)
    {
        var r = name.EnumerateRunes().Select(x => x.ToString()).ToArray();
        return r.Length <= 3 ? r[0] + new string('*', r.Length - 1) : r[0] + new string('*', r.Length - 2) + r[^1];
    }

    private string Cat(Viewing v) => v.IsMovie ? "Filme" : _anime.Contains(Py.Norm(v.Title)) ? "Anime" : "Serien";
    private Item? Info(bool movie, string title) => (movie ? _movieInfo : _seriesInfo).GetValueOrDefault(Py.Norm(title));
    private string? Poster(Viewing v) => Info(v.IsMovie, v.Title)?.Id;
    private D Tile(Viewing v, D more) { var d = new D { ["title"] = v.Title, ["kind"] = Cat(v), ["poster"] = Poster(v) }; foreach (var (k, x) in more) d[k] = x; return d; }

    private HashSet<string> Genres(Viewing v)
    {
        var res = new HashSet<string>();
        foreach (string g0 in Info(v.IsMovie, v.Title)?.Genres ?? [])
            foreach (string p in g0.Contains(" & ", StringComparison.Ordinal) && !_genreMap.ContainsKey(g0) ? GenreSplit.GetValueOrDefault(g0) ?? g0.Split(" & ").Select(x => x.Trim()).ToArray() : [g0])
            {
                string g = _genreMap.GetValueOrDefault(p, p);
                if (_genreSkip.Contains(g) || _genreSkip.Contains(p)) continue;
                if (!GenreShown.ContainsKey(g)) UnknownGenres.Add(g);
                res.Add(g);
            }
        return res;
    }

    private static string Shown(string genre) => GenreShown.GetValueOrDefault(genre, genre);

    private static string Device(Session x)
    {
        string p = (x.Raw.Platform ?? string.Empty).ToLowerInvariant();
        return DeviceTv.Any(k => p.Contains(k, StringComparison.Ordinal)) ? "TV" : DeviceMobile.Any(k => p.Contains(k, StringComparison.Ordinal)) ? "Mobil" : "PC";
    }

    private static Counter<string> Devices(List<Session> ss) { var c = new Counter<string>(); foreach (Session x in ss) c.Add(Device(x), x.Dur); return c; }

    /// <summary>TV day: 6:00 to 6:00, the night belongs to the day before (except on January 1st).</summary>
    private static DateOnly TvDay(Moment t) { DateTime d = t.Wall.AddHours(-6); return d.Year == t.Wall.Year ? DateOnly.FromDateTime(d) : t.Date; }
    private static int DaysOf(List<Session> ss) => ss.Select(x => TvDay(x.T0)).Distinct().Count();
    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static (int, DateOnly?) LongestStreak(IEnumerable<DateOnly> days)
    {
        int best = 0, cur = 0; DateOnly? start = null, bestStart = null, prev = null;
        foreach (DateOnly d in days.Distinct().Order())
        {
            if (prev is { } p && d.DayNumber - p.DayNumber == 1) cur++; else { cur = 1; start = d; }
            if (cur > best) { best = cur; bestStart = start; }
            prev = d;
        }
        return (best, bestStart);
    }

    /// <summary>Seen titles; a series counts from 3 different episodes.</summary>
    private static (HashSet<TitleKey> Titles, Dictionary<TitleKey, Viewing> Rep) SeenTitles(List<Viewing> vs)
    {
        var t = new HashSet<TitleKey>(); var rep = new Dictionary<TitleKey, Viewing>(); var eps = new Dictionary<string, HashSet<ItemKey>>();
        foreach (Viewing v in vs.Where(v => v.Seen))
        {
            var k = new TitleKey(v.IsMovie ? "movie" : "series", v.Title); rep[k] = v;
            if (v.IsMovie) { t.Add(k); continue; }
            if (!eps.TryGetValue(v.Title, out var s)) eps[v.Title] = s = [];
            s.Add(v.Key);
        }
        foreach (var (s, k) in eps) if (k.Count >= SeriesMinEps) t.Add(new TitleKey("series", s));
        return (t, rep);
    }

    private static D YearStats(List<Session> ss, List<Viewing> vs)
    {
        var t = SeenTitles(vs).Titles;
        return new D { ["hours"] = Py.Round(Py.Sum(ss.Select(x => x.Dur))), ["days"] = DaysOf(ss), ["episodes"] = vs.Count(v => v.Seen && !v.IsMovie), ["movies"] = t.Count(k => k.Kind == "movie"), ["series"] = t.Count(k => k.Kind == "series") };
    }

    private static double[] Monthly(IEnumerable<Session> ss) { var m = new double[12]; foreach (Session x in ss) m[x.T0.Wall.Month - 1] += x.Dur; return m.Select(h => Py.Round(h, 1)).ToArray(); }
    private double[] Monthly(IEnumerable<Viewing> vs, string cat) { var m = new double[12]; foreach (Viewing v in vs) if (Cat(v) == cat) m[v.Start.Wall.Month - 1] += v.Dur; return m.Select(h => Py.Round(h, 1)).ToArray(); }

    /// <summary>Place (1–19 only), share of users one is ahead of, anonymous top 20. Ties share a place; dplace/drank continue without gaps (1, 1, 2).</summary>
    private D Ranked(IReadOnlyDictionary<string, double> all, string u, bool higherBetter = true, Func<double, object>? fmt = null)
    {
        fmt ??= v => Py.Round(v);
        var values = all.Where(x => _compSet.Contains(x.Key) || x.Key == u).ToList(); var vals = values.Select(x => x.Value).ToList(); double me = all[u];
        int Place(double v) => 1 + vals.Count(x => higherBetter ? x > v : x < v);
        var levels = (higherBetter ? vals.Distinct().OrderDescending() : vals.Distinct().Order()).ToList(); int Dense(double v) => levels.IndexOf(v) + 1;
        int r = Place(me), worse = vals.Count(x => higherBetter ? x < me : x > me);
        var order = (higherBetter ? values.OrderByDescending(x => x.Value) : values.OrderBy(x => x.Value)).Take(20).ToList();
        var rows = order.Select(x => new D { ["place"] = Place(x.Value), ["dplace"] = Dense(x.Value), ["name"] = x.Key == u ? Name(x.Key) : Masked(x.Key), ["value"] = fmt(x.Value), ["you"] = x.Key == u }).ToList();
        object? place = r < 20 ? r : null, dense = r < 20 ? Dense(me) : null;
        if (order.All(x => x.Key != u)) rows.Add(new D { ["place"] = place, ["dplace"] = dense, ["name"] = Name(u), ["value"] = fmt(me), ["you"] = true });
        return new D { ["rank"] = place, ["drank"] = dense, ["beats_pct"] = Py.Round(100.0 * worse / vals.Count), ["top_pct"] = Math.Max(1, ((100 * r) + vals.Count - 1) / vals.Count), ["board"] = rows };
    }

    private static D Merge(D a, D b) { foreach (var (k, v) in b) a[k] = v; return a; }

    // Most watched titles on the server. Shared places are shown completely or not at all.
    private void TopLists()
    {
        foreach (var (kind, n) in new[] { ("Serien", 30), ("Filme", 30), ("Anime", 5) })
        {
            var fans = new Dictionary<string, HashSet<string>>();
            foreach (string u in _comp) foreach (TitleKey t in _titles[u]) if (Cat(_rep[t]) == kind) { if (!fans.TryGetValue(t.Title, out var f)) fans[t.Title] = f = []; f.Add(u); }
            int cap = n > 10 ? 50 : n; var list = new List<(int, string, HashSet<string>, string?)>(); int place = 1;
            foreach (var grp in fans.GroupBy(x => x.Value.Count).OrderByDescending(g => g.Key))
            {
                int size = grp.Count(); if (place > n || list.Count + size > cap) break;
                foreach (var (t, f) in grp.OrderBy(x => x.Key, Ord)) list.Add((place, t, f, Poster(_rep[new TitleKey(kind == "Filme" ? "movie" : "series", t)])));
                place += size;
            }
            _top[kind] = list;
        }
    }

    private List<D> TopGenres(List<Viewing> vs)
    {
        var g = new Counter<string>();
        foreach (Viewing v in vs) { var gs = Genres(v); foreach (string x in gs) g.Add(x, v.Dur / gs.Count); }
        double tot = Py.Sum(g.Values); if (tot == 0) tot = 1;
        return g.Items.OrderByDescending(x => Py.Round(x.N, 6)).ThenBy(x => Shown(x.Key), Ord).Take(5).Select(x => new D { ["genre"] = Shown(x.Key), ["pct"] = Py.Round(100 * x.N / tot) }).ToList();
    }

    private sealed record Fav(string Title, double Hours, int Plays, int Days, int Eps, int Rewatches, double Completion, Viewing V) { public double Score; }

    /// <summary>Favourite series: hours 25 %, episodes 25 %, rewatches 25 %, days 15 %, completion 10 %, each relative to the user's best value.</summary>
    private List<Fav> FavSeries(string u)
    {
        var before = _seenBefore.GetValueOrDefault(u); var rows = new List<Fav>();
        foreach (var (t, vs) in new Groups<string, Viewing>(_vu[u].Where(v => !v.IsMovie), v => v.Title).Items)
        {
            var keys = vs.Where(v => v.Seen).Select(v => v.Key).ToList(); var distinct = keys.ToHashSet(); double tot = _epsTotal[Py.Norm(t)];
            rows.Add(new Fav(t, Py.Sum(vs.Select(v => v.Dur)), keys.Count, vs.Select(v => TvDay(v.Start)).Distinct().Count(), distinct.Count,
                keys.Count - distinct.Count + (before is null ? 0 : distinct.Count(before.Contains)), tot > 0 ? Math.Min(1, distinct.Count / tot) : 0, vs[0]));
        }
        if (rows.Count == 0) return rows;
        double One(double x) => x == 0 ? 1 : x;
        double mh = One(rows.Max(r => r.Hours)), mp = One(rows.Max(r => r.Plays)), mr = One(rows.Max(r => r.Rewatches)), md = One(rows.Max(r => r.Days));
        foreach (Fav r in rows) r.Score = (.25 * r.Hours / mh) + (.25 * r.Plays / mp) + (.15 * r.Days / md) + (.25 * r.Rewatches / mr) + (.10 * r.Completion);
        return rows.OrderByDescending(r => r.Score).ToList();
    }

    // ---------- one user ----------
    public (string Id, D Review) Build(string u)
    {
        List<Viewing> vs = _vu[u]; List<Session> ss = _s[u]; var T = new D();
        var res = new D { ["user"] = Name(u), ["year"] = _year, ["cutoff"] = _cutoffIso, ["tiles"] = T };
        T["film_facts"] = FilmFacts(u);
        if (Ratings(u) is { } rt) T["ratings"] = rt;

        // Watchtime
        double h = _hours[u], h25 = _hours25.GetValueOrDefault(u); bool last = h25 >= 1;
        var byCat = new D();
        foreach (string k in Cats) if (_hoursCat[u][k] >= 1)
            byCat[k] = Merge(new D { ["hours"] = Py.Round(_hoursCat[u][k]), ["median"] = Py.Round(MedianOf(x => _hoursCat[x][k])) }, Ranked(Per(x => _hoursCat[x][k]), u));
        var w = Merge(new D
        {
            ["hours"] = Py.Round(h), ["minutes"] = Py.Round(h * 60),
            ["convert"] = h >= 36 ? new D { ["what"] = "lotr", ["times"] = Py.Round(h * 60 / LotrExtendedMin) } : new D { ["what"] = "titanic", ["times"] = Py.Round(h * 60 / TitanicMin, h < 10 ? 1 : 0) },
            ["days"] = Py.Round(h / 24, 1),
        }, Ranked(_hours, u));
        w["by_cat"] = byCat; w["server_median"] = Py.Round(MedianOf(x => _hours[x])); w["server_total"] = Py.Round(Py.Sum(_hours.Values));
        w["h_prev"] = last ? Py.Round(h25) : null; w["delta_pct"] = last ? Py.Round(100 * (h - h25) / h25) : null;
        T["watchtime"] = w;
        var dv = Devices(ss).MostCommon(); double dt = Py.Sum(dv.Select(x => x.N));
        if (dt > 0)
            w["device"] = new D
            {
                ["main"] = dv[0].Key, ["pct"] = Py.Round(100 * dv[0].N / dt), ["server_main"] = _serverDevice.Dev, ["server_pct"] = _serverDevice.Pct,
                ["second"] = dv.Count > 1 ? new D { ["dev"] = dv[1].Key, ["pct"] = Py.Round(100 * dv[1].N / dt) } : null,
            };
        T["timeline"] = new D { [Y(_year)] = Monthly(ss), [Y(_year - 1)] = last ? Monthly(_s25[u]) : null, ["server_median"] = _monthMedian, ["by_cat"] = Cats.ToDictionary(k => k, k => (object?)Monthly(vs, k)) };

        // Top titles
        List<Fav> fs = FavSeries(u);
        T["fav_series"] = fs.Take(10).Select(r => Tile(r.V, new D { ["hours"] = Py.Round(r.Hours, 1), ["days"] = r.Days, ["episodes"] = r.Eps, ["plays"] = r.Plays, ["rewatches"] = r.Rewatches, ["completion"] = Py.Round(100 * r.Completion) })).ToList();
        T["top_movies"] = new Groups<string, Viewing>(vs.Where(v => v.IsMovie), v => v.Title).Items.Select(x => (Plays: x.List.Count(v => v.Seen), Hours: x.List.Aggregate(0.0, (a, v) => a + v.Dur), V: x.List[^1]))
            .OrderByDescending(x => x.Plays).ThenByDescending(x => x.Hours).Take(5).Where(x => x.Plays > 0).Select(x => Tile(x.V, new D { ["plays"] = x.Plays, ["hours"] = Py.Round(x.Hours, 1) })).ToList();
        List<D> genres = TopGenres(vs); T["genres"] = genres;

        // Days
        var (sd, from) = _streak[u];
        T["streak"] = Merge(new D { ["days"] = sd, ["from"] = from is { } f0 ? Iso(f0) : null, ["active_days"] = (int)_activeDays[u] }, Ranked(Per(x => _streak[x].Days), u));
        T["active"] = Merge(new D { ["days"] = (int)_activeDays[u], ["year_days"] = _cutoff.DayOfYear, ["server_median"] = Py.Round(MedianOf(x => _activeDays[x])) }, Ranked(_activeDays, u));
        var perDay = new Counter<DateOnly>(); foreach (Session x in ss) perDay.Add(TvDay(x.T0), x.Dur);
        var (bd, bh) = perDay.MostCommon()[0]; var dayTitles = new Counter<string>(); foreach (Session x in ss) if (TvDay(x.T0) == bd) dayTitles.Add(x.Title, x.Dur);
        T["busiest_day"] = new D { ["date"] = Iso(bd), ["hours"] = Py.Round(bh, 1), ["titles"] = dayTitles.MostCommon().Take(3).Select(x => x.Key).ToList() };
        if (_binge[u] is { N: >= 3 } b)
        {
            var m = _bingeHrs[u]!.Value;
            var bt = Merge(new D { ["title"] = b.K.Title, ["date"] = Iso(b.K.Day), ["episodes"] = (int)b.N }, Ranked(_bingeN, u));
            bt["marathon"] = Merge(new D { ["title"] = m.K.Title, ["date"] = Iso(m.K.Day), ["hours"] = Py.Round(m.N, 1) }, Ranked(_bingeH, u, fmt: v => Py.Round(v, 1)));
            T["binge"] = bt;
        }

        // Most watched on the server, and how many of them the user knows
        var top = new D();
        foreach (var (k, list) in _top)
        {
            D Row((int Place, string Title, HashSet<string> Fans, string? Poster) e) => new() { ["place"] = e.Place, ["title"] = e.Title, ["users"] = e.Fans.Count, ["poster"] = e.Poster, ["you"] = e.Fans.Contains(u) };
            var ten = list.Take(10).ToList(); double Known(string x) => ten.Count(e => e.Fans.Contains(x));
            top[k] = new D { ["list"] = ten.Select(Row).ToList(), ["more"] = list.Skip(10).Select(Row).ToList(), ["you_seen"] = (int)Known(u), ["server_avg"] = _comp.Count > 0 ? Py.Round(Py.Mean(_comp.Select(Known).ToList()), 1) : 0, ["server_median"] = Py.Round(MedianOf(Known)) };
        }
        T["server_top"] = top;

        if (_abortRate.TryGetValue(u, out double rate))
        {
            var (el, ab) = _abort[u]; long better = (long)Ranked(_abortRate, u, higherBetter: false)["beats_pct"]!;
            T["abort"] = new D
            {
                ["rate_pct"] = Py.Round(100.0 * ab.Count / el.Count), ["aborted"] = ab.Count, ["started"] = el.Count, ["type"] = better >= 67 ? "durchhalter" : better < 33 ? "zapper" : "mittelfeld",
                ["server_avg_pct"] = Py.Round(100 * _abortAvg), ["server_median_pct"] = Py.Round(100 * _abortMedian), ["zapper_rank"] = Ranked(_abortRate, u, fmt: v => Py.Round(100 * v)),
                ["never_finished"] = ab.Where(v => v.IsMovie && !_titles[u].Contains(new TitleKey("movie", v.Title))).Take(3).Select(v => Tile(v, new D { ["pct"] = Py.Round(100 * v.Dur / v.Rt!.Value) })).ToList(),
            };
        }
        People(u, T);

        // First and last playback
        Session f = ss.MinBy(x => x.T0.Wall)!, l = ss.MaxBy(x => x.T0.Wall)!;
        var firstTile = new D { ["title"] = f.Title, ["at"] = f.T0.Iso() };
        T["first_last"] = new D { ["first"] = firstTile, ["last"] = new D { ["title"] = l.Title, ["at"] = l.T0.Iso() } };
        int age = (int)Math.Floor((f.T0.Wall - new DateTime(f.T0.Wall.Year, 1, 1)).TotalMinutes);
        if (age < 7 * 1440) firstTile["year_age"] = age >= 1440 ? new D { ["days"] = age / 1440 } : age >= 60 ? new D { ["hours"] = age / 60 } : new D { ["minutes"] = Math.Max(age, 1) };

        // Year by year, from the first year with at least 1 h
        var years = _pastOrder.Order().Select(y => (Y: y, D: YearStats(_past[y].S[u], _past[y].V[u]))).Append((Y: _year, D: YearStats(ss, vs))).ToList();
        while (years.Count > 1 && (long)years[0].D["hours"]! < 1) years.RemoveAt(0);
        if (years.Count > 1)
            T["years"] = years.Select(e =>
            {
                D d = Merge(new D { ["year"] = e.Y }, e.D); DateOnly start = _fromDay[e.Y];
                if (start.Month > 1)   // data begins later in that year
                {
                    int end = new DateOnly(e.Y, _cutoff.Month, Math.Min(_cutoff.Day, DateTime.DaysInMonth(e.Y, _cutoff.Month))).DayNumber;
                    d["from_month"] = start.Month; d["span"] = Py.Round((double)(end - start.DayNumber + 1) / (end - new DateOnly(e.Y, 1, 1).DayNumber + 1), 3);
                }
                return d;
            }).ToList();
        D? prevSeries = null;
        if (last)
        {
            var by25 = new Counter<string>(); foreach (Viewing v in _vu25[u]) if (!v.IsMovie) by25.Add(v.Title, v.Dur);
            List<D> g25 = TopGenres(_vu25[u]);
            T["vs_prev"] = new D
            {
                ["hours"] = new[] { Py.Round(h25), Py.Round(h) }, ["seen"] = new[] { _vu25[u].Count(v => v.Seen), (int)_seenCnt[u] },
                ["top_genre"] = new[] { g25.FirstOrDefault()?["genre"], genres.FirstOrDefault()?["genre"] }, ["top_series"] = new[] { by25.Count > 0 ? by25.MostCommon()[0].Key : null, fs.MaxBy(r => r.Hours)?.Title },
            };
            var prev = new D { ["year"] = _year - 1 }; T["prev"] = prev;
            if (h25 >= 10 && g25.Count > 0) prev["genre"] = g25[0]["genre"];
            if (by25.Count > 0)
            {
                var (ps, ph) = by25.Items.OrderByDescending(x => Py.Round(x.N, 6)).ThenBy(x => x.Key, Ord).First();
                int Eps(List<Viewing> l) => l.Count(v => v.Seen && !v.IsMovie && v.Title == ps);
                prev["series"] = prevSeries = new D { ["title"] = ps, ["hours"] = Py.Round(ph, 1), ["eps"] = Eps(_vu25[u]), ["eps_now"] = Eps(vs) };
            }
        }
        else T["first_year"] = true;

        if (_sf.TryGetValue(u, out SeriesStats? sf))
        {
            T["series_done"] = Merge(new D { ["count"] = (int)_done[u], ["seasons"] = sf.Seasons, ["episodes"] = sf.Episodes, ["median"] = Py.Round(MedianOf(x => _done[x])) }, Ranked(_done, u));
            T["series_facts"] = SeriesFacts(u, sf, prevSeries);
        }
        int Count(string x, string kind) => _titles[x].Count(t => t.Kind == kind);
        T["collection"] = new[] { "series", "movie" }.ToDictionary(k => k, k => (object?)Merge(new D { ["count"] = Count(u, k), ["median"] = Py.Round(MedianOf(x => Count(x, k))) }, Ranked(Per(x => Count(x, k)), u)));
        int eps = vs.Count(v => v.Seen && !v.IsMovie), mov = Count(u, "movie");
        T["totals"] = Merge(new D { ["viewings"] = vs.Count }, Ranked(_seenCnt, u)); Merge((D)T["totals"]!, new D { ["episodes"] = eps, ["movies"] = mov, ["seen"] = eps + mov });
        return (_jf[u.ToLowerInvariant()].Id, res);
    }

    private static string Y(int y) => y.ToString(CultureInfo.InvariantCulture);
}
