using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Wrapped.Calc;

/// <summary>Settings of one calculation (filled from the plugin configuration).</summary>
public sealed record Settings
{
    public required int Year { get; init; }
    public required string ServerName { get; init; }
    public string CompareUser { get; init; } = string.Empty;
    public string TimeZone { get; init; } = "Europe/Berlin";
    public double MinHours { get; init; } = 10;
    public int YearsMinMonths { get; init; } = 1;
    public int FilmMinMinutes { get; init; } = 60;
    public int RequestDays { get; init; } = 7;
    public string AnimeLibraries { get; init; } = string.Empty;
    public string GenreMap { get; init; } = string.Empty;
    public string GenreSkip { get; init; } = string.Empty;
    public bool ShowNames { get; init; }
}

// Raw data, same files and field names as the Python version wrote to data/.
public sealed class RawUser { [JsonPropertyName("username")] public string Username { get; set; } = string.Empty; }

public sealed class RawPlay
{
    public string? Id { get; set; }
    public string StartedAt { get; set; } = string.Empty;
    public string? StoppedAt { get; set; }
    public long? DurationMs { get; set; }
    public long? ProgressMs { get; set; }
    public long? TotalDurationMs { get; set; }
    public bool? Watched { get; set; }
    public string MediaType { get; set; } = string.Empty;
    public string? MediaTitle { get; set; }
    public string? ShowTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? Year { get; set; }
    public RawUser? User { get; set; }
    public string? Player { get; set; }
    public string? Platform { get; set; }
    public long? Bitrate { get; set; }
    public string? Resolution { get; set; }
}

public sealed class Item
{
    public string Id { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string Type { get; set; } = string.Empty;
    public string? SeriesName { get; set; }
    public int? ParentIndexNumber { get; set; }
    public int? IndexNumber { get; set; }
    public long? RunTimeTicks { get; set; }
    public int? ProductionYear { get; set; }
    public string[]? Genres { get; set; }
    public string? PremiereDate { get; set; }
}

public sealed class MetaItem { public string? Lib { get; set; } public string? Name { get; set; } public string? Type { get; set; } }
public sealed class MetaUser { public string Id { get; set; } = string.Empty; public bool Admin { get; set; } }
public sealed class Meta
{
    public Dictionary<string, MetaItem> Items { get; set; } = [];
    public Dictionary<string, MetaUser> Users { get; set; } = [];
}

public sealed class LogEntry
{
    public string Date { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    public string Item { get; set; } = string.Empty;
    public string? Type { get; set; }
    public string? Name { get; set; }
    public long? Secs { get; set; }
    public string? Client { get; set; }
    public string? Device { get; set; }
}

public sealed class RequestUser { public string? JellyfinUsername { get; set; } }
public sealed class RequestMedia { public string? JellyfinMediaId { get; set; } public int? Status { get; set; } public string? MediaAddedAt { get; set; } public long? TmdbId { get; set; } }
public sealed class Request
{
    public string CreatedAt { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public RequestUser? RequestedBy { get; set; }
    public RequestMedia Media { get; set; } = new();
}

public sealed class FilmExtra
{
    [JsonPropertyName("tmdb")] public string? Tmdb { get; set; }
    [JsonPropertyName("budget")] public double? Budget { get; set; }
    [JsonPropertyName("revenue")] public double? Revenue { get; set; }
    [JsonPropertyName("release")] public string? Release { get; set; }
    [JsonPropertyName("imdb")] public double? Imdb { get; set; }
    [JsonPropertyName("imdb_votes")] public double? ImdbVotes { get; set; }
    [JsonPropertyName("rt")] public double? Rt { get; set; }
    [JsonPropertyName("rt_audience")] public double? RtAudience { get; set; }
}

public sealed class TopMovie { public string Tmdb { get; set; } = string.Empty; public string Title { get; set; } = string.Empty; public string Release { get; set; } = string.Empty; }

/// <summary>Everything the calculation needs, read from a folder with JSON files.</summary>
public sealed class DataSet
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString, Converters = { new WholeNumber() } };

    /// <summary>Whole numbers may also come as text or with decimals.</summary>
    private sealed class WholeNumber : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType == JsonTokenType.Number
            ? r.TryGetInt64(out long l) ? l : (long)r.GetDouble()
            : double.TryParse(r.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? (long)d : 0;

        public override void Write(Utf8JsonWriter w, long v, JsonSerializerOptions o) => w.WriteNumberValue(v);
    }

    public required List<RawPlay> Plays { get; init; }
    public required List<Item> Items { get; init; }
    public required Meta Meta { get; init; }
    public required List<LogEntry> Log { get; init; }
    public required Dictionary<string, HashSet<string>> Played { get; init; }
    public required List<Request> Requests { get; init; }
    public required Dictionary<string, FilmExtra> Films { get; init; }
    public required List<TopMovie> YearTop { get; init; }

    /// <summary>
    /// Skips broken records and gives every user the spelling of their Jellyfin name (names are compared without case). Returns what is worth a warning:
    /// plays of <paramref name="year"/> under names Jellyfin does not know (deleted, or renamed and not yet updated in Tracearr) and the number of skipped records.
    /// </summary>
    public (Dictionary<string, int> UnknownUsers, int Skipped) Normalize(int year)
    {
        static bool Date(string? s, int min) => s is not null && s.Length >= min && DateTime.TryParse(s.TrimEnd('Z'), System.Globalization.CultureInfo.InvariantCulture, out _);
        int before = Plays.Count + Log.Count + Requests.Count + Items.Count;
        Plays.RemoveAll(x => x is null || !Date(x.StartedAt, 19) || (x.StoppedAt is not null && !Date(x.StoppedAt, 19)) || string.IsNullOrEmpty(x.User?.Username) || x.MediaType is null);
        Log.RemoveAll(x => x is null || !Date(x.Date, 19) || x.User is null || x.Item is null);
        Requests.RemoveAll(x => x is null || !Date(x.CreatedAt, 10) || x.Media is null);
        Items.RemoveAll(x => x is null || x.Id is null || x.Type is null);
        foreach (FilmExtra f in Films.Values) if (!Date(f.Release, 10)) f.Release = null;
        YearTop.RemoveAll(x => x?.Title is null || x.Tmdb is null || !Date(x.Release, 10));
        var names = Meta.Users.Keys.ToDictionary(n => n.ToLowerInvariant(), n => n); var unknown = new Dictionary<string, int>(); string y = year.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (RawPlay x in Plays)
        {
            if (names.TryGetValue(x.User!.Username.ToLowerInvariant(), out string? n)) x.User.Username = n;
            else if (x.StartedAt.StartsWith(y, StringComparison.Ordinal)) unknown[x.User.Username] = unknown.GetValueOrDefault(x.User.Username) + 1;
        }
        return (unknown, before - Plays.Count - Log.Count - Requests.Count - Items.Count);
    }

    public static DataSet Read(string dir)
    {
        T Get<T>(string name) { using var f = File.OpenRead(Path.Combine(dir, name + ".json")); return JsonSerializer.Deserialize<T>(f, Json)!; }
        return new DataSet
        {
            Plays = Get<List<RawPlay>>("tracearr"), Items = Get<List<Item>>("jellyfin_items"), Meta = Get<Meta>("jellyfin_meta"), Log = Get<List<LogEntry>>("playback_log"),
            Played = Get<Dictionary<string, HashSet<string>>>("jellyfin_played"), Requests = Get<List<Request>>("seerr_requests"),
            Films = Get<Dictionary<string, FilmExtra>>("films_extra"), YearTop = Get<List<TopMovie>>("year_top"),
        };
    }
}
