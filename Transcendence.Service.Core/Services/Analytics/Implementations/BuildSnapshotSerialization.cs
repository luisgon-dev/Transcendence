using System.Text.Json;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Single source of truth for serializing/deserializing a <see cref="ChampionBuildsResponse"/> to/from a
/// <c>ChampionBuildSnapshot.Payload</c>. The refresh (serialize) and the read (deserialize) MUST use the
/// same options so the round-trip is exact.
/// </summary>
internal static class BuildSnapshotSerialization
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize(ChampionBuildsResponse response) =>
        JsonSerializer.Serialize(response, Options);

    public static ChampionBuildsResponse? Deserialize(string payload) =>
        JsonSerializer.Deserialize<ChampionBuildsResponse>(payload, Options) is { } data ? Normalize(data) : null;

    // Legacy snapshots store a representative inventory and repeat every global core item.
    // The same grouping rule recovers the items shared by the recorded games.
    internal static ChampionBuildsResponse Normalize(ChampionBuildsResponse data)
    {
        if (data.EligibleGames.HasValue) return data;
        var rows = data.Builds.Select(row =>
        {
            var items = ChampionBuildPathBuilder.GroupItems(row.Items, data.GlobalCoreItems);
            return row with
            {
                Items = items,
                CoreItems = items.Where(data.GlobalCoreItems.Contains).ToList(),
                SituationalItems = items.Where(id => !data.GlobalCoreItems.Contains(id)).ToList()
            };
        }).ToList();
        return data with { Builds = rows, EligibleGames = RecoverEligibleGames(rows) };
    }

    private static int? RecoverEligibleGames(List<ChampionBuildDto> rows)
    {
        // Older pick rates were stored at full precision. Never infer a denominator from
        // the top three counts alone or from rounded, absent or inconsistent shares.
        if (rows.Count == 0 || rows.Any(r => r.Games <= 0 || !(r.PickRate > 0 && r.PickRate <= 1))) return null;
        var size = Math.Round(rows[0].Games / rows[0].PickRate);
        return size <= int.MaxValue && size >= rows.Sum(r => (long)r.Games) &&
               rows.All(r => Math.Abs(r.Games / size - r.PickRate) < 1e-12) ? (int)size : null;
    }
}
