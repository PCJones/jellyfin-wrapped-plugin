using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Wrapped.Configuration;

/// <summary>Same settings as the former .env file (see .env.example for the meaning of each one).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public int Year { get; set; } = DateTime.Now.Year;

    public string ServerName { get; set; } = string.Empty;

    /// <summary>Jellyfin user everybody is compared with, empty = off.</summary>
    public string CompareUser { get; set; } = string.Empty;

    public string TimeZone { get; set; } = "Europe/Berlin";

    /// <summary>yyyy-MM-dd, empty = everything that was recorded.</summary>
    public string HistoryStart { get; set; } = string.Empty;

    public string TracearrUrl { get; set; } = string.Empty;

    [JsonConverter(typeof(WriteOnly))]
    public string TracearrApiKey { get; set; } = string.Empty;

    public bool TracearrKeySet => !string.IsNullOrWhiteSpace(TracearrApiKey);

    public string SeerrUrl { get; set; } = string.Empty;

    [JsonConverter(typeof(WriteOnly))]
    public string SeerrApiKey { get; set; } = string.Empty;

    public bool SeerrKeySet => !string.IsNullOrWhiteSpace(SeerrApiKey);

    public double MinHours { get; set; } = 10;

    public int YearsMinMonths { get; set; } = 1;

    public int FilmMinMinutes { get; set; } = 60;

    /// <summary>Days a user has to watch a requested title before it counts as never watched.</summary>
    public int RequestDays { get; set; } = 7;

    /// <summary>Comma separated library names, empty = every library with "anime" in its name.</summary>
    public string AnimeLibraries { get; set; } = string.Empty;

    public string GenreMap { get; set; } = string.Empty;

    public string GenreSkip { get; set; } = string.Empty;

    /// <summary>Who sees the banner on the home page: "everyone", "admins" or "off". Needs the plugin "File Transformation".</summary>
    public string Banner { get; set; } = "admins";

    /// <summary>"anyone" with the link, only signed-in "users", or "off".</summary>
    public string Sharing { get; set; } = "anyone";

    /// <summary>Show the names of other users instead of G****d. Takes effect with the next calculation.</summary>
    public bool ShowNames { get; set; }

    /// <summary>Ids of slides that are switched off. Only the difference to the plugin is stored, so slides of later versions appear by themselves.</summary>
    public string[] DisabledSlides { get; set; } = [];

    /// <summary>Key for the codes in story links, created by the plugin. Sending "new" replaces it, all shared links become invalid.</summary>
    [JsonConverter(typeof(WriteOnly))]
    public string ShareSecret { get; set; } = string.Empty;

    /// <summary>Secrets can be set over the API but never be read again, also not by admins. They are stored in the settings file of the plugin only.</summary>
    private sealed class WriteOnly : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString() ?? string.Empty;

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(string.Empty);
    }
}
