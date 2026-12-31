namespace Transcendence.Service.Core.Services.RiotApi;

public static class QueueCatalog
{
    public const int RankedSoloDuoQueueId = 420;
    public const int RankedFlexQueueId = 440;

    public const string QueueFamilyAll = "ALL";
    public const string QueueFamilyRankedSoloDuo = "RANKED_SOLO_DUO";
    public const string QueueFamilyRankedFlex = "RANKED_FLEX";
    public const string QueueFamilyNormalSummonersRift = "NORMAL_SR";
    public const string QueueFamilyAram = "ARAM";
    public const string QueueFamilyClash = "CLASH";
    public const string QueueFamilyArena = "ARENA";
    public const string QueueFamilyRotating = "ROTATING";
    public const string QueueFamilyBot = "BOT";
    public const string QueueFamilyCustom = "CUSTOM";
    public const string QueueFamilyOther = "OTHER";

    // Riot queue IDs are authoritative. Swarm and ARAM Mayhem play under different rules
    // from Arena and standard ARAM. Keep those modes out of both statistical populations.
    // https://static.developer.riotgames.com/docs/lol/queues.json
    private static readonly Dictionary<string, int[]> Families = new()
    {
        [QueueFamilyRankedSoloDuo] = [RankedSoloDuoQueueId],
        [QueueFamilyRankedFlex] = [RankedFlexQueueId],
        [QueueFamilyNormalSummonersRift] = [400, 430, 480, 490],
        [QueueFamilyAram] = [450],
        [QueueFamilyClash] = [700, 720],
        [QueueFamilyArena] = [1700, 1710],
        [QueueFamilyRotating] =
        [
            76, 78, 83, 98, 100, 310, 313, 315, 317, 318, 325, 600, 610, 900, 920, 940, 1020, 1300,
            1400, 1810, 1820, 1830, 1840, 1900, 2300, 2400
        ],
        [QueueFamilyBot] = [820, 830, 840, 850],
        [QueueFamilyCustom] = [0]
    };

    private static readonly Dictionary<int, string> FamilyById = Families
        .SelectMany(pair => pair.Value.Select(id => (id, pair.Key)))
        .ToDictionary(entry => entry.id, entry => entry.Key);
    private static readonly string[] KnownFamilies = [QueueFamilyAll, .. Families.Keys, QueueFamilyOther];
    internal static readonly int[] KnownQueueIds = [.. FamilyById.Keys];
    internal static readonly string[] NumericTypes = KnownQueueIds.Select(id => id.ToString()).ToArray();

    internal static int[] IdsForFamily(string family) => Families.GetValueOrDefault(family) ?? [];

    public static bool IsRankedAnalyticsQueue(int queueId)
    {
        return queueId == RankedSoloDuoQueueId;
    }

    public static bool IsInDefaultHistoryScope(int queueId)
    {
        return ResolveQueueFamily(queueId) is not (QueueFamilyCustom or QueueFamilyBot);
    }

    public static IReadOnlyList<string> GetKnownQueueFamilies()
    {
        return KnownFamilies;
    }

    public static int ParseQueueId(string? queueTypeOrId)
    {
        return int.TryParse(queueTypeOrId, out var queueId) ? queueId : 0;
    }

    public static string ResolveQueueFamily(int queueId) => FamilyById.GetValueOrDefault(queueId, QueueFamilyOther);

    // Older rows can store the ID in QueueType, or only have a textual family.
    internal static string StoredQueueFamily(int queueId, string? type, string? family)
    {
        if (queueId != 0) return ResolveQueueFamily(queueId);
        if (int.TryParse(type, out var legacyId) && FamilyById.TryGetValue(legacyId, out var value)) return value;
        return string.IsNullOrWhiteSpace(family) ? QueueFamilyCustom : family;
    }

    public static string ResolveQueueLabel(int queueId)
    {
        return queueId switch
        {
            RankedSoloDuoQueueId => "Ranked Solo/Duo",
            RankedFlexQueueId => "Ranked Flex",
            400 => "Normal Draft",
            430 => "Normal Blind",
            480 => "Swiftplay",
            490 => "Quickplay",
            450 => "ARAM",
            700 => "Clash",
            720 => "ARAM Clash",
            1700 or 1710 => "Arena",
            1810 or 1820 or 1830 or 1840 => "Swarm",
            2300 => "Brawl",
            2400 => "ARAM Mayhem",
            _ => queueId.ToString()
        };
    }
}
