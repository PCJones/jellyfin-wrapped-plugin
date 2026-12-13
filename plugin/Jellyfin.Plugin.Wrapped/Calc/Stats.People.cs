namespace Jellyfin.Plugin.Wrapped.Calc;

using D = Dictionary<string, object?>;

// Requests, gift, match, compare user and watch parties.
internal sealed partial class Stats
{
    private const int TogetherMinutes = 5;   // the same title started within so many minutes = watched together; chained, so a late joiner still counts
    private const int PartyMin = 5;          // at least this many together, and one person who was there this often (filters coincidences)

    private sealed record Party(Dictionary<string, Viewing> Who, string Title, DateOnly Day);
    private sealed record Gift(Dictionary<string, Dictionary<string, (double H, HashSet<string> Users)>> ByOwner, Dictionary<string, double> Hours);

    private readonly Groups<string, Request> _reqBy = new();
    private readonly Dictionary<Request, string> _reqTitle = [];
    private readonly Dictionary<string, HashSet<string>> _startedTitles = [];
    private readonly Dictionary<string, Gift> _gift = [];
    private readonly Dictionary<string, bool> _isMovie = [];
    private readonly Dictionary<(string, TitleKey), double> _titleHours = [];
    private readonly List<Party> _parties = [];
    private Dictionary<string, double> _requests = [], _overlap = [];

    private void InitPeople()
    {
        string year = Y(_year);
        var all = _data.Requests.OrderBy(r => r.CreatedAt, Ord).ToList();
        string? Who(Request r) => string.IsNullOrEmpty(r.RequestedBy?.JellyfinUsername) ? null : r.RequestedBy.JellyfinUsername.ToLowerInvariant();
        var first = new Dictionary<string, string>(); var firstNow = new Dictionary<string, string>(); var before = new HashSet<string>();
        foreach (Request r in all)
        {
            if (Who(r) is not { } who) continue;
            string? title = r.Media.JellyfinMediaId is { Length: > 0 } id && _data.Meta.Items.TryGetValue(id, out MetaItem? it) ? it.Name : null;
            if (r.CreatedAt.StartsWith(year, StringComparison.Ordinal)) _reqBy.Add(who, r);
            if (string.IsNullOrEmpty(title)) continue;
            _reqTitle[r] = title; first.TryAdd(Py.Norm(title), who);
            if (string.CompareOrdinal(r.CreatedAt[..4], year) < 0) before.Add(Py.Norm(title));
        }
        // Only titles nobody had requested before, so this is always a part of "all" (a new season of an old request does not count)
        foreach (Request r in all)
            if (_reqTitle.TryGetValue(r, out string? t) && r.CreatedAt.StartsWith(year, StringComparison.Ordinal) && !before.Contains(Py.Norm(t))) firstNow.TryAdd(Py.Norm(t), Who(r)!);

        // Titles a user has at least started (5+ minutes) according to Jellyfin's own log: never claim "you never watched this" for them
        var names = _data.Items.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => string.IsNullOrEmpty(g.Last().SeriesName) ? g.Last().Name : g.Last().SeriesName);
        var uid = new Dictionary<string, string>(); foreach (string u in _users) { uid[_jf[u.ToLowerInvariant()].Id] = u; _startedTitles[u] = []; }
        foreach (LogEntry x in _data.Log)
            if (x.Secs >= 300 && uid.TryGetValue(x.User, out string? u)) _startedTitles[u].Add(Py.Norm(names.GetValueOrDefault(x.Item) is { Length: > 0 } n ? n : (x.Name ?? string.Empty).Split(" - ")[0]));
        _requests = Per(u => _reqBy[u.ToLowerInvariant()].Count);

        // Gift: hours of OTHER users this year with titles this user requested first
        _gift[year] = GiftOf(firstNow); _gift["all"] = GiftOf(first);
        foreach (Viewing v in _v) _isMovie[v.Title] = v.IsMovie;
        foreach (string u in _users) foreach (Viewing v in _vu[u]) { var k = (u, new TitleKey(v.IsMovie ? "movie" : "series", v.Title)); _titleHours[k] = _titleHours.GetValueOrDefault(k) + v.Dur; }
        if (_pc is not null) _overlap = _users.Where(u => u != _pc).ToDictionary(u => u, u => (double)_titles[u].Count(_titles[_pc].Contains));

        foreach (var (_, list) in new Groups<ItemKey, Viewing>(_users.SelectMany(u => _vu[u]), v => v.Key).Items)
        {
            var cur = new List<Viewing>();
            void Close()
            {
                var who = new Dictionary<string, Viewing>(); foreach (Viewing v in cur) who.TryAdd(v.User, v);
                if (who.Count > 1) _parties.Add(new Party(who, cur[0].Title, TvDay(cur[0].Start)));
                cur.Clear();
            }
            foreach (Viewing v in list.OrderBy(v => v.Start.Wall).ThenBy(v => v.User, Ord))
            {
                if (cur.Count > 0 && (v.Start - cur[^1].Start).TotalSeconds > TogetherMinutes * 60) Close();
                cur.Add(v);
            }
            Close();
        }
    }

    private Gift GiftOf(Dictionary<string, string> owners)
    {
        var g = new Dictionary<string, Dictionary<string, (double H, HashSet<string> Users)>>();
        foreach (Viewing v in _v)
        {
            if (!owners.TryGetValue(Py.Norm(v.Title), out string? o) || o == v.User.ToLowerInvariant()) continue;
            if (!g.TryGetValue(o, out var mine)) g[o] = mine = [];
            if (!mine.TryGetValue(v.Title, out var x)) x = (0, []);
            x.Users.Add(v.User); mine[v.Title] = (x.H + v.Dur, x.Users);
        }
        return new Gift(g, Per(u => g.TryGetValue(u.ToLowerInvariant(), out var m) ? Py.Sum(m.Values.Select(x => x.H)) : 0));
    }

    /// <summary>Titles both watched, most shared watchtime first (the smaller of the two counts).</summary>
    private List<string> Shared(string a, string b) => _titles[a].Where(_titles[b].Contains)
        .OrderByDescending(t => Math.Min(_titleHours.GetValueOrDefault((a, t)), _titleHours.GetValueOrDefault((b, t)))).ThenBy(t => t.Kind, Ord).ThenBy(t => t.Title, Ord).Select(t => t.Title).ToList();

    /// <summary>First two titles that are not from the same franchise (no longer word in common).</summary>
    private static List<string> TwoDifferent(List<string> titles)
    {
        if (titles.Count < 2) return titles;
        var w = Py.Words(titles[0], 5);
        return [titles[0], titles.Skip(1).FirstOrDefault(t => !Py.Words(t, 5).Overlaps(w)) ?? titles[1]];
    }

    private void People(string u, D T)
    {
        string me = u.ToLowerInvariant();
        if (_titles[u].Count > 0)
        {
            double Similar(string x) { int both = _titles[u].Count(_titles[x].Contains); return (double)both / (_titles[u].Count + _titles[x].Count - both); }
            var best = _comp.Where(x => x != u && _titles[x].Count > 0).Select(x => (J: Similar(x), U: x)).OrderByDescending(x => x.J).ThenByDescending(x => x.U, Ord).Take(1).ToList();
            foreach (var (j, x) in best)
            {
                var common = Shared(u, x); var three = common.Take(3).ToList();
                T["soulmate"] = new D { ["name"] = Masked(x), ["match_pct"] = Py.Round(100 * j), ["common"] = common.Count, ["is_compare_user"] = x == _pc, ["examples"] = three, ["runners_up"] = three.Skip(1).ToList() };
            }
        }
        if (PartyOf(u) is { } party) T["party"] = party;
        if (_pc is not null && u != _pc)
            T["compare"] = Merge(Merge(new D { ["name"] = Name(_pc), ["common"] = (int)_overlap[u] }, Ranked(_overlap, u)), new D { ["examples"] = Shared(u, _pc).Take(3).ToList() });

        var rq = _reqBy[me];
        if (rq.Count > 0)
        {
            var known = _titles[u].Select(t => t.Title).Concat(_vu[u].Select(v => v.Title)).Concat(_past.Values.SelectMany(p => p.V[u]).Select(v => v.Title)).Select(Py.Norm).Concat(_startedTitles[u]).ToHashSet();
            bool Available(Request r) => _reqTitle.ContainsKey(r) && r.Media.Status is 4 or 5;
            // examples: the biggest cinema hits first, everything without box office stays behind them in request order
            var unseen = rq.Where(r => Available(r) && !known.Contains(Py.Norm(_reqTitle[r]))).ToList();
            // everybody gets some days to watch it, counted from the moment it was requested AND available
            bool HadTime(Request r) => new[] { Moment.TryParse(r.CreatedAt), Moment.TryParse(r.Media.MediaAddedAt) }.All(t => t is null || (_cutoffUtc - t.Value.Utc).TotalDays >= _set.RequestDays);
            var never = unseen.Where(HadTime).Select(r => _reqTitle[r]).OrderByDescending(t => Box(Py.Norm(t)) ?? 0).ToList();
            T["requests"] = Merge(Merge(new D { ["count"] = rq.Count, ["movies"] = rq.Count(r => r.Type == "movie"), ["tv"] = rq.Count(r => r.Type == "tv") }, Ranked(_requests, u)),
                new D { ["never_watched"] = never.Count, ["never_examples"] = TwoDifferent(never), ["watched_all"] = unseen.Count == 0 && rq.All(r => _reqTitle.ContainsKey(r) && Available(r)) });
        }
        var gifts = new D();
        foreach (var (k, g) in _gift)
        {
            if (!g.ByOwner.TryGetValue(me, out var mine) || g.Hours[u] < 1) continue;
            gifts[k] = Merge(Merge(new D { ["hours"] = Py.Round(g.Hours[u]), ["users"] = mine.Values.SelectMany(x => x.Users).Distinct().Count() }, Ranked(g.Hours, u)), new D
            {
                ["list"] = mine.Where(x => x.Value.H >= 1).OrderByDescending(x => x.Value.H).ThenBy(x => x.Key, Ord).Take(10)
                    .Select(x => new D { ["title"] = x.Key, ["hours"] = Py.Round(x.Value.H), ["users"] = x.Value.Users.Count, ["poster"] = Info(_isMovie.GetValueOrDefault(x.Key), x.Key)?.Id }).ToList(),
            });
        }
        if (gifts.Count > 0) { if (gifts.TryGetValue(Y(_year), out object? now)) gifts["recent"] = now; T["gift"] = gifts; }
    }

    private D? PartyOf(string u)
    {
        var P = _parties.Where(p => p.Who.ContainsKey(u)).ToList();
        var with = new Counter<string>(P.SelectMany(p => p.Who.Keys).Where(x => x != u));
        var best = with.Items.OrderByDescending(x => x.N).ThenBy(x => x.Key, Ord).Select(x => x.Key).ToList();
        if (P.Count < PartyMin || with[best[0]] < PartyMin) return null;
        static string Common(IEnumerable<string> ts) => new Counter<string>(ts).Items.OrderByDescending(x => x.N).ThenBy(x => x.Key, Ord).First().Key;
        static string GroupId(IEnumerable<string> who) => string.Join('\n', who.Order(Ord));
        double h = Py.Sum(P.Select(p => p.Who[u].Dur));
        var r = new D
        {
            ["days"] = P.Select(p => p.Day).Distinct().Count(), ["count"] = P.Count, ["hours"] = Py.Round(h), ["share_pct"] = Py.Round(100 * h / _hours[u]), ["title"] = Common(P.Select(p => p.Title)),
            ["partners"] = best.Where(x => with[x] >= 2).Take(3).Select(x => new D { ["name"] = Masked(x), ["count"] = (int)with[x] }).ToList(),
        };
        var byLists = Comparer<string>.Create((a, b) => Py.CompareLists(a.Split('\n'), b.Split('\n')));
        int crew = 2;
        var groups = P.Where(p => p.Who.Count >= 3).GroupBy(p => GroupId(p.Who.Keys)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, byLists).ToList();
        if (groups.Count > 0 && groups[0].Count() >= PartyMin)   // regular group of three or more
        {
            var g = groups[0]; var who = g.Key.Split('\n'); crew = who.Length;
            r["crew"] = new D { ["size"] = crew, ["names"] = best.Where(who.Contains).Select(Masked).ToList(), ["count"] = g.Count(), ["title"] = Common(g.Select(p => p.Title)) };
        }
        int size = P.Max(p => p.Who.Count);
        if (size >= 3 && size > crew)   // biggest round: the day on which it watched the most
        {
            var g = P.Where(p => p.Who.Count == size).GroupBy(p => (p.Day, Id: GroupId(p.Who.Keys))).OrderByDescending(x => x.Count()).ThenBy(x => x.Key.Day).ThenBy(x => x.Key.Id, byLists).First(); var who = g.Key.Id.Split('\n');
            r["biggest"] = new D { ["size"] = size, ["date"] = Iso(g.Key.Day), ["names"] = best.Where(who.Contains).Select(Masked).ToList(), ["count"] = g.Count(), ["title"] = Common(g.Select(p => p.Title)) };
        }
        return r;
    }
}
