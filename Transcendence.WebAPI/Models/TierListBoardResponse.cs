using System.Text.Json.Serialization;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.WebAPI.Models;

public sealed record TierListPreviousEntry(
    int Rank, string Grade, int Games, double WinRate, double PickRate, double BanRate);

public sealed record TierListBoardEntry : TierListEntry
{
    public TierListBoardEntry(TierListEntry entry, int rank, TierListBoardEntry? prior = null, bool newPick = false) : base(entry)
    {
        Rank = rank;
        Grade = entry.Tier.ToString();
        // Legacy persisted movement may describe another patch, primary role or hidden row.
        PreviousTier = null;
        Movement = newPick && !entry.IsLowSample ? TierMovement.NEW : null;
        if (prior == null || prior.Role != Role || entry.IsLowSample || prior.IsLowSample) return;
        PreviousTier = prior.Tier;
        Movement = Tier.CompareTo(prior.Tier) switch
        {
            < 0 => TierMovement.UP,
            > 0 => TierMovement.DOWN,
            _ => TierMovement.SAME
        };
        Previous = new TierListPreviousEntry(prior.Rank, prior.Grade, prior.Games, prior.WinRate, prior.PickRate, prior.BanRate);
    }

    [JsonRequired]
    public int Rank { get; init; }

    [JsonRequired]
    public string Grade { get; init; }

    public TierListPreviousEntry? Previous { get; init; }
}

public sealed record TierListBoardResponse(
    string Patch,
    string? Role,
    string? RankTier,
    string Region,
    [property: JsonRequired] IReadOnlyList<TierListBoardEntry> Entries,
    AnalyticsSampleMetadata? Sample,
    DateTime? ComputedAtUtc,
    string QueueFamily,
    TierScopeConfidence Confidence,
    AnalyticsPatchSelection? PatchSelection,
    [property: JsonRequired] int LowSampleCount,
    [property: JsonRequired] int TotalEntryCount,
    [property: JsonRequired] int OffMetaCount,
    IReadOnlyList<TierListRankSample>? RankSamples = null,
    string? PreviousPatch = null)
{
    public static TierListBoardResponse From(TierListResponse scope, bool includeLowSample, bool includeOffMeta = false)
    {
        IEnumerable<TierListEntry> Visible(IEnumerable<TierListEntry> rows) => rows
            .Where(entry => includeLowSample || !entry.IsLowSample)
            .Where(entry => includeOffMeta || !entry.IsOffMeta)
            // Preserve the scorer's order within each tier. Unrated observations must never
            // change a qualified pick's rank or movement when a user expands a board.
            .OrderBy(entry => entry.IsLowSample)
            .ThenBy(entry => entry.IsLowSample ? TierGrade.B : entry.Tier)
            .ThenByDescending(entry => entry.IsLowSample ? entry.Games : 0)
            .ThenBy(entry => entry.IsLowSample ? entry.ChampionId : 0);

        var previous = Visible(scope.Comparison?.Entries ?? [])
            .Select((entry, index) => new TierListBoardEntry(entry, index + 1))
            .ToDictionary(entry => entry.ChampionId);
        var previousPicks = scope.Comparison?.Entries.Select(entry => entry.ChampionId).ToHashSet();
        var hasPriorBoard = previous.Values.Any(row => !row.IsLowSample);
        var entries = Visible(scope.Entries)
            .Select((entry, index) => new TierListBoardEntry(entry, index + 1,
                previous.GetValueOrDefault(entry.ChampionId),
                hasPriorBoard && previousPicks?.Contains(entry.ChampionId) == false))
            .ToList();

        return new TierListBoardResponse(scope.Patch, scope.Role, scope.RankTier, scope.Region,
            entries, scope.Sample, scope.ComputedAtUtc, scope.QueueFamily, scope.Confidence, scope.PatchSelection,
            scope.Entries.Count(entry => entry.IsLowSample), scope.Entries.Count,
            scope.Entries.Count(entry => entry.IsOffMeta), scope.RankSamples, scope.Comparison?.Patch);
    }
}
