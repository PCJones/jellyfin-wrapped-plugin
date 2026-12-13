using System.Globalization;

namespace Jellyfin.Plugin.Wrapped.Calc;

using D = Dictionary<string, object?>;

// Series facts (slide "series_facts"): same idea as the movie facts.
internal sealed partial class Stats
{
    private const int SeriesFactsMinEps = 20;   // users with fewer episodes this year get no series facts
    private const int LatecomerMin = 3;         // "late": so many others had finished the series before this user started it
    private const int LateDays = 30;            // "never finished" only if nothing was watched for this long

    private static readonly TimeSpan FirstLead = TimeSpan.FromMinutes(30);   // "first on the server" needs this lead, otherwise two people just started together

    private sealed record Finished(string Title, int Eps, int Days);
    private sealed class SeriesStats
    {
        public int Done, Seasons, Episodes, Week; public Finished? Fast; public (int Eps, string Title)? Almost; public (int Eps, string Title, int Season)? Day;
        public (string Title, int Eps, int Second)? Fan; public (int N, string Title)? Trend, Late, Fresh; public List<string> Solo = [], One = []; public (int Year, string Title)? Old; public (int N, string Title) Rep;
    }

    private readonly Dictionary<string, Dictionary<(int S, int E), Item>> _eps = [];      // series → (season, episode) → item, without specials
    private readonly Dictionary<string, int> _seriesYear = [];
    private readonly Dictionary<string, List<Viewing>> _ev = [];                          // seen episodes per user, in order
    private readonly Dictionary<(string U, string T), HashSet<(int, int)>> _oldEps = [];
    private readonly Dictionary<string, Dictionary<string, DateTime>> _starts = [];       // series → user → first time ever
    private readonly Dictionary<string, List<string>> _startOrder = [];
    private readonly Dictionary<string, Dictionary<string, DateTime>> _finished = [];     // series → user → when 90 % of the episodes released until then were seen, including the newest
    private readonly Dictionary<string, Counter<string>> _counts = [];                    // series → episodes per user this year
    private readonly Dictionary<string, SeriesStats> _sf = [];
    private Dictionary<string, double> _done = [];
    private DateOnly _recorded;

    private static (int, int) Number(Viewing v) => (v.Key.Season ?? 0, v.Key.Episode ?? 0);
    private static TV GetNew<TK, TV>(Dictionary<TK, TV> d, TK k) where TK : notnull where TV : new() { if (!d.TryGetValue(k, out TV? v)) d[k] = v = new TV(); return v; }
    private Dictionary<(int S, int E), Item> Episodes(string t) => _eps.GetValueOrDefault(t) ?? [];
    private static string Day10(string? s) => s is { Length: > 10 } ? s[..10] : s ?? string.Empty;

    private void InitSeries()
    {
        foreach (Item i in _data.Items)
        {
            if (i.Type == "Series" && i.Name is not null) _seriesYear[i.Name] = i.ProductionYear ?? 0;
            if (i.Type == "Episode" && i.ParentIndexNumber is > 0 && i.IndexNumber is > 0) GetNew(_eps, i.SeriesName ?? string.Empty)[(i.ParentIndexNumber.Value, i.IndexNumber.Value)] = i;
        }
        foreach (string u in _users) _ev[u] = _vu[u].Where(v => v.Seen && !v.IsMovie).OrderBy(v => v.Start.Wall).ToList();
        var old = _pastOrder.SelectMany(y => _past[y].V.Items.SelectMany(x => x.List)).Where(v => v.Seen && !v.IsMovie).ToList();
        foreach (Viewing v in old) GetNew(_oldEps, (v.User, v.Title)).Add(Number(v));
        var all = old.Concat(_users.SelectMany(u => _ev[u])).OrderBy(v => v.Start.Wall).ToList();
        var seen = new Dictionary<(string, string), HashSet<(int, int)>>();
        foreach (Viewing v in all)
        {
            if (GetNew(_starts, v.Title).TryAdd(v.User, v.Start.Wall)) GetNew(_startOrder, v.Title).Add(v.User);
            var s = GetNew(seen, (v.User, v.Title)); s.Add(Number(v)); var eps = Episodes(v.Title); var fin = GetNew(_finished, v.Title);
            if (fin.ContainsKey(v.User) || eps.Count < 4 || s.Count < 4) continue;
            string day = Iso(v.Start.Date); var released = eps.Where(x => string.CompareOrdinal(Day10(x.Value.PremiereDate), day) <= 0).Select(x => x.Key).ToList();
            if (released.Count > 0 && s.Contains(released.Max()) && released.Count(s.Contains) >= .9 * released.Count) fin[v.User] = v.Start.Wall;
        }
        foreach (string u in _users) foreach (Viewing v in _ev[u]) GetNew(_counts, v.Title).Add(v.User);
        _recorded = _fromDay.Values.Min();   // "you were first" is only certain for series that started after recording began
        foreach (string u in _users) if (SeriesStatsOf(u) is { } s) _sf[u] = s;
        _done = Per(u => _sf.GetValueOrDefault(u)?.Done ?? 0);
    }

    private bool IsNew(string t)
    {
        var d = Episodes(t).Values.Where(i => !string.IsNullOrEmpty(i.PremiereDate)).Select(i => Day10(i.PremiereDate)).ToList();
        return d.Count > 0 && string.CompareOrdinal(d.Min(Ord), Iso(_recorded)) >= 0;
    }

    private static string Repr(string s) => s.Contains('\'') && !s.Contains('"') ? $"\"{s}\"" : "'" + s.Replace("'", "\\'", StringComparison.Ordinal) + "'";

    private SeriesStats? SeriesStatsOf(string u)
    {
        List<Viewing> L = _ev[u]; if (L.Count < SeriesFactsMinEps) return null;
        var by = new Groups<string, Viewing>(L, v => v.Title); var r = new SeriesStats(); var done = new List<Finished>(); double bestFan = 0; DateTime newest = L[^1].Start.Wall;
        bool Bigger((int N, string T)? old, int n, string t) => old is not { } o || n > o.N || (n == o.N && string.CompareOrdinal(t, o.T) > 0);
        bool Quiet(List<Viewing> vs) => (newest - vs[^1].Start.Wall).Days >= LateDays;
        HashSet<(int, int)> Ever(string t, IEnumerable<(int, int)> now) { var s = now.ToHashSet(); if (_oldEps.TryGetValue((u, t), out var o)) s.UnionWith(o); return s; }
        foreach (var (t, vs) in by.Items)
        {
            var eps = Episodes(t); var now = vs.Select(Number).ToHashSet(); var seen = Ever(t, now);
            if (eps.Count >= 4)
            {
                (int, int) last = eps.Keys.Max(); var missing = eps.Keys.Where(k => !seen.Contains(k)).ToList();
                if (seen.Contains(last) && missing.Count <= .05 * eps.Count && now.Count * 2 >= eps.Count) done.Add(new Finished(t, now.Count, TvDay(vs[^1].Start).DayNumber - TvDay(vs[0].Start).DayNumber + 1));
                if (missing.Count == 1 && missing[0] == last && eps.Count >= 6 && Quiet(vs) && Bigger(r.Almost, eps.Count, t)) r.Almost = (eps.Count, t);
            }
            var size = eps.Keys.GroupBy(k => k.S).ToDictionary(g => g.Key, g => g.Select(k => k.E).ToHashSet());
            r.Seasons += size.Count(s => s.Value.Count >= 4 && s.Value.All(e => now.Contains((s.Key, e))));
            foreach (var g in vs.GroupBy(v => (S: Number(v).Item1, Day: TvDay(v.Start))))
            {
                if (!size.TryGetValue(g.Key.S, out var es) || es.Count < 6 || !es.IsSubsetOf(g.Select(v => Number(v).Item2))) continue;
                if (r.Day is not { } o || Bigger((o.Eps, o.Title), es.Count, t) || (o.Eps == es.Count && o.Title == t && g.Key.S > o.Season)) r.Day = (es.Count, t, g.Key.S);
            }
            // biggest fan: at least 5 real viewers (5+ episodes) and clearly ahead of the second
            var top = _counts[t].Values.Where(n => n >= 5).OrderDescending().ToList();
            if (top.Count >= 5 && _counts[t][u] == top[0] && top[0] >= 1.5 * top[1])
            {
                double lead = top[0] / top[1];
                if (r.Fan is not { } o || lead > bestFan || (lead == bestFan && string.CompareOrdinal(t, o.Title) > 0)) { r.Fan = (t, (int)top[0], (int)top[1]); bestFan = lead; }
            }
            var starts = _starts[t]; string first = _startOrder[t][0]; DateTime mine = starts[u];
            int before = _finished[t].Count(x => x.Key != u && x.Value < mine);
            if (mine.Year == _year && now.Count >= SeriesMinEps && before >= LatecomerMin && Bigger(r.Late, before, t)) r.Late = (before, t);
            if (IsNew(t) && first == u && starts.All(x => x.Key == u || x.Value - mine >= FirstLead) && mine.Year == _year && starts.Count >= 4 && now.Count >= 3 && Bigger(r.Trend, starts.Count - 1, t)) r.Trend = (starts.Count - 1, t);
        }
        var fresh = new Counter<string>();
        foreach (Viewing v in L)
            if (Episodes(v.Title).GetValueOrDefault(Number(v))?.PremiereDate is { Length: >= 10 } d && v.Start.Date.DayNumber - DateOnly.ParseExact(d[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber is >= 0 and <= 2) fresh.Add(v.Title);
        if (fresh.Count > 0) r.Fresh = ((int)fresh.Values.Sum(), fresh.MostCommon()[0].Key);
        r.Done = done.Count; r.Episodes = L.Select(v => v.Key).Distinct().Count();
        r.Week = L.GroupBy(v => (ISOWeek.GetYear(v.Start.Wall), ISOWeek.GetWeekOfYear(v.Start.Wall))).Max(g => g.Select(v => v.Title).Distinct().Count());
        r.Solo = by.Items.Where(x => _starts[x.Key].Count == 1 && x.List.Select(Number).Distinct().Count() >= 3).OrderByDescending(x => x.List.Count).Select(x => x.Key).ToList();
        r.Old = by.Items.Where(x => _seriesYear.GetValueOrDefault(x.Key) > 0 && x.List.Count >= 3).Select(x => ((int, string)?)(_seriesYear[x.Key], x.Key)).OrderBy(x => x!.Value.Item1).ThenBy(x => x!.Value.Item2, Ord).FirstOrDefault();
        var rep = new Counter<(string T, int, int)>(L.Select(v => (v.Title, Number(v).Item1, Number(v).Item2))).Items.OrderByDescending(x => x.N).ThenByDescending(x => $"({Repr(x.Key.T)}, {x.Key.Item2}, {x.Key.Item3})", Ord).First();
        r.Rep = ((int)rep.N, rep.Key.T);
        r.One = by.Items.Where(x => Ever(x.Key, x.List.Select(Number)).Count == 1 && Episodes(x.Key).Count >= 6 && Quiet(x.List)).OrderByDescending(x => _starts[x.Key].Count).Select(x => x.Key).ToList();
        r.Fast = done.Where(d => d.Eps >= 8).OrderByDescending(d => (double)d.Eps / d.Days).ThenByDescending(d => d.Eps).FirstOrDefault();
        return r;
    }

    private List<D> SeriesFacts(string u, SeriesStats f, D? prev)
    {
        double Beats(Func<SeriesStats, double?> get, bool low = false)
        {
            double? me = get(f); var xs = _sf.Where(x => x.Key != u && _compSet.Contains(x.Key)).Select(x => get(x.Value)).Where(x => x is not null).ToList();
            return me is null || xs.Count == 0 ? 0 : (double)xs.Count(x => low ? x > me : x < me) / xs.Count;
        }
        bool hasPrev = prev is not null && (int)prev["eps"]! >= 10 && (double)prev["hours"]! >= 5;
        var facts = new List<D>   // rare and funny ones start high, common ones have to stand out
        {
            Fact("trend", f.Trend is not null, .95, new D { ["title"] = f.Trend?.Title, ["followers"] = f.Trend?.N }),
            Fact("fan", f.Fan is not null, .93, new D { ["title"] = f.Fan?.Title, ["eps"] = f.Fan?.Eps, ["second"] = f.Fan?.Second }),
            Fact("almost", f.Almost is not null, .85, new D { ["title"] = f.Almost?.Title, ["eps"] = f.Almost?.Eps }),
            Fact("late", f.Late is not null, .7 + (.25 * Beats(s => s.Late?.N)), new D { ["title"] = f.Late?.Title, ["count"] = f.Late?.N }),
            Fact("season_day", f.Day is not null, .78 + (.2 * Beats(s => s.Day?.Eps)), new D { ["title"] = f.Day?.Title, ["season"] = f.Day?.Season, ["eps"] = f.Day?.Eps }),
            Fact("repeat", f.Rep.N >= 3, .75 + (.2 * Beats(s => s.Rep.N)), new D { ["title"] = f.Rep.Title, ["plays"] = f.Rep.N }),
            Fact("prev", hasPrev, .8, prev is null ? new D { ["title"] = null } : new D { ["title"] = prev["title"], ["eps"] = prev["eps"], ["eps_now"] = prev["eps_now"] }),
            Fact("fresh", f.Fresh?.N >= 5, Beats(s => s.Fresh?.N), new D { ["title"] = f.Fresh?.Title, ["count"] = f.Fresh?.N }),
            Fact("week", f.Week >= 5, Beats(s => s.Week), new D { ["title"] = null, ["count"] = f.Week }),
            Fact("fast", f.Fast is not null, Beats(s => s.Fast is { } x ? (double)x.Eps / x.Days : null), f.Fast is null ? new D { ["title"] = null } : new D { ["title"] = f.Fast.Title, ["eps"] = f.Fast.Eps, ["days"] = f.Fast.Days }),
            Fact("solo", f.Solo.Count > 0, .95 * Beats(s => s.Solo.Count), new D { ["title"] = null, ["count"] = f.Solo.Count, ["examples"] = f.Solo.Take(2).ToList() }),
            Fact("oldest", f.Old?.Year < 2000, .95 * Beats(s => s.Old?.Year, low: true), new D { ["title"] = f.Old?.Title, ["year"] = f.Old?.Year }),
            Fact("one_episode", f.One.Count > 0, 0, new D { ["title"] = null, ["count"] = f.One.Count, ["examples"] = f.One.Take(2).ToList() }),   // filler only
        };
        var pick = new List<D>(); var used = new HashSet<string>();
        foreach (D x in facts.Where(x => (bool)x["ok"]!).OrderByDescending(x => (double)x["score"]!))
        {
            if (pick.Count == 3 || (pick.Count == 2 && (double)x["score"]! < .75)) break;
            if (x["title"] is string t && !used.Add(t)) continue;   // never the same series twice
            pick.Add(x);
        }
        RoundScores(facts);
        return Chosen(facts, pick);
    }
}
