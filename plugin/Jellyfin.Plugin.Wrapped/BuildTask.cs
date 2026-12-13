using System.Text.Encodings.Web;
using System.Text.Json;
using Jellyfin.Plugin.Wrapped.Calc;
using Jellyfin.Plugin.Wrapped.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped;

/// <summary>Scheduled task: collect the data, calculate, replace the stored reviews. Never runs by itself: there is no default trigger, the admin starts it.</summary>
public sealed class BuildTask(ILibraryManager library, IUserManager users, IApplicationPaths paths, ILogger<BuildTask> log) : IScheduledTask
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Name => "Update Wrapped";
    public string Key => "WrappedBuild";
    public string Description => "Loads the data and calculates the yearly review of every user. Only runs when started by hand.";
    public string Category => "Wrapped";

    private static string Folder(IApplicationPaths paths) => Path.Combine(paths.DataPath, "wrapped");

    /// <summary>Folder with the reviews. If the server died while they were exchanged, the previous ones.</summary>
    public static string Store(IApplicationPaths paths) => Folder(paths) is var f && !Directory.Exists(f) && Directory.Exists(f + ".old") ? f + ".old" : Folder(paths);

    /// <summary>Wrong settings are reported at once, not after minutes of loading.</summary>
    private static void Check(PluginConfiguration c)
    {
        static void Need(bool ok, string what) { if (!ok) throw new InvalidOperationException("Wrapped settings: " + what); }
        static bool Url(string s) => Uri.TryCreate(s.Trim(), UriKind.Absolute, out Uri? u) && (u.Scheme is "http" or "https");
        Need(!string.IsNullOrWhiteSpace(c.ServerName) && c.ServerName.IndexOfAny(['<', '>', '"']) < 0, "server name is missing or contains < > \"");
        Need(c.Year is >= 2000 and <= 2100, "year");
        Need(TimeZoneInfo.TryFindSystemTimeZoneById(c.TimeZone.Trim(), out _), "unknown time zone, e.g. Europe/Berlin");
        Need(string.IsNullOrWhiteSpace(c.HistoryStart) || DateOnly.TryParseExact(c.HistoryStart.Trim(), "yyyy-MM-dd", out _), "\"Ignore history before\" must look like 2025-01-01");
        Need(string.IsNullOrWhiteSpace(c.HistoryStart) || DateOnly.ParseExact(c.HistoryStart.Trim(), "yyyy-MM-dd") <= new DateOnly(c.Year, 1, 1), "\"Ignore history before\" must not be later than January 1st of the wrapped year, otherwise part of that year would be missing");
        Need(c.MinHours >= 0 && c.YearsMinMonths is >= 1 and <= 12 && c.FilmMinMinutes >= 1 && c.RequestDays is >= 0 and <= 365, "fine tuning: hours from 0, months 1 to 12, minutes from 1, days 0 to 365");
        Need(Url(c.TracearrUrl) && !string.IsNullOrWhiteSpace(c.TracearrApiKey), "address or API key of Tracearr");
        Need(Url(c.SeerrUrl) && !string.IsNullOrWhiteSpace(c.SeerrApiKey), "address or API key of Seerr");
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        PluginConfiguration c = Plugin.Instance!.Configuration;
        Check(c);
        DataSet data = await new Fetcher(library, users, c, Path.Combine(paths.DataPath, "playback_reporting.db"), log).Run(progress, cancellationToken).ConfigureAwait(false);
        if (c.CompareUser.Trim() is { Length: > 0 } cu && !data.Meta.Users.Keys.Contains(cu, StringComparer.OrdinalIgnoreCase)) log.LogWarning("Wrapped: compare user {User} does not exist, the comparison is left out", cu);
        var libraries = data.Meta.Items.Values.Select(i => i.Lib).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string l in c.AnimeLibraries.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(l => !libraries.Contains(l))) log.LogWarning("Wrapped: there is no library {Library} with movies or series, check the anime libraries", l);
        var stats = new Stats(data, new Settings
        {
            Year = c.Year, ServerName = c.ServerName.Trim(), CompareUser = c.CompareUser.Trim(), TimeZone = c.TimeZone.Trim(), MinHours = c.MinHours, YearsMinMonths = c.YearsMinMonths, FilmMinMinutes = c.FilmMinMinutes, RequestDays = c.RequestDays,
            AnimeLibraries = c.AnimeLibraries, GenreMap = c.GenreMap, GenreSkip = c.GenreSkip, ShowNames = c.ShowNames,
        });
        progress.Report(95);
        // Written to a new folder first: if anything fails, the old reviews stay online
        string store = Folder(paths), next = store + ".new", old = store + ".old";
        if (Directory.Exists(next)) Directory.Delete(next, true);
        Directory.CreateDirectory(next);
        foreach (string u in stats.Users)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (id, review) = stats.Build(u); await File.WriteAllTextAsync(Path.Combine(next, id + ".json"), JsonSerializer.Serialize(review, Json), cancellationToken).ConfigureAwait(false);
        }
        await File.WriteAllTextAsync(Path.Combine(next, "meta.json"), JsonSerializer.Serialize(new { server_name = c.ServerName.Trim(), year = c.Year }, Json), cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(store))
        {
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(store, old);
        }
        Directory.Move(next, store);   // if this fails, Store() keeps serving the old ones
        WrappedController.ForgetPosters();
        if (Directory.Exists(old)) Directory.Delete(old, true);
        if (stats.UnknownGenres.Count > 0) log.LogWarning("Wrapped: genres the built-in list does not know, shown as they are: {Genres}", string.Join(", ", stats.UnknownGenres));
        log.LogInformation("Wrapped: {Users} users, cutoff {Cutoff}, {Hours:F0} h", stats.Users.Count, stats.Cutoff, stats.TotalHours);
        progress.Report(100);
    }
}
