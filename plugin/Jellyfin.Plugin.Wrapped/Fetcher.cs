using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Wrapped.Calc;
using Jellyfin.Plugin.Wrapped.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped;

/// <summary>
/// Collects the raw data: library, users, played marks and Playback Reporting directly from this server (read only), Tracearr and Seerr over their APIs.
/// </summary>
public sealed class Fetcher(ILibraryManager library, IUserManager users, PluginConfiguration config, string playbackDb, ILogger log)
{
    private const int YearTopSize = 40;        // more than the slide needs, the calculation drops movies released after the cutoff
    private const int YearTopMinVotes = 50;    // TMDB contains invented movies with invented box office, nobody votes for those

    private const int Attempts = 3;

    // No redirects: the header with the key of Seerr would be sent along to the new address
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    private int _seerrFailed;

    private static string Id(Guid g) => g.ToString("N", CultureInfo.InvariantCulture);

    public async Task<DataSet> Run(IProgress<double> progress, CancellationToken stop)
    {
        // Cheap checks first, so a wrong address or key is reported at once
        string since = string.IsNullOrWhiteSpace(config.HistoryStart) ? "2000-01-01" : config.HistoryStart.Trim();
        List<LogEntry> playbackLog = ReadPlaybackLog(since);
        List<Request> requests = await Requests(stop).ConfigureAwait(false); progress.Report(5);
        List<RawPlay> plays = await Plays(since, new Progress<double>(p => progress.Report(5 + (p * 45))), stop).ConfigureAwait(false);
        if (plays.Count == 0) throw new InvalidOperationException("Tracearr returned no playback history");
        var (items, tmdb) = Items(); Meta meta = Libraries(); progress.Report(55);
        var played = Played(); progress.Report(60);
        var data = new DataSet { Plays = plays, Items = items, Meta = meta, Log = playbackLog, Played = played, Requests = requests, Films = [], YearTop = await YearTop(stop).ConfigureAwait(false) };
        var (unknown, skipped) = data.Normalize(config.Year);
        if (unknown.Count > 0) log.LogWarning("Wrapped: plays of users Jellyfin does not know are left out (deleted, or renamed and not updated in Tracearr yet): {Users}", string.Join(", ", unknown.Select(u => $"{u.Key} ({u.Value})")));
        if (skipped > 0) log.LogWarning("Wrapped: {Count} broken records skipped", skipped);
        await Films(data, tmdb, new Progress<double>(p => progress.Report(60 + (p * 30))), stop).ConfigureAwait(false);
        log.LogInformation("Wrapped: {Plays} plays, {Log} log entries, {Items} items, {Requests} requests, {Films} movies with extra data", plays.Count, playbackLog.Count, items.Count, requests.Count, data.Films.Count);
        return data;
    }

    // ---------- this server ----------
    private (List<Item> Items, Dictionary<string, string> Tmdb) Items()
    {
        var res = new List<Item>(); var tmdb = new Dictionary<string, string>();
        foreach (BaseItem i in library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode, BaseItemKind.Movie, BaseItemKind.Series], Recursive = true }))
        {
            res.Add(new Item
            {
                Id = Id(i.Id), Name = i.Name, Type = i.GetBaseItemKind().ToString(), SeriesName = (i as Episode)?.SeriesName, ParentIndexNumber = i.ParentIndexNumber, IndexNumber = i.IndexNumber,
                RunTimeTicks = i.RunTimeTicks, ProductionYear = i.ProductionYear, Genres = i.Genres, PremiereDate = i.PremiereDate?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            });
            if (i.GetBaseItemKind() == BaseItemKind.Movie && i.GetProviderId(MetadataProvider.Tmdb) is { Length: > 0 } t) tmdb.TryAdd(Py.Norm(i.Name), t);
        }
        return (res, tmdb);
    }

    private Meta Libraries()
    {
        var meta = new Meta { Users = users.GetUsers().ToDictionary(u => u.Username, u => new MetaUser { Id = Id(u.Id) }) };
        foreach (VirtualFolderInfo f in library.GetVirtualFolders())
        {
            if (!Guid.TryParse(f.ItemId, out Guid id)) continue;
            foreach (BaseItem i in library.GetItemList(new InternalItemsQuery { AncestorIds = [id], IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Movie], Recursive = true }))
                meta.Items[Id(i.Id)] = new MetaItem { Lib = f.Name, Name = i.Name, Type = i.GetBaseItemKind().ToString() };
        }
        return meta;
    }

    private Dictionary<string, HashSet<string>> Played() => users.GetUsers().ToDictionary(u => Id(u.Id), u =>
        library.GetItemList(new InternalItemsQuery(u) { IsPlayed = true, IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], Recursive = true }).Select(i => Id(i.Id)).ToHashSet());

    /// <summary>Database of the plugin "Playback Reporting", opened read only.</summary>
    private List<LogEntry> ReadPlaybackLog(string since)
    {
        if (!File.Exists(playbackDb)) throw new InvalidOperationException("The plugin \"Playback Reporting\" is required: no database found");
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = playbackDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); con.Open();
        using SqliteCommand cmd = con.CreateCommand();
        cmd.CommandText = "SELECT DateCreated, UserId, ItemId, ItemType, ItemName, PlayDuration, ClientName, DeviceName FROM PlaybackActivity WHERE DateCreated >= $since";
        cmd.Parameters.AddWithValue("$since", since);
        using SqliteDataReader r = cmd.ExecuteReader(); var res = new List<LogEntry>();
        string Text(int i) => r.IsDBNull(i) ? string.Empty : r.GetString(i);
        while (r.Read()) res.Add(new LogEntry { Date = Text(0), User = Text(1), Item = Text(2), Type = Text(3), Name = Text(4), Secs = r.IsDBNull(5) ? 0 : r.GetInt64(5), Client = Text(6), Device = Text(7) });
        return res;
    }

    // ---------- Tracearr and Seerr ----------
    /// <summary>A service did not answer properly, also after several attempts.</summary>
    private sealed class ServiceException(string message, int? status = null) : Exception(message) { public int? Status { get; } = status; }

    private static async Task<T> Get<T>(string name, string url, int seconds, Action<HttpRequestHeaders> auth, CancellationToken stop)
    {
        for (int attempt = 1; ; attempt++)
        {
            ServiceException error; bool again = true;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop); limit.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url); auth(req.Headers);
                using HttpResponseMessage res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false); int code = (int)res.StatusCode;
                if (res.IsSuccessStatusCode)
                {
                    using Stream s = await res.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                    return await JsonSerializer.DeserializeAsync<T>(s, DataSet.Json, limit.Token).ConfigureAwait(false) ?? throw new JsonException("empty answer");
                }
                error = new ServiceException(code is >= 300 and < 400 ? $"{name}: the address redirects to another one, please enter the final address" : code is 401 or 403 ? $"{name}: API key rejected (HTTP {code})" : $"{name}: HTTP {code}", code);
                again = code is 429 or >= 500;
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { error = new ServiceException($"{name}: no answer within {seconds} s"); }
            catch (HttpRequestException e) { error = new ServiceException($"{name}: not reachable ({e.HttpRequestError})"); }
            catch (JsonException) { error = new ServiceException($"{name}: unexpected answer, is the address right?"); again = false; }
            catch (IOException) { error = new ServiceException($"{name}: connection lost"); }
            if (!again || attempt == Attempts) throw error;
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), stop).ConfigureAwait(false);
        }
    }

    private static string Base(string url, string name) => string.IsNullOrWhiteSpace(url) ? throw new InvalidOperationException($"{name}: no address in the plugin settings") : url.Trim().TrimEnd('/');

    private sealed class HistoryPage { public List<RawPlay> Data { get; set; } = []; public HistoryMeta Meta { get; set; } = new(); }
    private sealed class HistoryMeta { public int PageSize { get; set; } public int Total { get; set; } }

    private async Task<List<RawPlay>> Plays(string since, IProgress<double> progress, CancellationToken stop)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(config.TimeZone.Trim());
        string b = Base(config.TracearrUrl, "Tracearr"); var res = new Dictionary<string, RawPlay>(); int total = 0;
        async Task<List<string>> Load(string from, string to, int size, bool all)   // returns the days of entries that came twice
        {
            var twice = new List<string>(); int got = 0;
            for (int page = 1; ; page++)
            {
                var p = await Get<HistoryPage>("Tracearr", $"{b}/api/v1/public/history?pageSize={size}&page={page}&startDate={from}&endDate={to}&timezone={Uri.EscapeDataString(config.TimeZone.Trim())}", 60,
                    h => h.Authorization = new AuthenticationHeaderValue("Bearer", config.TracearrApiKey.Trim()), stop).ConfigureAwait(false);
                foreach (RawPlay x in p.Data)
                {
                    string id = x.Id ?? $"{x.User?.Username}|{x.StartedAt}|{x.MediaTitle}|{x.DurationMs}";
                    if (!res.TryAdd(id, x) && Moment.TryParse(x.StartedAt) is { } at) twice.Add(at.ToLocal(zone).Wall.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                }
                got += p.Data.Count;
                if (all) { total = p.Meta.Total; if (total > 0) progress.Report(Math.Min(1, (double)got / total)); }
                if (p.Data.Count == 0 || p.Data.Count < p.Meta.PageSize) return twice;
            }
        }
        List<string> days = (await Load(since, $"{config.Year}-12-31", 100, true).ConfigureAwait(false)).Distinct().ToList(); int before = res.Count;
        // Entries that started in the same second have no fixed order in Tracearr. At the border of two pages one of them then comes twice and another one is missing.
        // So load these days again with other page sizes, which moves the borders.
        if (days.Count > 0 && res.Count < total)
        {
            foreach (string day in days.Take(200)) foreach (int size in new[] { 97, 83 }) if (res.Count < total) await Load(day, day, size, false).ConfigureAwait(false);
            log.LogInformation("Wrapped: {Count} plays recovered that Tracearr had left out between two pages", res.Count - before);
        }
        if (res.Count < total) log.LogWarning("Wrapped: Tracearr reports {Total} plays but delivered {Count}", total, res.Count);
        return res.Values.ToList();
    }

    private Task<T> Seerr<T>(string path, CancellationToken stop) => Get<T>("Seerr", Base(config.SeerrUrl, "Seerr") + "/api/v1" + path, 20, h => h.Add("X-Api-Key", config.SeerrApiKey.Trim()), stop);

    /// <summary>One movie: 404 = Seerr has nothing about it. Other errors are tolerated up to a limit; beyond it the run ends and the old reviews stay online.</summary>
    private async Task<T?> TrySeerr<T>(string path, int limit, CancellationToken stop) where T : class
    {
        try { return await Seerr<T>(path, stop).ConfigureAwait(false); }
        catch (ServiceException e) when (e.Status == 404) { return null; }
        catch (ServiceException e)
        {
            if (Interlocked.Increment(ref _seerrFailed) > limit) throw new InvalidOperationException($"Too many failed requests, last one: {e.Message}", e);
            return null;
        }
    }

    private sealed class RequestPage { public List<Request> Results { get; set; } = []; public PageInfo PageInfo { get; set; } = new(); }
    private sealed class PageInfo { public int Results { get; set; } }

    private async Task<List<Request>> Requests(CancellationToken stop)
    {
        var res = new List<Request>();
        for (int skip = 0; ; skip += 100)
        {
            var p = await Seerr<RequestPage>($"/request?take=100&skip={skip}&sort=added&filter=all", stop).ConfigureAwait(false);
            res.AddRange(p.Results); if (skip + 100 >= p.PageInfo.Results) return res;
        }
    }

    private sealed class MovieDetails { public double? Budget { get; set; } public double? Revenue { get; set; } public string? ReleaseDate { get; set; } }
    private sealed class Score { public double? CriticsScore { get; set; } public double? CriticsScoreCount { get; set; } public double? AudienceScore { get; set; } }
    private sealed class RatingsCombined { public Score? Imdb { get; set; } public Score? Rt { get; set; } }
    private sealed class DiscoverPage { public List<DiscoverMovie> Results { get; set; } = []; }
    private sealed class DiscoverMovie { public long Id { get; set; } public string Title { get; set; } = string.Empty; public string? ReleaseDate { get; set; } public double? VoteCount { get; set; } }

    /// <summary>Box office and ratings of the movies somebody watched or requested this year.</summary>
    private async Task Films(DataSet data, Dictionary<string, string> tmdb, IProgress<double> progress, CancellationToken stop)
    {
        var wanted = Cleaner.Viewings(new Cleaner(data, TimeZoneInfo.FindSystemTimeZoneById(config.TimeZone.Trim())).Load(config.Year)).Where(v => v.IsMovie).Select(v => Py.Norm(v.Title)).ToHashSet();
        foreach (Request r in data.Requests)
            if (r.Type == "movie" && r.CreatedAt.StartsWith(config.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) && r.Media.JellyfinMediaId is { } id && data.Meta.Items.TryGetValue(id, out MetaItem? it)) wanted.Add(Py.Norm(it.Name));
        var todo = wanted.Where(tmdb.ContainsKey).ToList(); int done = 0, limit = Math.Max(todo.Count / 10, Math.Min(20, todo.Count / 2));   // two requests per movie: 5 %, more on small servers
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop }, async (k, ct) =>
        {
            var m = await TrySeerr<MovieDetails>($"/movie/{tmdb[k]}", limit, ct).ConfigureAwait(false); var r = await TrySeerr<RatingsCombined>($"/movie/{tmdb[k]}/ratingscombined", limit, ct).ConfigureAwait(false);
            var f = new FilmExtra { Tmdb = tmdb[k], Budget = m?.Budget, Revenue = m?.Revenue, Release = m?.ReleaseDate, Imdb = r?.Imdb?.CriticsScore, ImdbVotes = r?.Imdb?.CriticsScoreCount, Rt = r?.Rt?.CriticsScore, RtAudience = r?.Rt?.AudienceScore };
            lock (data.Films) { data.Films[k] = f; progress.Report((double)++done / todo.Count); }
        }).ConfigureAwait(false);
        if (_seerrFailed > 0) log.LogWarning("Wrapped: {Count} requests to Seerr failed, box office or ratings of these movies are missing", _seerrFailed);
    }

    private async Task<List<TopMovie>> YearTop(CancellationToken stop)
    {
        var res = new List<TopMovie>();
        for (int page = 1; page <= 10 && res.Count < YearTopSize; page++)
        {
            var p = await Seerr<DiscoverPage>($"/discover/movies?page={page}&sortBy=revenue.desc&primaryReleaseDateGte={config.Year}-01-01&primaryReleaseDateLte={config.Year}-12-31", stop).ConfigureAwait(false);
            if (p.Results.Count == 0) break;
            res.AddRange(p.Results.Where(m => m.VoteCount >= YearTopMinVotes).Select(m => new TopMovie { Tmdb = m.Id.ToString(CultureInfo.InvariantCulture), Title = m.Title, Release = m.ReleaseDate ?? string.Empty }));
        }
        return res.Take(YearTopSize).ToList();
    }
}
