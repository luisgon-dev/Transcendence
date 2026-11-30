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
    public int IncrementalMaxMatchesPerRun { get; set; } = 200;
    public int IncrementalMaxDiscoveryPagesPerRun { get; set; } = 12;
    public int IncrementalMaxRunSeconds { get; set; } = 45;
    public int IncrementalMaxBenchmarkScopesPerRun { get; set; } = 12;
    public int IncrementalPriorityMatchesPerRun { get; set; } = 80;
    public int IncrementalInitialLookbackHours { get; set; } = 6;
    public int IncrementalVisibilityLagSeconds { get; set; } = 15;
    public int IncrementalOverlapMinutes { get; set; } = 60;
    public int IncrementalOverlapIntervalMinutes { get; set; } = 10;
}
