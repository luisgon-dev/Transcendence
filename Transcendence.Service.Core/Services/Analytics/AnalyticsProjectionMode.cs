namespace Transcendence.Service.Core.Services.Analytics;

public enum AnalyticsProjectionMode
{
    Incremental,
    Backfill,
    Archive
}

public interface IAnalyticsPressureGate
{
    ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken);
}
