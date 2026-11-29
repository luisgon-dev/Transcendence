namespace Transcendence.Service.Core.Services.Coaching;

public sealed class CoachingOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxMatchesPerRun { get; set; } = 500;
    public int BatchSize { get; set; } = 40;
    public int MaxDiscoveryPagesPerRun { get; set; } = 24;
    public int DiscoveryPageSize { get; set; } = 500;
    public int MaxBenchmarkScopesPerRun { get; set; } = 40;
    public int MaxBenchmarkFactsPerScope { get; set; } = 25_000;
    public int MaxRunSeconds { get; set; } = 90;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int BatchDelayMilliseconds { get; set; } = 100;
    public int MaxWalMegabytesPerRun { get; set; } = 64;
}
