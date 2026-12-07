using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Transcendence.Data.Models.LoL.Account;

namespace Transcendence.Data;

internal static class RankedRefreshChanges
{
    internal const string SoloQueue = "RANKED_SOLO_5x5";

    internal static void Capture(IReadOnlyList<EntityEntry> changed, DbSet<RankedRefreshChange> changes)
    {
        var ids = new HashSet<Guid>();
        foreach (var entry in changed)
        {
            if (entry.Entity is Rank rank)
            {
                if (entry.State == EntityState.Modified && !entry.Property(nameof(Rank.Tier)).IsModified &&
                    !entry.Property(nameof(Rank.QueueType)).IsModified && !entry.Property(nameof(Rank.SummonerId)).IsModified)
                    continue;
                if (entry.State != EntityState.Added && entry.OriginalValues.GetValue<string>(nameof(Rank.QueueType)) == SoloQueue)
                    ids.Add(entry.OriginalValues.GetValue<Guid>(nameof(Rank.SummonerId)));
                if (entry.State != EntityState.Deleted && rank.QueueType == SoloQueue) ids.Add(rank.SummonerId);
            }
            else if (entry.Entity is Summoner summoner && AffectsRefreshOrder(entry))
                ids.Add(summoner.Id);
        }
        if (ids.Count == 0) return;
        ids.ExceptWith(changed.Where(e => e.State == EntityState.Added).Select(e => e.Entity)
            .OfType<RankedRefreshChange>().Select(e => e.SummonerId));
        changes.AddRange(ids.Select(id => new RankedRefreshChange { SummonerId = id }));
    }

    private static bool AffectsRefreshOrder(EntityEntry entry) =>
        entry.State == EntityState.Deleted || entry.State == EntityState.Modified &&
        (entry.Property(nameof(Summoner.UpdatedAt)).IsModified || entry.Property(nameof(Summoner.PlatformRegion)).IsModified ||
         ChangedPresence(entry.Property(nameof(Summoner.LastActiveAtUtc))) || ChangedPresence(entry.Property(nameof(Summoner.GameName))) ||
         ChangedPresence(entry.Property(nameof(Summoner.TagLine))));

    private static bool ChangedPresence(PropertyEntry property) =>
        property.IsModified && (property.OriginalValue is null) != (property.CurrentValue is null);
}
