using Hangfire.Common;
using Hangfire.Server;

namespace Transcendence.Service.Core.Services.Jobs;

internal sealed class TimelineDispatchAttribute : JobFilterAttribute, IServerFilter
{
    internal const string Parameter = "TimelineDiscoveryClaim";
    private static readonly AsyncLocal<TimelineDiscovery.Claim?> Execution = new();
    internal static TimelineDiscovery.Claim? Current => Execution.Value;

    public void OnPerforming(PerformingContext context) =>
        Execution.Value = context.GetJobParameter<TimelineDiscovery.Claim?>(Parameter, allowStale: true);

    public void OnPerformed(PerformedContext context) => Execution.Value = null;
}
