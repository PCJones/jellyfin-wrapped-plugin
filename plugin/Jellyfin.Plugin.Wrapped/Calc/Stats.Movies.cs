using System.Globalization;

namespace Jellyfin.Plugin.Wrapped.Calc;

using D = Dictionary<string, object?>;

// Movie facts (slide "movies") and ratings (slide "ratings").
// Every fact gets a score 0–1 = how unusual it is compared with the other users; the best 2–3 are shown (from 0.75, at least 2).
internal sealed partial class Stats
{
    // Box office: fixed limits in today's money, independent of this server and its users, so the facts mean the same everywhere.
    private const double BoxMin = 100_000, Blockbuster = 200e6, SmallMovie = 20e6, BlockbusterShare = 70, SmallShare = 30;
    private const int BoxMoviesMin = 8, BoxSettledDays = 90, YearTopSize = 20, YearTopMin = 4;
    private const int RatedMin = 5, RatingVotes = 10_000, RtFresh = 60, SplitMin = 30;

    private static readonly SortedList<int, double> Cpi = new()   // US consumer prices
    {
        [1920] = 20, [1930] = 16.7, [1940] = 14, [1950] = 24.1, [1960] = 29.6, [1970] = 38.8, [1975] = 53.8, [1980] = 82.4, [1985] = 107.6, [1990] = 130.7, [1995] = 152.4,
        [2000] = 172.2, [2005] = 195.3, [2010] = 218.1, [2015] = 237, [2020] = 258.8, [2022] = 292.7, [2024] = 313.7, [2026] = 328,
    };

    private sealed class FilmStats
    {
        public required (string Title, int Plays) Rewatch; public required (string Title, long Min) Longest; public (string Title, int Year)? Oldest; public (int Decade, long Pct)? Decade;
        public required List<string> FreshFirst, FreshTop3, SmallEx, Solo; public required int FreshSeen; public long? BlockbusterPct, SmallPct; public string? TopHit;
        public required (int Day, long Pct) Weekday; public required double Hour; public required long Late;
    }

    private readonly Dictionary<string, List<Viewing>> _films = [];
    private readonly Dictionary<string, Dictionary<string, string>> _filmTitles = [];          // user → normalized title → title
    private readonly Dictionary<string, List<string>> _filmOrder = [];                         // the same keys in order of first viewing
    private readonly Dictionary<string, string> _firstAlone = [];                              // movie → user who was first with a clear lead (FirstLead)
    private readonly Dictionary<string, List<string>> _firstSeen = [];                         // movie → users in order of their first viewing
    private readonly Dictionary<string, FilmStats> _fs = [];
    private HashSet<string> _fresh = [];
    private List<(int N, string U)> _filmCount = [];
    private Counter<int> _decades = new();
    private List<TopMovie> _yearTop = [];
    private List<double> _averages = [];
    private int _half;

    private static double CpiOf(int y)
    {
        y = Math.Clamp(y, Cpi.Keys[0], Cpi.Keys[^1]); int a = Cpi.Keys.Last(k => k <= y), b = Cpi.Keys.First(k => k >= y);
        return a == b ? Cpi[a] : Cpi[a] + ((Cpi[b] - Cpi[a]) * (y - a) / (b - a));
    }

    /// <summary>Worldwide box office in today's money, null if unknown.</summary>
    private double? Box(string t)
    {
        if (!_data.Films.TryGetValue(t, out FilmExtra? e) || !(e.Revenue >= BoxMin) || e.Release is not { Length: >= 4 } rel || !int.TryParse(rel[..4], NumberStyles.None, CultureInfo.InvariantCulture, out int y)) return null;
        return e.Revenue * CpiOf(_year) / CpiOf(y);
    }

    private double Minutes(string title) => (Info(true, title)?.RunTimeTicks ?? 0) / 6e8;
    private static double LateHour(double h) => h < 6 ? h + 24 : h;
    private Dictionary<string, string> Films(string u) => _filmTitles.GetValueOrDefault(u) ?? [];

    private void InitMovies(HashSet<string> prevMovies)
    {
        foreach (Viewing v in _v)
        {
            if (!v.IsMovie || !v.Seen || Minutes(v.Title) < _set.FilmMinMinutes) continue;
            if (!_films.TryGetValue(v.User, out var l)) { _films[v.User] = l = []; _filmTitles[v.User] = []; _filmOrder[v.User] = []; }
            l.Add(v); string n = Py.Norm(v.Title); if (!_filmTitles[v.User].ContainsKey(n)) _filmOrder[v.User].Add(n); _filmTitles[v.User][n] = v.Title;
        }
        foreach (var g in _films.SelectMany(x => x.Value).GroupBy(v => Py.Norm(v.Title)))
        {
            var order = g.GroupBy(v => v.User).Select(x => (At: x.Min(v => v.Start.Wall), U: x.Key)).OrderBy(x => x.At).ThenBy(x => x.U, Ord).ToList();
            _firstSeen[g.Key] = order.Select(x => x.U).ToList();
            if (order.Count == 1 || order[1].At - order[0].At >= FirstLead) _firstAlone[g.Key] = order[0].U;
        }
        _fresh = _firstSeen.Keys.Where(t => string.CompareOrdinal(_data.Films.GetValueOrDefault(t)?.Release ?? string.Empty, $"{_year - 1}-01-01") >= 0 && Box(t) > 0 && !prevMovies.Contains(t)).ToHashSet();
        foreach (string u in _comp) if (FilmStatsOf(u) is { } f) _fs[u] = f;

        _filmCount = _comp.Where(u => Films(u).Count > 0).Select(u => (Films(u).Count, u)).OrderByDescending(x => x.Item1).ThenByDescending(x => x.u, Ord).ToList();
        double tot = _filmCount.Sum(x => x.N); int sum = 0;
        _half = 0; while (_half < _filmCount.Count && sum < tot / 2) sum += _filmCount[_half++].N;
        _decades = new(_fs.Values.Where(f => f.Decade is not null).Select(f => f.Decade!.Value.Decade));
        // The biggest cinema movies of the year, only those already released at the cutoff
        string cut = Iso(DateOnly.FromDateTime(_cutoff)); _yearTop = _data.YearTop.Where(m => string.CompareOrdinal(m.Release.Length > 10 ? m.Release[..10] : m.Release, cut) <= 0).Take(YearTopSize).ToList();
        _averages = _comp.Where(u => Rated(u).Count >= RatedMin).Select(Average).ToList();
    }

    private FilmStats? FilmStatsOf(string u)
    {
        var ts = Films(u); if (ts.Count < 3) return null;
        var L = _films[u]; var order = _filmOrder[u]; var plays = new Counter<string>(L.Select(v => Py.Norm(v.Title)));
        var bx = order.Where(t => Box(t) > 0).ToDictionary(t => t, t => Box(t)!.Value);
        var small = bx.Where(x => x.Value < SmallMovie && _cutoff.Date.Subtract(DateTime.Parse(_data.Films[x.Key].Release![..10], CultureInfo.InvariantCulture)).Days >= BoxSettledDays).Select(x => x.Key).ToList();
        long? Share(int n) => bx.Count >= BoxMoviesMin ? Py.Round(100.0 * n / bx.Count) : null;
        var wd = new Counter<int>(L.Select(v => ((int)v.Start.Wall.DayOfWeek + 6) % 7)).MostCommon()[0];
        var hrs = L.Select(v => LateHour(v.Start.Wall.Hour + (v.Start.Wall.Minute / 60.0))).Order().ToList();
        var years = order.Where(t => Info(true, ts[t])?.ProductionYear is > 0).Select(t => (T: t, Y: Info(true, ts[t])!.ProductionYear!.Value)).ToList();
        var top = plays.Items.OrderByDescending(x => x.N).ThenByDescending(x => x.Key, Ord).First();
        string lg = order.OrderByDescending(t => Minutes(ts[t])).ThenByDescending(t => t, Ord).First();
        var fr = _fresh.Where(ts.ContainsKey).OrderByDescending(t => Box(t)).ThenBy(t => t, Ord).ToList();
        int Age(string t) => Box(t) > 0 ? Math.Min(2, Math.Max(0, _year - int.Parse(_data.Films[t].Release![..4], CultureInfo.InvariantCulture))) : 3;
        (int, long)? decade = null; (string, int)? oldest = null;
        if (years.Count > 0)
        {
            var d = new Counter<int>(years.Select(x => x.Y / 10 * 10)).MostCommon()[0]; decade = (d.Key, Py.Round(100 * d.N / years.Count));
            var o = years.OrderBy(x => x.Y).ThenBy(x => x.T, Ord).First(); oldest = (ts[o.T], o.Y);
        }
        return new FilmStats
        {
            Rewatch = (ts[top.Key], (int)top.N), Longest = (ts[lg], Py.Round(Minutes(ts[lg]))), Oldest = oldest, Decade = decade,
            FreshFirst = fr.Where(t => _firstAlone.GetValueOrDefault(t) == u).Select(t => ts[t]).ToList(), FreshTop3 = fr.Where(t => _firstSeen[t].Take(3).Contains(u)).Select(t => ts[t]).ToList(), FreshSeen = fr.Count,
            BlockbusterPct = Share(bx.Count(x => x.Value >= Blockbuster)), TopHit = bx.Count > 0 ? ts[bx.OrderByDescending(x => x.Value).ThenByDescending(x => x.Key, Ord).First().Key] : null,
            SmallPct = Share(small.Count), SmallEx = small.OrderByDescending(t => _data.Films[t].ImdbVotes ?? 0).ThenBy(t => t, Ord).Take(1).Select(t => ts[t]).ToList(),   // the best known one
            Weekday = (wd.Key, Py.Round(100 * wd.N / L.Count)), Hour = hrs[hrs.Count / 2] % 24, Late = Py.Round(100.0 * hrs.Count(h => h >= 23) / hrs.Count),
            // nobody else watched it: movies of this year first, then last year's, then older ones; the biggest cinema hits first within each group
            Solo = order.Where(t => _firstSeen[t].Count == 1).OrderBy(Age).ThenByDescending(t => Box(t) ?? 0).ThenBy(t => t, Ord).Select(t => ts[t]).ToList(),
        };
    }

    /// <summary>How many of the biggest movies of the year the user watched, and the biggest one that is missing. Compared by TMDB id, titles differ in spelling.</summary>
    private (int N, string? Missing) YearTop(string u)
    {
        var ids = Films(u).Keys.Select(t => _data.Films.GetValueOrDefault(t)?.Tmdb).ToHashSet(); var missing = _yearTop.Where(m => !ids.Contains(m.Tmdb)).ToList();
        return (_yearTop.Count - missing.Count, missing.Count > 0 ? string.Concat(missing[0].Title.Where(c => c is not ('“' or '”' or '„'))) : null);
    }

    private static D Fact(string k, bool ok, double score, D more) => Merge(new D { ["k"] = k, ["ok"] = ok, ["score"] = score }, more);
    private static void RoundScores(List<D> facts) { foreach (D x in facts) x["score"] = Py.Round((double)x["score"]!, 2); }

    private List<D>? FilmFacts(string u)
    {
        if (!_fs.TryGetValue(u, out FilmStats? f)) return null;
        double Beats(Func<FilmStats, double?> get, bool low = false)   // share of the others one is ahead of
        {
            double? me = get(f); var xs = _fs.Where(x => x.Key != u).Select(x => get(x.Value)).Where(x => x is not null).ToList();
            return me is null || xs.Count == 0 ? 0 : (double)xs.Count(x => low ? x > me : x < me) / xs.Count;
        }
        int rank = _filmCount.FindIndex(x => x.U == u) + 1; double tot = Math.Max(1, _filmCount.Sum(x => x.N));
        var (yt, missing) = YearTop(u); var others = _fs.Keys.Where(x => x != u).Select(x => YearTop(x).N).ToList();
        double Med(Func<FilmStats, double> g) => Py.Median(_fs.Values.Select(g));
        double srvHour = Med(x => LateHour(x.Hour)) % 24;
        var facts = new List<D>
        {
            Fact("rewatch", f.Rewatch.Plays >= 2, .8 + (.2 * Beats(s => s.Rewatch.Plays)), new D { ["title"] = f.Rewatch.Title, ["plays"] = f.Rewatch.Plays }),
            Fact("longest", true, Beats(s => s.Longest.Min), new D { ["title"] = f.Longest.Title, ["min"] = f.Longest.Min }),
            Fact("oldest", f.Oldest is not null, Beats(s => s.Oldest?.Year, low: true), new D { ["title"] = f.Oldest?.Title, ["year"] = f.Oldest?.Year }),
            Fact("decade", f.Decade is not null, 1 - (_decades[f.Decade?.Decade ?? 0] / Math.Max(1, _decades.Values.Sum())), new D { ["decade"] = f.Decade?.Decade, ["pct"] = f.Decade?.Pct ?? 0 }),
            Fact("fresh", f.FreshFirst.Count >= 1, Beats(s => s.FreshFirst.Count), new D { ["first"] = f.FreshFirst.Count, ["top3"] = f.FreshTop3.Count, ["seen"] = f.FreshSeen, ["examples"] = f.FreshFirst.Take(2).ToList() }),
            Fact("blockbuster", (f.BlockbusterPct ?? 0) >= BlockbusterShare, .8 + (.2 * ((f.BlockbusterPct ?? 0) - BlockbusterShare) / (100 - BlockbusterShare)), new D { ["pct"] = f.BlockbusterPct, ["title"] = f.TopHit }),
            Fact("small", (f.SmallPct ?? 0) >= SmallShare, .8 + (.2 * Math.Min(1, ((f.SmallPct ?? 0) - SmallShare) / 40)), new D { ["pct"] = f.SmallPct, ["examples"] = f.SmallEx }),
            Fact("when", true, Math.Max(Beats(s => s.Weekday.Pct), Beats(s => LateHour(s.Hour))), new D
            {
                ["wday"] = f.Weekday.Day, ["wday_pct"] = f.Weekday.Pct, ["hour"] = Py.Round(f.Hour, 2), ["late"] = f.Late,
                ["srv_wday_pct"] = Py.Round(Med(s => s.Weekday.Pct)), ["srv_hour"] = Py.Round(srvHour, 2), ["srv_late"] = Py.Round(Med(s => s.Late)),
            }),
            Fact("solo", f.Solo.Count >= 1, Beats(s => s.Solo.Count), new D { ["count"] = f.Solo.Count, ["examples"] = f.Solo.Take(2).ToList() }),
            Fact("year_top", _yearTop.Count == YearTopSize && yt >= YearTopMin, .7 + (.3 * others.Count(x => x < yt) / Math.Max(1, others.Count)), new D { ["count"] = yt, ["of"] = YearTopSize, ["missing"] = missing }),
            Fact("conc", rank > 0, rank > 0 && rank <= _half ? .9 : .5, new D
            {
                ["rank"] = rank > 0 ? rank : null, ["top1"] = _filmCount.Count > 0 ? Py.Round(100 * _filmCount[0].N / tot) : 0, ["top3"] = Py.Round(100 * _filmCount.Take(3).Sum(x => x.N) / tot), ["half"] = _half,
                ["users"] = _filmCount.Count, ["films"] = (int)tot,
            }),
        };
        RoundScores(facts);   // movies: before choosing, series: after it
        var ok = facts.Where(x => (bool)x["ok"]!).OrderByDescending(x => (double)x["score"]!).ToList();
        var pick = ok.Where(x => (double)x["score"]! >= .75).Take(3).ToList();
        pick.AddRange(ok.Except(pick).Take(Math.Max(0, 2 - pick.Count)).ToList());
        return Chosen(facts, pick);
    }

    private static List<D> Chosen(List<D> facts, List<D> pick)
    {
        foreach (D x in facts) x["chosen"] = pick.Contains(x);
        return facts.OrderBy(x => !(bool)x["chosen"]!).ThenByDescending(x => (double)x["score"]!).ToList();
    }

    private List<string> Rated(string u) => Films(u).Keys.Where(t => _data.Films.TryGetValue(t, out FilmExtra? e) && e.ImdbVotes >= RatingVotes && e.Imdb > 0).ToList();
    private double Average(string u) => Py.Mean(Rated(u).Select(t => _data.Films[t].Imdb!.Value).ToList());

    private D? Ratings(string u)
    {
        var ts = Rated(u).OrderByDescending(t => _data.Films[t].Imdb).ThenByDescending(t => _data.Films[t].ImdbVotes).ThenBy(t => t, Ord).ToList();
        if (ts.Count < RatedMin) return null;
        FilmExtra E(string t) => _data.Films[t];
        D Show(string t) => new() { ["title"] = Films(u)[t], ["imdb"] = E(t).Imdb, ["poster"] = _movieInfo.GetValueOrDefault(t)?.Id };
        var rt = ts.Where(t => E(t).Rt is not null).ToList();
        string? split = rt.Where(t => E(t).Rt < 50 && E(t).RtAudience > 0 && t != ts[0] && t != ts[^1]).OrderByDescending(t => E(t).RtAudience - E(t).Rt).ThenByDescending(t => t, Ord).FirstOrDefault();
        var r = new D { ["avg"] = Py.Round(Average(u), 1), ["median"] = _averages.Count > 0 ? Py.Round(Py.Median(_averages), 1) : null, ["best"] = Show(ts[0]), ["worst"] = Show(ts[^1]) };
        if (rt.Count >= RatedMin) r["fresh_pct"] = Py.Round(100.0 * rt.Count(t => E(t).Rt >= RtFresh) / rt.Count);
        if (split is not null && E(split).RtAudience - E(split).Rt >= SplitMin) r["split"] = new D { ["title"] = Films(u)[split], ["critics"] = E(split).Rt, ["audience"] = E(split).RtAudience };
        return r;
    }
}
