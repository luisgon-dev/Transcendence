using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.Service.Core.Services.Coaching;

internal sealed record ArchivedCoachingFrame(Guid MatchId, int ParticipantId, int TimestampMs, int Gold, int Xp, int Cs, int Level);
internal sealed record ArchivedCoachingPurchase(Guid MatchId, int ParticipantId, int ItemId, int TimestampMs, string Category);

internal static class CoachingArchiveProjection
{
    internal static async Task AccumulateAsync(TranscendenceContext db, IReadOnlyCollection<HistoricalSourceMatch> matches,
        IReadOnlyCollection<HistoricalSourceParticipant> participants, IEnumerable<HistoricalSourceItem> items,
        IEnumerable<HistoricalSourceAnchor> anchors, IReadOnlyDictionary<Guid, ResolvedRankObservation> observations,
        CancellationToken ct, IReadOnlyCollection<ArchivedCoachingFrame>? reviewFrames = null,
        IReadOnlyCollection<ArchivedCoachingPurchase>? reviewPurchases = null)
    {
        if (matches.Count == 0) return;
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('transcendence:coaching-facts', 0))", ct);
        var eligible = matches.Where(m => !string.IsNullOrWhiteSpace(m.RiotMatchId) &&
            m.DurationSeconds >= CoachingFactBuilder.MinimumDurationSeconds).ToArray();
        var ids = eligible.Select(m => m.Id).ToArray();
        var existing = await db.Set<CoachingMatchMaterialization>().Where(l => ids.Contains(l.MatchId))
            .ToDictionaryAsync(l => l.MatchId, ct);
        var retainedFacts = (await db.Set<CoachingMatchFact>().Where(f => ids.Contains(f.MatchId)).ToListAsync(ct))
            .ToLookup(f => f.MatchId);
        var participantsByMatch = participants.ToLookup(p => p.MatchId);
        var retainedPayloads = await db.Set<CoachingTimelinePayload>().Where(p => ids.Contains(p.MatchId))
            .ToDictionaryAsync(p => p.MatchId, ct);
        var anchorsByMatch = anchors.ToLookup(a => a.MatchId);
        var framesByMatch = (reviewFrames ?? []).ToLookup(f => f.MatchId);
        var purchasesByMatch = (reviewPurchases ?? []).ToLookup(p => p.MatchId);
        var now = DateTime.UtcNow;
        var dirtyScopes = new HashSet<(string Patch, int ChampionId, string Role)>();
        void Dirty(IEnumerable<CoachingMatchFact> facts)
        {
            foreach (var fact in facts.Where(f => f.Role.Length > 0 && f.ChampionId > 0))
                dirtyScopes.Add((fact.Patch, fact.ChampionId, fact.Role));
        }
        foreach (var source in eligible)
        {
            var priorLedger = existing.GetValueOrDefault(source.Id);
            var retained = retainedPayloads.GetValueOrDefault(source.Id);
            var priorFacts = retainedFacts[source.Id].ToDictionary(f => f.SummonerId);
            var expectedSummoners = participantsByMatch[source.Id].Select(p => p.SummonerId)
                .Where(id => id != Guid.Empty).ToHashSet();
            var freshLedger = priorLedger is not null && priorLedger.Version >= CoachingFactBuilder.RequiredVersion(source.DurationSeconds, retained?.CapturedAtUtc) &&
                priorLedger.SourceFetchedAtUtc == source.FetchedAtUtc &&
                (!source.TimelineAtUtc.HasValue || priorLedger.SourceTimelineSuccessAtUtc >= source.TimelineAtUtc) &&
                priorLedger.TimelineCapturedAtUtc == retained?.CapturedAtUtc;
            CoachingTimelineData? retainedReview = null;
            if (retained is not null)
            {
                try { retainedReview = CoachingTimelineCodec.Read(retained); }
                catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException) { }
            }
            if (freshLedger && expectedSummoners.SetEquals(priorFacts.Keys) && (retained is null || retainedReview is not null)) continue;
            Dirty(priorFacts.Values);
            var match = new Match { Id = source.Id, MatchId = source.RiotMatchId, Patch = source.Patch,
                PlatformRegion = source.Region, MatchDate = source.MatchDate, Duration = source.DurationSeconds,
                QueueId = 420, Status = FetchStatus.Success };
            var roster = participantsByMatch[source.Id].Where(p => p.SummonerId != Guid.Empty).Select(p => new MatchParticipant
            {
                Id = p.Id, MatchId = source.Id, Match = match, SummonerId = p.SummonerId,
                Summoner = new Summoner { Id = p.SummonerId }, ParticipantId = p.ParticipantId, TeamId = p.TeamId,
                ChampionId = p.ChampionId, TeamPosition = p.Role, Win = p.Win, Kills = p.Kills, Deaths = p.Deaths,
                Assists = p.Assists, GoldEarned = p.GoldEarned, TotalMinionsKilled = p.Cs,
                VisionScore = p.VisionScore, TotalDamageDealtToChampions = p.TotalDamage
            }).ToArray();
            var frames = framesByMatch[source.Id].Where(f => f.TimestampMs >= 0 && f.ParticipantId is >= 1 and <= 10)
                .GroupBy(f => f.TimestampMs).OrderBy(f => f.Key).Take(CoachingTimelineCodec.MaxFrames)
                .Select(f => new CoachingTimelineFrame(f.Key, f.GroupBy(p => p.ParticipantId).Select(p => p.First())
                    .OrderBy(p => p.ParticipantId).Select(p => new CoachingTimelinePoint(p.ParticipantId, p.Gold, p.Xp, p.Cs,
                        p.Level, null, null)).ToArray())).ToArray();
            var purchases = purchasesByMatch[source.Id].Where(p => p.ParticipantId is >= 1 and <= 10 && p.ItemId > 0 &&
                    p.TimestampMs >= 0 && Enum.TryParse<BuildItemCategory>(p.Category, out _))
                .OrderBy(p => p.TimestampMs).Take(CoachingTimelineCodec.MaxItems + 1).ToArray();
            var itemCoverage = reviewPurchases is not null && source.TimelineAtUtc.HasValue && purchases.Length <= CoachingTimelineCodec.MaxItems;
            var milestones = purchases.Take(CoachingTimelineCodec.MaxItems).Select(p => new CoachingItemMilestone(
                p.ParticipantId, p.ItemId, p.TimestampMs, p.Category)).ToArray();
            var review = retainedReview ?? new CoachingTimelineData(false, itemCoverage, frames, [], milestones);
            CoachingTimelineData? metricSource = review.Frames.Count > 0 || review.Items.Count > 0 ? review : null;
            if (review.Frames.Count == 0 && source.DurationSeconds >= 15 * 60)
            {
                var anchorFrames = anchorsByMatch[source.Id].Where(a => a.FrameTimestampMs is >= 810000 and <= TimelineClock.LastLaneMs &&
                        !(a.QualityFlags?.Contains("SHORT_GAME", StringComparison.Ordinal) ?? false) && a.ParticipantId is >= 1 and <= 10)
                    .GroupBy(a => a.FrameTimestampMs).OrderBy(a => a.Key).Select(a => new CoachingTimelineFrame(a.Key,
                        a.GroupBy(p => p.ParticipantId).Select(p => p.First()).Select(p => new CoachingTimelinePoint(
                            p.ParticipantId, p.Gold, p.Xp, p.Cs, 0, null, null)).ToArray())).ToArray();
                if (anchorFrames.Length > 0) metricSource = review with { Frames = anchorFrames };
            }
            var projected = CoachingFactBuilder.Build(match, roster, metricSource, observations);
            if (review.Frames.Count == 0)
                foreach (var fact in projected) fact.HasTimeline = false;
            Dirty(projected);
            foreach (var fact in projected)
            {
                if (priorFacts.Remove(fact.SummonerId, out var previous))
                    db.Entry(previous).CurrentValues.SetValues(fact);
                else db.Set<CoachingMatchFact>().Add(fact);
            }
            db.Set<CoachingMatchFact>().RemoveRange(priorFacts.Values);

            DateTime? capturedAt = retained?.CapturedAtUtc;
            if (retainedReview is null && (review.Frames.Count > 0 || review.Items.Count > 0))
            {
                capturedAt = source.TimelineAtUtc ?? now;
                var repaired = CoachingTimelineCodec.CreatePayload(source.Id,
                    CoachingTimelineCodec.ReconstructedCaptureVersion, capturedAt.Value, review);
                if (retained is null) db.Set<CoachingTimelinePayload>().Add(repaired);
                else db.Entry(retained).CurrentValues.SetValues(repaired);
            }
            else if (retained is not null && retainedReview is null)
            {
                capturedAt = null;
                db.Set<CoachingTimelinePayload>().Remove(retained);
            }
            var replacement = new CoachingMatchMaterialization
            {
                MatchId = source.Id, Version = CoachingFactBuilder.FactVersion, SourceFetchedAtUtc = source.FetchedAtUtc,
                SourceTimelineSchemaVersion = priorLedger?.SourceTimelineSchemaVersion ?? 0, SourceTimelineSuccessAtUtc = source.TimelineAtUtc,
                TimelineCapturedAtUtc = capturedAt, MaterializedAtUtc = now
            };
            if (priorLedger is null) db.Set<CoachingMatchMaterialization>().Add(replacement);
            else db.Entry(priorLedger).CurrentValues.SetValues(replacement);
        }
        var scopes = dirtyScopes.ToArray();
        if (scopes.Length == 0) return;
        var patches = scopes.Select(s => s.Patch).Distinct().ToArray();
        var champions = scopes.Select(s => s.ChampionId).Distinct().ToArray();
        var roles = scopes.Select(s => s.Role).Distinct().ToArray();
        var queued = (await db.Set<CoachingBenchmarkWork>().AsNoTracking().Where(w => patches.Contains(w.Patch) &&
            champions.Contains(w.ChampionId) && roles.Contains(w.Role)).ToListAsync(ct)).Select(w => (w.Patch, w.ChampionId, w.Role)).ToHashSet();
        foreach (var scope in scopes.Where(s => !queued.Contains(s)))
            db.Set<CoachingBenchmarkWork>().Add(new CoachingBenchmarkWork { Patch = scope.Patch, ChampionId = scope.ChampionId,
                Role = scope.Role, DirtyAtUtc = now });
    }
}
