using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;

namespace Transcendence.Service.Core.Services.Jobs;

public sealed record RankedCountClassification(bool CountsTowardRankedTotal, string? ExclusionReason);

public static class RankedMatchCountClassifier
{
    public const int Version = 1;

    public static RankedCountClassification Classify(
        int queueId,
        string? endOfGameResult,
        bool? gameEndedInEarlySurrender)
    {
        if (queueId != Transcendence.Service.Core.Services.RiotApi.QueueCatalog.RankedSoloDuoQueueId)
            return new RankedCountClassification(false, "NON_RANKED_SOLO_DUO");

        if (!string.Equals(endOfGameResult, "GameComplete", StringComparison.OrdinalIgnoreCase))
            return new RankedCountClassification(false, $"END_OF_GAME_RESULT:{endOfGameResult ?? "UNKNOWN"}");

        if (gameEndedInEarlySurrender == true)
            return new RankedCountClassification(false, "EARLY_SURRENDER_OR_REMAKE");

        return new RankedCountClassification(true, null);
    }
}

internal sealed record RankedCoverageComparison(int? Wins, int? Losses, int? Total, int? Delta, string Status)
{
    public static RankedCoverageComparison Compare(
        int games, Rank? soloRank, RankedSeasonWindow? activeSeason, string seasonKey)
    {
        if (soloRank is null || activeSeason is null || seasonKey != activeSeason.SeasonKey ||
            soloRank.UpdatedAt < activeSeason.StartUtc || soloRank.UpdatedAt >= activeSeason.EndUtc)
            return new(null, null, null, null, "NO_RIOT_RANK_TOTAL");

        var total = soloRank.Wins + soloRank.Losses;
        var delta = games - total;
        return new(soloRank.Wins, soloRank.Losses, total, delta, delta == 0 ? "MATCHED_RIOT_TOTAL" : "COUNT_MISMATCH");
    }
}
