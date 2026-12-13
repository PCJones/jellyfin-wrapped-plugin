using System.Globalization;

namespace Jellyfin.Plugin.Wrapped.Calc;

/// <summary>Point in time. Local ones count in wall clock time among each other (like Python's aware datetimes of one zone), mixed ones in UTC.</summary>
internal readonly struct Moment
{
    private Moment(DateTime wall, DateTime utc, bool local) { Wall = wall; Utc = utc; IsLocal = local; }

    public DateTime Wall { get; }
    public DateTime Utc { get; }
    public bool IsLocal { get; }
    public DateOnly Date => DateOnly.FromDateTime(Wall);

    public static Moment FromUtc(DateTime utc) => new(utc, utc, false);

    /// <summary>2026-12-10T17:25:33.123Z</summary>
    public static Moment Parse(string s) => FromUtc(DateTime.SpecifyKind(DateTime.Parse(s.TrimEnd('Z'), CultureInfo.InvariantCulture), DateTimeKind.Unspecified));

    public static Moment? TryParse(string? s) => DateTime.TryParse(s?.TrimEnd('Z'), CultureInfo.InvariantCulture, out DateTime d) ? FromUtc(DateTime.SpecifyKind(d, DateTimeKind.Unspecified)) : null;

    public static Moment FromWall(DateTime wall, TimeZoneInfo tz)
    {
        TimeSpan off = tz.IsAmbiguousTime(wall) ? tz.GetAmbiguousTimeOffsets(wall).Max() : tz.GetUtcOffset(wall);
        return new Moment(wall, wall - off, true);
    }

    public Moment ToLocal(TimeZoneInfo tz)
    {
        DateTime utc = DateTime.SpecifyKind(Utc, DateTimeKind.Utc);
        return new Moment(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, tz), DateTimeKind.Unspecified), Utc, true);
    }

    public Moment Add(TimeSpan d, TimeZoneInfo tz) => IsLocal ? FromWall(Wall + d, tz) : FromUtc(Utc + d);

    /// <summary>Python's timedelta(hours=…) keeps microseconds.</summary>
    public static TimeSpan Hours(double h) => TimeSpan.FromTicks((long)Math.Round(h * 3.6e9, MidpointRounding.ToEven) * 10);

    public static TimeSpan operator -(Moment a, Moment b) => a.IsLocal && b.IsLocal ? a.Wall - b.Wall : a.Utc - b.Utc;
    public static bool operator <(Moment a, Moment b) => (a - b).Ticks < 0;
    public static bool operator >(Moment a, Moment b) => (a - b).Ticks > 0;

    public string Iso()
    {
        TimeSpan off = Wall - Utc; long micro = Wall.Ticks / 10 % 1_000_000;
        return Wall.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + (micro > 0 ? "." + micro.ToString("D6", CultureInfo.InvariantCulture) : string.Empty)
            + (off < TimeSpan.Zero ? "-" : "+") + off.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
    }
}
