using System.IO.Compression;
using System.Text.Json;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

internal static class HistoricalFactJournal
{
    private const int MaxFacts = 32;
    private const int MaxCompressedBytes = 64 * 1024;
    private const int MaxExpandedBytes = 256 * 1024;

    public static byte[] Encode(IReadOnlyCollection<HistoricalParticipantFact> facts)
    {
        if (facts.Count > MaxFacts) throw new InvalidDataException("Historical match exceeds supported participant count.");
        var expanded = JsonSerializer.SerializeToUtf8Bytes(facts.OrderBy(f => f.SourceParticipantId));
        if (expanded.Length > MaxExpandedBytes) throw new InvalidDataException("Historical journal exceeds expanded size bound.");
        using var target = new MemoryStream();
        using (var compressor = new BrotliStream(target, CompressionLevel.Optimal, leaveOpen: true)) compressor.Write(expanded);
        if (target.Length > MaxCompressedBytes) throw new InvalidDataException("Historical journal exceeds compressed size bound.");
        return target.ToArray();
    }

    public static IReadOnlyList<HistoricalParticipantFact> DecodeVerified(HistoricalMatchManifest manifest)
    {
        if (manifest.FactPayload.Length is 0 or > MaxCompressedBytes || manifest.FactCount is < 0 or > MaxFacts ||
            manifest.FactCount != manifest.SourceParticipantCount)
            throw new InvalidDataException("Historical match journal bounds failed.");
        using var source = new MemoryStream(manifest.FactPayload, writable: false);
        using var decoder = new BrotliStream(source, CompressionMode.Decompress);
        using var expanded = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = decoder.Read(buffer)) > 0)
        {
            if (expanded.Length + read > MaxExpandedBytes) throw new InvalidDataException("Historical match journal expansion bound exceeded.");
            expanded.Write(buffer, 0, read);
        }
        HistoricalParticipantFact[] facts;
        try { facts = JsonSerializer.Deserialize<HistoricalParticipantFact[]>(expanded.GetBuffer().AsSpan(0, (int)expanded.Length)) ?? []; }
        catch (JsonException error) { throw new InvalidDataException("Historical match journal contains invalid facts.", error); }
        if (!MatchesManifest(manifest, facts)) throw new InvalidDataException("Historical match journal SHA-256 failed.");
        return facts;
    }

    public static bool TryDecode(HistoricalMatchManifest manifest, out IReadOnlyList<HistoricalParticipantFact> facts)
    {
        try { facts = DecodeVerified(manifest); return true; }
        catch (Exception error) when (error is InvalidDataException or IOException or InvalidOperationException)
        { facts = []; return false; }
    }

    public static bool MatchesManifest(HistoricalMatchManifest manifest, IReadOnlyCollection<HistoricalParticipantFact> facts) =>
        facts.Count == manifest.FactCount && facts.Count == manifest.SourceParticipantCount && facts.Count <= MaxFacts &&
        facts.All(f => f is not null) &&
        facts.Select(f => f.SourceParticipantId).Distinct().Count() == facts.Count &&
        facts.All(f => f.MatchId == manifest.MatchId && f.SchemaVersion == manifest.SchemaVersion && f.Patch == manifest.Patch &&
            f.SourceParticipantId != Guid.Empty && f.ItemIds is { Length: <= 32 }) && HistoricalFactProjection.ContentHash(facts) == manifest.ContentSha256;
}
