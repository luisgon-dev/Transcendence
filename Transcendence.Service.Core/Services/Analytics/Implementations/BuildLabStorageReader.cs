using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed class BuildLabReadCell
{
    public string Patch { get; init; } = "";
    public int ChampionId { get; init; }
    public string Role { get; init; } = "";
    public int OpponentChampionId { get; init; }
    public string Region { get; init; } = "";
    public long PrefixHash { get; init; }
    public BuildLabFamily Family { get; init; }
    public short Stage { get; init; }
    public string ActionKey { get; init; } = "";
    public short GoldBucket { get; init; }
    public int Games { get; init; }
    public int Wins { get; init; }
    public long TimingSecondsSum { get; init; }
}

public static class BuildLabStorageReader
{
    public static IQueryable<BuildLabReadCell> Cells(TranscendenceContext context)
    {
        var sources = Sources(context);
        return sources.Baseline.Concat(sources.Published).Concat(sources.Tail);
    }

    internal static (IQueryable<BuildLabReadCell> Baseline, IQueryable<BuildLabReadCell> Published,
        IQueryable<BuildLabReadCell> Tail) Sources(TranscendenceContext context)
    {
        var baseline = context.BuildLabOptionStats.AsNoTracking().Select(row => new BuildLabReadCell
        {
            Patch = row.Patch, ChampionId = row.ChampionId, Role = row.Role,
            OpponentChampionId = row.OpponentChampionId, Region = row.Region, PrefixHash = row.PrefixHash,
            Family = row.Family, Stage = row.Stage, ActionKey = row.ActionKey, GoldBucket = row.GoldBucket,
            Games = row.Games, Wins = row.Wins, TimingSecondsSum = row.TimingSecondsSum
        });
        var tail = from row in context.Set<BuildLabJournalCell>().AsNoTracking()
            join head in context.Set<BuildLabShardHead>().AsNoTracking()
                on new { row.Patch, row.ChampionId } equals new { head.Patch, head.ChampionId }
            where row.Sequence > head.PublishedSequence && row.Sequence <= head.LastSequence
            select new BuildLabReadCell
            {
                Patch = row.Patch, ChampionId = row.ChampionId, Role = row.Role,
                OpponentChampionId = row.OpponentChampionId, Region = row.Region, PrefixHash = row.PrefixHash,
                Family = row.Family, Stage = row.Stage, ActionKey = row.ActionKey, GoldBucket = row.GoldBucket,
                Games = row.Games, Wins = row.Wins, TimingSecondsSum = row.TimingSecondsSum
            };
        var published = from row in context.Set<BuildLabPublishedCell>().AsNoTracking()
            join segment in context.Set<BuildLabPublishedSegment>().AsNoTracking()
                on new { row.Patch, row.ChampionId, row.SegmentId } equals new { segment.Patch, segment.ChampionId, segment.SegmentId }
            join head in context.Set<BuildLabShardHead>().AsNoTracking()
                on new { row.Patch, row.ChampionId } equals new { head.Patch, head.ChampionId }
            where segment.ThroughSequence <= head.PublishedSequence
            select new BuildLabReadCell
            {
                Patch = row.Patch, ChampionId = row.ChampionId, Role = row.Role,
                OpponentChampionId = row.OpponentChampionId, Region = row.Region, PrefixHash = row.PrefixHash,
                Family = row.Family, Stage = row.Stage, ActionKey = row.ActionKey, GoldBucket = row.GoldBucket,
                Games = row.Games, Wins = row.Wins, TimingSecondsSum = row.TimingSecondsSum
            };
        return (baseline, published, tail);
    }
}
