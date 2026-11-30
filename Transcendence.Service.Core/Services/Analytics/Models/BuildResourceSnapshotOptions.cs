namespace Transcendence.Service.Core.Services.Analytics.Models;

public sealed class BuildResourceSnapshotOptions
{
    public int MatchBatchSize { get; set; } = 500;
    public int CommandTimeoutSeconds { get; set; } = 120;
    public int MaxRunSeconds { get; set; } = 180;
    public int MaxBatchesPerRun { get; set; } = 50;
    public int IdleScanIntervalMinutes { get; set; } = 50;
}
