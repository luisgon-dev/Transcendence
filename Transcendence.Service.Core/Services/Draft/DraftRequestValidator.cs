using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Draft;

public static class DraftRequestValidator
{
    public static readonly string[] Roles = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];
    public static readonly string[] Regions = ["ALL", "NA1", "EUW1", "EUN1", "KR", "BR1", "JP1", "LA1", "LA2", "OC1", "RU", "TR1"];
    public const int MaximumPoolSize = 30;

    public static string NormalizeRole(string? role)
    {
        var token = role?.Trim().ToUpperInvariant();
        token = token switch
        {
            "MID" => "MIDDLE", "ADC" or "BOT" => "BOTTOM", "SUPPORT" => "UTILITY", _ => token
        };
        if (token == null || !Roles.Contains(token))
            throw new ArgumentException("Choose a valid assigned role.");
        return token;
    }

    public static (string RankTier, string Region, string? Patch) NormalizeScope(string? rankTier, string? region, string? patch)
    {
        if (rankTier?.Length > 32 || region?.Length > 16 || patch?.Length > 32)
            throw new ArgumentException("The draft scope is too long.");
        var rank = string.IsNullOrWhiteSpace(rankTier) ? RankTierCatalog.EmeraldPlusScope : RankTierCatalog.NormalizeScopeToken(rankTier);
        if (!RankTierCatalog.RankScopeTokens.Contains(rank))
            throw new ArgumentException("Choose a supported rank scope.");
        var normalizedRegion = AnalyticsRegionCatalog.NormalizeOrDefault(region);
        if (!Regions.Contains(normalizedRegion))
            throw new ArgumentException("Choose a supported region.");
        var normalizedPatch = string.IsNullOrWhiteSpace(patch) ? null : patch.Trim();
        if (normalizedPatch != null)
        {
            var parts = normalizedPatch.Split('.');
            if (parts.Length != 2 || parts.Any(part => part.Length == 0 || !part.All(char.IsAsciiDigit)))
                throw new ArgumentException("Choose a valid patch.");
        }
        return (rank, normalizedRegion, normalizedPatch);
    }

    public static DraftAnalysisRequest Normalize(DraftAnalysisRequest? request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var role = NormalizeRole(request.Role);
        var (rank, region, patch) = NormalizeScope(request.RankTier, request.Region, request.Patch);
        var allies = NormalizeSide(request.Allies);
        var enemies = NormalizeSide(request.Enemies);
        if (request.Bans == null || request.Bans.Count > 10 || request.Bans.Any(x => x <= 0) ||
            request.Bans.Distinct().Count() != request.Bans.Count)
            throw new ArgumentException("Select up to ten distinct banned champions.");
        if (request.ChampionPool == null || request.ChampionPool.Count > MaximumPoolSize ||
            request.ChampionPool.Any(x => x <= 0) || request.ChampionPool.Distinct().Count() != request.ChampionPool.Count)
            throw new ArgumentException($"Select up to {MaximumPoolSize} distinct pool champions.");
        var picked = allies.Concat(enemies).Select(x => x.ChampionId).Concat(request.Bans).ToArray();
        if (picked.Distinct().Count() != picked.Length)
            throw new ArgumentException("A champion cannot be picked twice or picked and banned.");
        var local = request.LocalChampionId;
        if (local != null)
        {
            var pick = allies.FirstOrDefault(x => x.ChampionId == local);
            if (pick == null || (pick.Role != null && pick.Role != role) ||
                allies.Any(x => x.ChampionId != local && x.Role == role))
                throw new ArgumentException("The local champion must be in the allied role being explored.");
        }
        return request with
        {
            Role = role, Allies = allies, Enemies = enemies, Patch = patch, RankTier = rank, Region = region,
            Bans = request.Bans.Order().ToArray(), ChampionPool = request.ChampionPool.Order().ToArray()
        };
    }

    public static void ValidateCatalog(DraftAnalysisRequest request, IReadOnlySet<int> championIds)
    {
        if (request.Allies.Concat(request.Enemies).Select(x => x.ChampionId)
            .Concat(request.Bans).Concat(request.ChampionPool).Any(x => !championIds.Contains(x)))
            throw new ArgumentException("One or more selected champions are not in the champion catalog.");
    }

    private static DraftPick[] NormalizeSide(IReadOnlyList<DraftPick>? picks)
    {
        if (picks == null || picks.Count > 5 || picks.Any(p => p == null || p.ChampionId <= 0))
            throw new ArgumentException("Select up to five valid champions on each team.");
        var normalized = picks.Select(p => p with { Role = string.IsNullOrWhiteSpace(p.Role) ? null : NormalizeRole(p.Role) }).ToArray();
        var assigned = normalized.Where(p => p.Role != null).Select(p => p.Role).ToArray();
        if (assigned.Distinct().Count() != assigned.Length)
            throw new ArgumentException("Each assigned role may appear only once per team.");
        return normalized.OrderBy(p => Array.IndexOf(Roles, p.Role)).ThenBy(p => p.ChampionId).ToArray();
    }
}
