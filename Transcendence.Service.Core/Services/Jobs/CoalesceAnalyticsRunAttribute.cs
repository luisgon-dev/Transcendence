using Hangfire.Client;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Server;
using Hangfire.Storage;

namespace Transcendence.Service.Core.Services.Jobs;

[AttributeUsage(AttributeTargets.Method)]
public sealed class CoalesceAnalyticsRunAttribute : JobFilterAttribute, IClientFilter, IServerFilter
{
    public bool SkipSuperseded { get; set; }
    private const string LeaseItem = "analytics-recurring-creation-lease";
    private const string JobIdField = "JobId";
    private static readonly TimeSpan InitialStateGrace = TimeSpan.FromMinutes(10);

    private static string Key(Job job) => $"analytics:pending:{job.Type.FullName}:{job.Method.Name}";

    // Drain ticks created before coalescing was enabled. Never skip a manual invocation
    // or a different schedule that happens to use the same job method.
    public void OnPerforming(PerformingContext context)
    {
        if (!SkipSuperseded || context.BackgroundJob.Job.Args.Any(arg => arg is not CancellationToken)) return;
        var recurringId = context.GetJobParameter<string>("RecurringJobId", allowStale: true);
        if (string.IsNullOrEmpty(recurringId)) return;
        var latestId = context.Connection.GetAllEntriesFromHash("recurring-job:" + recurringId)?.GetValueOrDefault("LastJobId");
        if (string.IsNullOrEmpty(latestId) || latestId == context.BackgroundJob.Id) return;
        var latest = context.Connection.GetJobData(latestId);
        if (latest?.Job?.Method == context.BackgroundJob.Job.Method &&
            latest.CreatedAt > context.BackgroundJob.CreatedAt &&
            latest.State is "Enqueued" or "Processing" or "Succeeded")
        {
            // A worker restart can put the same job into Processing twice. Let it resume.
            var history = context.Storage.GetMonitoringApi().JobDetails(context.BackgroundJob.Id)?.History;
            if (history?.Count(s => s.StateName == ProcessingState.StateName) == 1)
                context.Canceled = true;
        }
    }

    public void OnPerformed(PerformedContext context) { }

    public void OnCreating(CreatingContext context)
    {
        var key = Key(context.Job);
        IDisposable lease;
        try
        {
            lease = context.Connection.AcquireDistributedLock(key, TimeSpan.FromSeconds(2));
        }
        catch (DistributedLockTimeoutException)
        {
            context.Canceled = true;
            return;
        }

        try
        {
            var previousId = context.Connection.GetAllEntriesFromHash(key)?.GetValueOrDefault(JobIdField);
            var previous = previousId is null ? null : context.Connection.GetJobData(previousId);
            // An interrupted Hangfire creation may leave a job with no initial state or queue
            // entry until its 30-day expiry. Let a later tick replace only that stale pointer.
            // Do not age out scheduled retries, enqueued work or a running job.
            var abandoned = previous is { State: null } && previous.CreatedAt < DateTime.UtcNow - InitialStateGrace;
            if (previous is not null && !abandoned && previous.State != SucceededState.StateName &&
                previous.State != DeletedState.StateName && previous.State != FailedState.StateName)
            {
                context.Canceled = true;
                lease.Dispose();
                return;
            }

            context.Items[LeaseItem] = lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void OnCreated(CreatedContext context)
    {
        if (!context.Items.Remove(LeaseItem, out var item) || item is not IDisposable lease)
            return;

        using (lease)
        {
            if (!context.Canceled && context.BackgroundJob is { } job)
            {
                using var transaction = context.Connection.CreateWriteTransaction();
                transaction.SetRangeInHash(Key(context.Job), [new KeyValuePair<string, string>(JobIdField, job.Id)]);
                transaction.Commit();
            }
        }
    }
}
