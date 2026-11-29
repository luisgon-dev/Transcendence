using System.IO.Compression;
using System.Text.Json;
using Camille.RiotGames.MatchV5;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed record CoachingTimelinePoint(int ParticipantId, int Gold, int Xp, int Cs, int Level, int? X, int? Y);
public sealed record CoachingTimelineFrame(int TimestampMs, IReadOnlyList<CoachingTimelinePoint> Participants);
public sealed record CoachingTimelineEvent(int TimestampMs, string Kind, int? ActorId, int? VictimId,
    int? TeamId, string? Detail, IReadOnlyList<int> AssistIds, int? X, int? Y);
public sealed record CoachingItemMilestone(int ParticipantId, int ItemId, int TimestampMs, string Category);
public sealed record CoachingTimelineData(bool EventCoverageComplete, bool ItemCoverageComplete,
    IReadOnlyList<CoachingTimelineFrame> Frames, IReadOnlyList<CoachingTimelineEvent> Events,
    IReadOnlyList<CoachingItemMilestone> Items);

public static class CoachingTimelineCodec
{
    public const int RichCaptureVersion = 1;
    public const int ReconstructedCaptureVersion = 0;
    public const int MaxFrames = 181;
    public const int MaxEvents = 2_000;
    public const int MaxItems = 256;
    private const int MaxCompressedBytes = 384 * 1024;
    private const int MaxExpandedBytes = 3 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> SupportedEvents = new(StringComparer.Ordinal)
    {
        "CHAMPION_KILL", "ELITE_MONSTER_KILL", "BUILDING_KILL", "WARD_PLACED", "WARD_KILL", "TURRET_PLATE_DESTROYED"
    };

    public static CoachingTimelineData Capture(FramesTimeLine[] frames, IReadOnlyList<ParticipantBuildPath> buildPaths,
        bool itemCoverageComplete)
    {
        var sourceFrames = frames.Where(f => f is not null && f.Timestamp >= 0).OrderBy(f => f.Timestamp).ToArray();
        var keptFrames = sourceFrames.Take(MaxFrames).ToArray();
        var projected = keptFrames.Where(f => f.ParticipantFrames is not null).Select(f => new CoachingTimelineFrame(
            f.Timestamp, f.ParticipantFrames!.Where(p => p.Key is >= 1 and <= 10 && p.Value is not null)
                .OrderBy(p => p.Key).Select(p => new CoachingTimelinePoint(p.Key, p.Value.TotalGold, p.Value.Xp,
                    p.Value.MinionsKilled + p.Value.JungleMinionsKilled, p.Value.Level, p.Value.Position?.X,
                    p.Value.Position?.Y)).ToArray())).ToArray();

        var events = keptFrames.SelectMany(f => f.Events ?? []).Where(e => e is not null &&
                e.Timestamp is >= 0 and <= int.MaxValue && e.Type is not null && SupportedEvents.Contains(e.Type))
            .OrderBy(e => e.Timestamp).Take(MaxEvents + 1).ToArray();
        var projectedEvents = events.Take(MaxEvents).Select(e => new CoachingTimelineEvent(
            (int)e.Timestamp, e.Type!, e.KillerId ?? e.CreatorId ?? e.ParticipantId,
            e.VictimId, e.KillerTeamId.HasValue ? (int)e.KillerTeamId.Value : e.TeamId.HasValue ? (int)e.TeamId.Value : null,
            e.Type switch
            {
                "BUILDING_KILL" => JoinDetail(e.BuildingType, e.TowerType, e.LaneType),
                "ELITE_MONSTER_KILL" => JoinDetail(e.MonsterType, e.MonsterSubType),
                "WARD_PLACED" or "WARD_KILL" => LimitDetail(e.WardType),
                "TURRET_PLATE_DESTROYED" => LimitDetail(e.LaneType),
                _ => null
            },
            (e.AssistingParticipantIds ?? []).Where(id => id is >= 1 and <= 10).Distinct().Take(10).ToArray(),
            e.Position?.X, e.Position?.Y)).ToArray();
        var items = buildPaths.SelectMany(path => path.Purchases.Select(purchase => new CoachingItemMilestone(
                path.ParticipantId, purchase.ItemId, purchase.TimestampMs, purchase.Category.ToString())))
            .OrderBy(i => i.TimestampMs).Take(MaxItems + 1).ToArray();
        return new CoachingTimelineData(sourceFrames.Length == frames.Length && keptFrames.Length == sourceFrames.Length &&
                                        projected.Length == sourceFrames.Length && events.Length <= MaxEvents &&
                                        keptFrames.All(f => f.Events is not null),
            itemCoverageComplete && items.Length <= MaxItems, projected, projectedEvents, items.Take(MaxItems).ToArray());
    }

    public static CoachingTimelineData Reconstruct(IEnumerable<MatchParticipantTimelineSnapshot> snapshots,
        IEnumerable<MatchParticipantItemPurchase> items, bool itemCoverageComplete)
    {
        var frames = snapshots.Where(s => s.FrameTimestampMs >= 0)
            .GroupBy(s => s.FrameTimestampMs).OrderBy(g => g.Key).Take(MaxFrames)
            .Select(g => new CoachingTimelineFrame(g.Key, g.GroupBy(s => s.ParticipantId)
                .Select(group => group.First()).Where(s => s.ParticipantId is >= 1 and <= 10)
                .Select(s => new CoachingTimelinePoint(s.ParticipantId, s.Gold, s.Xp, s.Cs, s.Level, null, null))
                .OrderBy(p => p.ParticipantId).ToArray())).ToArray();
        var milestones = items.OrderBy(i => i.TimestampMs).Take(MaxItems + 1).Select(i =>
            new CoachingItemMilestone(i.ParticipantId, i.ItemId, i.TimestampMs, i.Category.ToString())).ToArray();
        return new CoachingTimelineData(false, itemCoverageComplete && milestones.Length <= MaxItems,
            frames, [], milestones.Take(MaxItems).ToArray());
    }

    public static CoachingTimelinePayload CreatePayload(Guid matchId, int version, DateTime capturedAtUtc,
        CoachingTimelineData data)
    {
        var bytes = Compress(data);
        if (bytes.Length > MaxCompressedBytes)
        {
            data = data with { EventCoverageComplete = false, Events = [] };
            bytes = Compress(data);
        }
        if (bytes.Length > MaxCompressedBytes)
        {
            data = data with { Frames = data.Frames.Where((_, i) => i % 2 == 0).Take(90).ToArray(),
                EventCoverageComplete = false };
            bytes = Compress(data);
        }
        if (bytes.Length > MaxCompressedBytes)
            throw new InvalidDataException("Coaching timeline payload exceeded its compressed size limit.");
        return new CoachingTimelinePayload { MatchId = matchId, CaptureVersion = version, CapturedAtUtc = capturedAtUtc,
            Payload = bytes, EventCoverageComplete = data.EventCoverageComplete };
    }

    public static CoachingTimelineData Read(CoachingTimelinePayload payload)
    {
        if (payload.Payload.Length is 0 or > MaxCompressedBytes ||
            payload.CaptureVersion is < ReconstructedCaptureVersion or > RichCaptureVersion)
            throw new InvalidDataException("Unsupported coaching timeline payload.");
        using var source = new MemoryStream(payload.Payload, writable: false);
        using var decompressor = new BrotliStream(source, CompressionMode.Decompress);
        using var destination = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        try
        {
            while ((read = decompressor.Read(buffer)) > 0)
            {
                if (destination.Length + read > MaxExpandedBytes)
                    throw new InvalidDataException("Coaching timeline payload exceeded its expanded size limit.");
                destination.Write(buffer, 0, read);
            }
        }
        catch (InvalidOperationException exception) { throw new InvalidDataException("Malformed Brotli coaching payload.", exception); }
        destination.Position = 0;
        var result = JsonSerializer.Deserialize<CoachingTimelineData>(destination, JsonOptions);
        if (result is null || result.Frames is null || result.Events is null || result.Items is null ||
            result.Frames.Count > MaxFrames || result.Events.Count > MaxEvents || result.Items.Count > MaxItems ||
            result.Frames.Any(f => f is null || f.TimestampMs < 0 || f.Participants is null || f.Participants.Count > 10 ||
                f.Participants.Any(p => p is null || p.ParticipantId is < 1 or > 10) ||
                f.Participants.Select(p => p.ParticipantId).Distinct().Count() != f.Participants.Count) ||
            result.Events.Any(e => e is null || e.TimestampMs < 0 || e.AssistIds is null || e.AssistIds.Count > 10 ||
                e.Kind is null || !SupportedEvents.Contains(e.Kind)) ||
            result.Items.Any(i => i is null || i.ParticipantId is < 1 or > 10 || i.ItemId <= 0 || i.TimestampMs < 0))
            throw new InvalidDataException("Invalid coaching timeline payload.");
        return result with { EventCoverageComplete = result.EventCoverageComplete && payload.EventCoverageComplete };
    }

    private static byte[] Compress(CoachingTimelineData data)
    {
        using var destination = new MemoryStream();
        using (var compressor = new BrotliStream(destination, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(compressor, data, JsonOptions);
        return destination.ToArray();
    }

    private static string? JoinDetail(params string?[] details) => LimitDetail(string.Join(" / ", details
        .Where(d => !string.IsNullOrWhiteSpace(d))));

    private static string? LimitDetail(string? detail) => string.IsNullOrWhiteSpace(detail) ? null :
        detail.Length <= 80 ? detail : detail[..80];
}
