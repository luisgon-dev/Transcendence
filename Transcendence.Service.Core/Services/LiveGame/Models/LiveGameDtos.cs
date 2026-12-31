namespace Transcendence.Service.Core.Services.LiveGame.Models;

public record LiveGameParticipantDto(
    string Puuid,
    string? RiotId,
    string? SummonerId,
    int TeamId,
    int ChampionId,
    int Spell1Id,
    int Spell2Id,
    int ProfileIconId,
    List<int> PerkIds,
    int? PerkStyleId,
    int? PerkSubStyleId
)
{
    internal bool HasVisibleIdentity()
    {
        var parts = RiotId?.Split('#');
        return parts is { Length: 2 } && parts.All(part => !string.IsNullOrWhiteSpace(part));
    }
}

public record LiveGameResponseDto(
    string State,
    string PlatformRegion,
    string? GameId,
    string? QueueType,
    string? Map,
    DateTime? GameStartTimeUtc,
    long? GameLengthSeconds,
    List<LiveGameParticipantDto> Participants,
    DateTime LastUpdatedUtc,
    int DataAgeSeconds,
    LiveGameAnalysisDto? Analysis = null
)
{
    internal LiveGameResponseDto VisiblePlayersOnly()
    {
        if (Participants.All(p => p.HasVisibleIdentity())) return this;
        var participants = Participants.Select(p => p.HasVisibleIdentity() ? p :
            p with { Puuid = "", RiotId = null, SummonerId = null, ProfileIconId = 0 }).ToList();
        var visible = participants.Where(p => !string.IsNullOrWhiteSpace(p.Puuid))
            .Select(p => (p.Puuid, p.TeamId, p.ChampionId)).ToHashSet();
        return this with
        {
            Participants = participants,
            Analysis = Analysis == null ? null : Analysis with
            {
                Participants = Analysis.Participants.Where(p => visible.Contains((p.Puuid, p.TeamId, p.ChampionId))).ToList(),
                // A legacy aggregate may include hidden participants.
                Teams = Analysis.HistoryQueue == null ? [] : Analysis.Teams
            }
        };
    }
}
