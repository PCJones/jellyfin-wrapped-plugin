using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Wrapped.Calc;

/// <summary>Identifies an episode or movie.</summary>
internal readonly record struct ItemKey(string Type, string? Show, int? Season, int? Episode, string? Movie, int? Year);

/// <summary>One cleaned playback session.</summary>
internal sealed class Session
{
    public required RawPlay Raw;
    public required string User, Type, Title;
    public string? Show;
    public int? Season, Episode, Year;
    public double Dur;          // hours
    public double? Runtime;     // ms
    public Moment T0, T1;
    public ItemKey Key;
    public bool Live => !Raw.StartedAt.EndsWith(".000Z", StringComparison.Ordinal);   // recorded live by Tracearr (imports only have full seconds)
}

/// <summary>One viewing: all sessions of a title that belong together.</summary>
internal sealed class Viewing
{
    public required string User, Title, Type;
    public ItemKey Key;
    public Moment Start, Last;
    public double Dur;
    public double? Rt;          // runtime in hours
    public bool Done, EndPos, Seen;
    public bool IsMovie => Type == "movie";
    public (int?, int?) No => (Key.Season, Key.Episode);
}

/// <summary>
/// Cleaning rules:
/// 0. Gaps: Jellyfin's playback log replaces or adds a title of a user if Tracearr has less than 30 % of it, the log 70–130 % and Jellyfin marks it as played.
/// 1. Less than 2 minutes → dropped. 2. More than 1.5× the runtime → dropped. 3. Live TV, intros, trailers → dropped.
/// 4. Simultaneous sessions of the same user and title: overlap counts once.
/// 5. Autoplay ghosts: seamless chain of 4+ episodes; if one of them is started again within 36 h, the rest of the chain from there is dropped.
/// 6. Sessions → viewings: a new one starts when the last was finished and 6 h have passed (or the new one is complete itself), or when a live session starts at the beginning.
/// 7. Seen = 76 % played, or (live) end position at 79 %.
/// </summary>
internal sealed partial class Cleaner
{
    private const double SeenShare = 0.76, DoneShare = 0.79;
    private readonly DataSet _data;
    private readonly TimeZoneInfo _tz;
    private readonly List<RawPlay> _raw;
    private readonly Dictionary<(string, int?, int?), double> _episodes = [];
    private readonly Dictionary<string, double> _movies = [];

    public Cleaner(DataSet data, TimeZoneInfo tz)
    {
        _data = data; _tz = tz;
        foreach (Item i in data.Items)
        {
            if (i.RunTimeTicks is not > 0) continue;
            double rt = i.RunTimeTicks.Value / 1e7 * 1000;
            if (i.Type == "Episode") _episodes[(Py.Norm(i.SeriesName), i.ParentIndexNumber, i.IndexNumber)] = rt;
            else if (i.Type == "Movie") { string n = Py.Norm(i.Name); _movies[n] = Math.Max(rt, _movies.GetValueOrDefault(n)); }
        }
        _raw = FillGaps();
    }

    public int GapNew { get; private set; }
    public int GapReplaced { get; private set; }

    [GeneratedRegex(@"^(.*?) - s(\d+)e(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpisodeTitle();

    private static int? Num(string s) => int.Parse(s, CultureInfo.InvariantCulture);

    private List<RawPlay> FillGaps()
    {
        Moment end = _data.Plays.Select(x => Moment.Parse(x.StartedAt)).Aggregate((a, b) => b > a ? b : a);
        var names = _data.Meta.Users.ToDictionary(u => u.Value.Id.Replace("-", string.Empty, StringComparison.Ordinal), u => u.Key);
        var byId = new Dictionary<string, Item>(); foreach (Item i in _data.Items) byId[i.Id] = i;
        var tr = new Dictionary<(string, ItemKey), (long Ms, List<RawPlay> List)>();
        foreach (RawPlay x in _data.Plays)
        {
            if (x.User is null || x.MediaType is not ("movie" or "episode") || !(Moment.Parse(x.StartedAt) < end)) continue;
            ItemKey key;
            if (x.MediaType == "movie") key = new ItemKey("m", null, null, null, Py.Norm(x.MediaTitle), null);
            else
            {
                string? sh = x.ShowTitle; int? se = x.SeasonNumber, ep = x.EpisodeNumber;
                if (string.IsNullOrEmpty(sh) && EpisodeTitle().Match(x.MediaTitle ?? string.Empty) is { Success: true } m) { sh = m.Groups[1].Value; se = Num(m.Groups[2].Value); ep = Num(m.Groups[3].Value); }
                key = new ItemKey("e", Py.Norm(sh), se ?? 0, ep ?? 0, null, null);
            }
            var k = (x.User.Username.ToLowerInvariant(), key);
            if (!tr.TryGetValue(k, out var t)) t = (0, []);
            t.List.Add(x); tr[k] = (t.Ms + (x.DurationMs ?? 0), t.List);
        }
        var log = new Dictionary<(string, ItemKey), (long Ms, Moment T0, Item I, string U, LogEntry R)>(); var order = new List<(string, ItemKey)>();
        foreach (LogEntry r in _data.Log)
        {
            if (!byId.TryGetValue(r.Item, out Item? i) || !names.TryGetValue(r.User.Replace("-", string.Empty, StringComparison.Ordinal), out string? u) || i.Type is not ("Movie" or "Episode") || i.RunTimeTicks is not > 0) continue;
            Moment t0 = Moment.FromWall(DateTime.Parse(r.Date[..19], CultureInfo.InvariantCulture), _tz);
            if (!(t0 < end)) continue;
            var k = (u.ToLowerInvariant(), i.Type == "Movie" ? new ItemKey("m", null, null, null, Py.Norm(i.Name), null) : new ItemKey("e", Py.Norm(i.SeriesName), i.ParentIndexNumber ?? 0, i.IndexNumber ?? 0, null, null));
            if (log.TryGetValue(k, out var p)) log[k] = (p.Ms + ((r.Secs ?? 0) * 1000), t0 < p.T0 ? t0 : p.T0, i, u, r);
            else { log[k] = ((r.Secs ?? 0) * 1000, t0, i, u, r); order.Add(k); }
        }
        var add = new List<RawPlay>(); var drop = new HashSet<RawPlay>(ReferenceEqualityComparer.Instance);
        foreach (var k in order)
        {
            var (ms, t0, i, u, r) = log[k]; double rt = i.RunTimeTicks!.Value / 1e4; bool had = tr.TryGetValue(k, out var t);
            if (!((had ? t.Ms : 0) < .3 * rt && .7 * rt <= ms && ms <= 1.3 * rt && _data.Played.TryGetValue(r.User.Replace("-", string.Empty, StringComparison.Ordinal), out var pl) && pl.Contains(i.Id))) continue;
            double d = Math.Min(ms, rt); string Iso(DateTime x) => x.ToString("yyyy-MM-ddTHH:mm:ss.000Z", CultureInfo.InvariantCulture);
            add.Add(new RawPlay
            {
                StartedAt = Iso(t0.Utc), StoppedAt = Iso(t0.Utc + Moment.Hours(d / 3.6e6)), DurationMs = (long)d, ProgressMs = (long)d, TotalDurationMs = (long)rt, Watched = true,
                MediaType = i.Type == "Movie" ? "movie" : "episode", MediaTitle = i.Name, ShowTitle = i.SeriesName, SeasonNumber = i.ParentIndexNumber, EpisodeNumber = i.IndexNumber,
                Year = i.Type == "Movie" ? i.ProductionYear : null, User = new RawUser { Username = u }, Player = r.Device, Platform = r.Client,
            });
            if (had) { drop.UnionWith(t.List); GapReplaced++; } else GapNew++;
        }
        return [.. _data.Plays.Where(x => !drop.Contains(x)), .. add];
    }

    /// <summary>Cleaned sessions of a year, optionally only up to the same moment of the year as <paramref name="until"/>.</summary>
    public List<Session> Load(int year, DateTime? until = null)
    {
        var keep = new List<Session>();
        foreach (RawPlay x in _raw)
        {
            Moment t0 = Moment.Parse(x.StartedAt).ToLocal(_tz); DateTime w = t0.Wall;
            if (w.Year != year || x.User is null) continue;
            if (until is { } z && (w.Month, w.Day, w.Hour, w.Minute).CompareTo((z.Month, z.Day, z.Hour, z.Minute)) > 0) continue;
            long dur = x.DurationMs ?? 0;
            if ((x.MediaTitle ?? string.Empty).StartsWith("LIVE:", StringComparison.Ordinal) || x.MediaType is not ("movie" or "episode") || dur < 120000) continue;
            string? show = x.ShowTitle; int? se = x.SeasonNumber, ep = x.EpisodeNumber;
            if (x.MediaType == "episode" && string.IsNullOrEmpty(show) && EpisodeTitle().Match(x.MediaTitle ?? string.Empty) is { Success: true } m)
            {
                show = m.Groups[1].Value; if (se is null or 0) se = Num(m.Groups[2].Value); if (ep is null or 0) ep = Num(m.Groups[3].Value);
            }
            double? rt = x.TotalDurationMs is > 0 ? x.TotalDurationMs : null;
            if (rt is null && x.MediaType == "episode" && _episodes.TryGetValue((Py.Norm(show), se, ep), out double r1)) rt = r1;
            if (rt is null && x.MediaType == "movie" && _movies.TryGetValue(Py.Norm(x.MediaTitle), out double r2)) rt = r2;
            if (rt is { } rr && dur > 1.5 * rr) continue;
            keep.Add(new Session
            {
                Raw = x, User = x.User.Username, Type = x.MediaType, Title = (x.MediaType == "episode" ? show : x.MediaTitle) ?? string.Empty, Show = show, Season = se, Episode = ep, Year = x.Year,
                Dur = dur / 3.6e6, Runtime = rt, T0 = t0, T1 = string.IsNullOrEmpty(x.StoppedAt) ? Moment.FromUtc(Moment.Parse(x.StartedAt).Utc.AddMilliseconds(dur)) : Moment.Parse(x.StoppedAt),
            });
        }
        // Year of a movie: filled in when the import has none and it is unambiguous
        var years = new Dictionary<string, HashSet<int>>();
        foreach (Session x in keep) if (x.Type == "movie" && x.Year is > 0) { string n = Py.Norm(x.Title); if (!years.TryGetValue(n, out var s)) years[n] = s = []; s.Add(x.Year.Value); }
        foreach (Session x in keep)
        {
            bool mov = x.Type == "movie"; string? n = mov ? Py.Norm(x.Title) : null;
            if (mov && x.Year is null or 0 && years.TryGetValue(n ?? string.Empty, out var s) && s.Count == 1) x.Year = s.First();
            x.Key = new ItemKey(x.Type, x.Show, x.Season, x.Episode, n, mov ? x.Year : null);
        }
        var gone = Ghosts(keep);
        keep = keep.Where(x => !gone.Contains(x)).ToList();
        foreach (var (_, list) in new Groups<(string, ItemKey), Session>(keep, x => (x.User, x.Key)).Items)
        {
            Moment? end = null;
            foreach (Session x in list.Order(ByStart).ToList())
            {
                Moment played = x.T0.Add(Moment.Hours(x.Dur), _tz), pend = played < x.T1 ? played : x.T1;
                if (end is { } e && x.T0 < e) x.Dur = Math.Max(0, x.Dur - ((pend < e ? pend : e) - x.T0).TotalHours);
                end = end is { } e2 && !(pend > e2) ? e2 : pend;
            }
        }
        return keep.Where(x => x.Dur > 0).ToList();
    }

    private static readonly Comparer<Session> ByStart = Comparer<Session>.Create((a, b) => a.T0.Wall.CompareTo(b.T0.Wall));

    private static HashSet<Session> Ghosts(List<Session> all)
    {
        var gone = new HashSet<Session>(ReferenceEqualityComparer.Instance);
        foreach (var (_, unsorted) in new Groups<string, Session>(all.Where(x => x.Type == "episode"), x => x.User).Items)
        {
            var list = unsorted.Order(ByStart).ToList();
            foreach (var (_, dev) in new Groups<string, Session>(list, x => x.Raw.Player ?? string.Empty).Items)
            {
                var chains = new List<List<Session>> { new() { dev[0] } };
                foreach (var (a, b) in dev.Zip(dev.Skip(1)))
                {
                    double gap = (b.T0 - a.T1).TotalSeconds;
                    bool noPause = (a.T1 - a.T0).TotalSeconds <= (a.Dur * 3600) + 300;
                    if (b.Title == a.Title && noPause && gap >= 0 && gap < 180) chains[^1].Add(b); else chains.Add([b]);
                }
                foreach (var c in chains.Where(c => c.Count >= 4))
                {
                    var pos = new Dictionary<ItemKey, int>(); for (int i = 0; i < c.Count; i++) pos[c[i].Key] = i;
                    Moment end = Moment.FromUtc(c[^1].T1.Utc.AddDays(1.5)), start = c[0].T0;
                    var later = list.Where(x => !c.Contains(x) && x.T0 > start && x.T0 < end && pos.TryGetValue(x.Key, out int p) && x.T0 > c[p].T1).ToList();
                    if (later.Count > 0) gone.UnionWith(c.Skip(later.Min(x => pos[x.Key])));
                }
            }
        }
        return gone;
    }

    public static List<Viewing> Viewings(List<Session> sessions)
    {
        var res = new List<Viewing>();
        foreach (var (k, list) in new Groups<(string User, ItemKey Key), Session>(sessions, x => (x.User, x.Key)).Items)
        {
            Viewing? cur = null;
            foreach (Session x in list.Order(ByStart))
            {
                long prog = x.Raw.ProgressMs ?? 0;
                bool full = x.Runtime is > 0 && x.Dur >= DoneShare * x.Runtime / 3.6e6;
                bool restart = x.Live && prog - (x.Raw.DurationMs ?? 0) < 120000 && cur is not null;
                if (cur is null || restart || (cur.Done && (x.T0 - cur.Last >= TimeSpan.FromHours(6) || full)))
                {
                    cur = new Viewing { User = k.User, Key = k.Key, Title = x.Title, Type = x.Type, Start = x.T0, Rt = x.Runtime is > 0 ? x.Runtime / 3.6e6 : null };
                    res.Add(cur);
                }
                cur.Dur += x.Dur;
                cur.EndPos |= x.Live && x.Runtime is > 0 && prog >= DoneShare * x.Runtime;
                cur.Done |= x.Raw.Watched == true || (x.Runtime is > 0 && cur.Dur >= DoneShare * x.Runtime / 3.6e6) || cur.EndPos;
                cur.Last = x.T1;
            }
        }
        foreach (Viewing v in res) v.Seen = v.Rt is { } rt && (v.Dur >= SeenShare * rt || v.EndPos);
        return res;
    }
}
