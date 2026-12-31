using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Data;

internal static class ProPlayrateChanges
{
    internal static void Capture(IReadOnlyList<EntityEntry> changed, DbSet<ProPlayrateChange> changes)
    {
        var participants = changed.Where(e => e.Entity is MatchParticipant)
            .Where(e => e.State is EntityState.Added or EntityState.Deleted ||
                        e.State == EntityState.Modified && e.Properties.Any(p => p.IsModified &&
                            p.Metadata.Name is nameof(MatchParticipant.Puuid) or nameof(MatchParticipant.MatchId)
                                or nameof(MatchParticipant.ChampionId) or nameof(MatchParticipant.Win)
                                or nameof(MatchParticipant.TeamPosition) or nameof(MatchParticipant.GameEndedInEarlySurrender)))
            .ToList();
        var matches = changed.Where(e => e.Entity is Match)
            .Where(e => e.State == EntityState.Deleted || e.State == EntityState.Modified && e.Properties.Any(p =>
                p.IsModified && p.Metadata.Name is nameof(Match.Status) or nameof(Match.Patch)
                    or nameof(Match.QueueId) or nameof(Match.QueueType) or nameof(Match.PlatformRegion)
                    or nameof(Match.EndOfGameResult)))
            .ToList();
        if (participants.Count == 0 && matches.Count == 0) return;

        var pending = changed.Where(e => e.State == EntityState.Added).Select(e => e.Entity).OfType<ProPlayrateChange>()
            .ToDictionary(e => e.MatchId);
        ProPlayrateChange For(Guid id)
        {
            if (pending.TryGetValue(id, out var existing)) return existing;
            var change = new ProPlayrateChange { Id = Guid.CreateVersion7(), MatchId = id };
            changes.Add(change);
            pending.Add(id, change);
            return change;
        }

        foreach (var group in participants.GroupBy(e => ((MatchParticipant)e.Entity).MatchId))
        {
            var change = For(group.Key);
            var players = group.Where(e => e.State != EntityState.Added)
                .Select(e => e.OriginalValues.GetValue<string?>(nameof(MatchParticipant.Puuid)))
                .Concat(group.Where(e => e.State != EntityState.Deleted).Select(e => ((MatchParticipant)e.Entity).Puuid))
                .Where(p => !string.IsNullOrWhiteSpace(p));
            change.Players = JsonSerializer.Serialize((JsonSerializer.Deserialize<string[]>(change.Players) ?? [])
                .Concat(players).Distinct(StringComparer.Ordinal));
        }
        foreach (var match in matches)
        {
            var change = For(((Match)match.Entity).Id);
            if (match.State == EntityState.Deleted)
                change.RemovedPatch = match.OriginalValues.GetValue<string?>(nameof(Match.Patch));
            else
                change.ResolveParticipants = true;
        }
    }
}
