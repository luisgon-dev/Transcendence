using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed class ChampionBuildReadBudget(IStorageMaintenanceSliceGate? gate = null, IAnalyticsPressureGate? pressure = null)
{
    private bool active;
    internal int CompletedPages { get; private set; }

    internal void RecordPage() => CompletedPages++;

    internal async Task<T> RunLargeScopeAsync<T>(Func<Task<T>> work)
    {
        active = true;
        CompletedPages = 0;
        try { return await work(); }
        finally { active = false; }
    }

    internal static Task<T> ReadAsync<T>(ChampionBuildReadBudget? budget, Func<CancellationToken, Task<T>> read, CancellationToken ct) =>
        budget is { active: true } ? budget.ReadPageAsync(read, ct) : read(ct);

    private async Task<T> ReadPageAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct))
            throw new StorageMaintenanceDeferredException("champion-build-page");
        var result = await StorageMaintenanceSlices.RunAsync(gate, "champion-build-page", read, ct);
        RecordPage();
        return result;
    }
}
