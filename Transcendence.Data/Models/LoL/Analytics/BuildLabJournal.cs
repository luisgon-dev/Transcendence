namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class BuildLabStorageState
{
    public int Id { get; set; }
    public bool JournalActive { get; set; }
    public DateTime? ActivatedAtUtc { get; set; }
}

public sealed class BuildLabShardHead
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public long LastSequence { get; set; }
    public long PublishedSequence { get; set; }
    public int PendingRows { get; set; }
    public int PendingBatches { get; set; }
    public int ActiveSegments { get; set; }
    public long Revision { get; set; }
    public DateTime? FirstPendingAtUtc { get; set; }
    public DateTime? LastAppendedAtUtc { get; set; }
    public DateTime? LastCompactedAtUtc { get; set; }
}

public sealed class BuildLabJournalCell
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public long Sequence { get; set; }
    public string Role { get; set; } = "";
    public int OpponentChampionId { get; set; }
    public string Region { get; set; } = "";
    public long PrefixHash { get; set; }
    public BuildLabFamily Family { get; set; }
    public short Stage { get; set; }
    public string ActionKey { get; set; } = "";
    public short GoldBucket { get; set; }
    public int Games { get; set; }
    public int Wins { get; set; }
    public long TimingSecondsSum { get; set; }
}

public sealed class BuildLabPublishedSegment
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public Guid SegmentId { get; set; }
    public long FromSequence { get; set; }
    public long ThroughSequence { get; set; }
    public int CellCount { get; set; }
    public DateTime PublishedAtUtc { get; set; }
}

public sealed class BuildLabPublishedCell
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public Guid SegmentId { get; set; }
    public string Role { get; set; } = "";
    public int OpponentChampionId { get; set; }
    public string Region { get; set; } = "";
    public long PrefixHash { get; set; }
    public BuildLabFamily Family { get; set; }
    public short Stage { get; set; }
    public string ActionKey { get; set; } = "";
    public short GoldBucket { get; set; }
    public int Games { get; set; }
    public int Wins { get; set; }
    public long TimingSecondsSum { get; set; }
}

public sealed class BuildLabMergeWork
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public Guid FirstSegmentId { get; set; }
    public Guid SecondSegmentId { get; set; }
    public Guid TargetSegmentId { get; set; }
    public long FromSequence { get; set; }
    public long ThroughSequence { get; set; }
    public int ExpectedSourceRows { get; set; }
    public int ConsumedSourceRows { get; set; }
    public int TargetRows { get; set; }
    public int CleanupRows { get; set; }
    public bool Published { get; set; }
    public string LastRole { get; set; } = "";
    public int LastOpponentChampionId { get; set; } = int.MinValue;
    public string LastRegion { get; set; } = "";
    public long LastPrefixHash { get; set; } = long.MinValue;
    public short LastFamily { get; set; } = short.MinValue;
    public short LastStage { get; set; } = short.MinValue;
    public string LastActionKey { get; set; } = "";
    public short LastGoldBucket { get; set; } = short.MinValue;
    public DateTime StartedAtUtc { get; set; }
}
