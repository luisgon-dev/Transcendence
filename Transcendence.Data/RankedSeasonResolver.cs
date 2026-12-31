using Microsoft.EntityFrameworkCore;

namespace Transcendence.Data;

public sealed record RankedSeasonWindow(string SeasonKey, string DisplayName, DateTime StartUtc, DateTime? EndUtc)
{
    public long StartMs => new DateTimeOffset(StartUtc).ToUnixTimeMilliseconds();
    public long EndExclusiveMs => EndUtc is { } end ? new DateTimeOffset(end).ToUnixTimeMilliseconds() : long.MaxValue;
}

public static class RankedSeasonResolver
{
    public static async Task<RankedSeasonWindow> GetActiveSeasonAsync(
        TranscendenceContext db,
        DateTime nowUtc,
        CancellationToken ct,
        string? platformRegion = null)
    {
        nowUtc = EnsureUtc(nowUtc);

        var configured = await db.RankedSeasons
            .AsNoTracking()
            .Where(s => s.StartUtc <= nowUtc && (s.EndUtc == null || s.EndUtc > nowUtc))
            .OrderByDescending(s => s.IsActive)
            .ThenByDescending(s => s.StartUtc)
            .Select(s => new RankedSeasonWindow(s.SeasonKey, s.DisplayName, s.StartUtc, s.EndUtc))
            .FirstOrDefaultAsync(ct);

        return configured is null
            ? DefaultSeason(nowUtc, platformRegion)
            : configured with
            {
                StartUtc = EnsureUtc(configured.StartUtc),
                EndUtc = configured.EndUtc is { } end ? EnsureUtc(end) : null
            };
    }

    public static async Task<IReadOnlyList<RankedSeasonWindow>> GetConfiguredSeasonsAsync(
        TranscendenceContext db,
        CancellationToken ct)
    {
        return await db.RankedSeasons
            .AsNoTracking()
            .OrderBy(s => s.StartUtc)
            .Select(s => new RankedSeasonWindow(s.SeasonKey, s.DisplayName, s.StartUtc, s.EndUtc))
            .ToListAsync(ct);
    }

    public static string ResolveSeasonKey(DateTime matchUtc, IReadOnlyList<RankedSeasonWindow> configuredSeasons,
        string? platformRegion = null)
    {
        matchUtc = EnsureUtc(matchUtc);
        var configured = configuredSeasons
            .Where(s => s.StartUtc <= matchUtc && (s.EndUtc == null || s.EndUtc > matchUtc))
            .OrderByDescending(s => s.StartUtc)
            .FirstOrDefault();

        return configured?.SeasonKey ?? DefaultSeason(matchUtc, platformRegion).SeasonKey;
    }

    // Riot publishes local server times. The January offsets come from its server
    // table (14.18), and the ranked boundaries from the 26.1 and 26.24 patch notes.
    // Keep this schedule date-specific. A January offset is not a summer time zone.
    private static RankedSeasonWindow DefaultSeason(DateTime utc, string? platformRegion)
    {
        var offset = platformRegion?.Trim().ToUpperInvariant() switch
        {
            "NA1" => -8,
            "LA1" => -6,
            "LA2" or "BR1" => -3,
            "EUN1" => 1,
            "TR1" or "RU" or "ME1" => 3,
            "TH2" or "VN2" => 7,
            "TW2" or "SG2" or "PH2" => 8,
            "KR" or "KR1" or "JP1" => 9,
            "OC1" => 10,
            _ => 0 // EUW1 and unknown platforms use GMT.
        };
        var start = new DateTime(2026, 1, 8, 12, 0, 0, DateTimeKind.Utc).AddHours(-offset);
        var end = new DateTime(2027, 1, 6, 23, 59, 0, DateTimeKind.Utc).AddHours(-offset);
        if (utc >= start && utc < end)
            return new RankedSeasonWindow("2026", "Season 2026", start, end);

        // No ranked queues during the changeover. Clip neighboring calendar
        // windows so they cannot include the same game as the published season.
        if (utc >= new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) && utc < start)
            return new RankedSeasonWindow("2025", "Season 2025",
                new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), start);
        if (utc >= end && utc.Year == 2027)
            return new RankedSeasonWindow("2027", "Season 2027", end,
                new DateTime(2028, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        return BuildCalendarSeason(utc);
    }

    private static RankedSeasonWindow BuildCalendarSeason(DateTime utc)
    {
        var year = utc.Year;
        return new RankedSeasonWindow(
            year.ToString(),
            $"Season {year}",
            new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(year + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    private static DateTime EnsureUtc(DateTime value)
    {
        if (value.Kind == DateTimeKind.Utc)
            return value;

        if (value.Kind == DateTimeKind.Unspecified)
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);

        return value.ToUniversalTime();
    }
}
