using Hangfire.Client;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;

namespace Transcendence.Service.Core.Services.Jobs;

[AttributeUsage(AttributeTargets.Method)]
public sealed class CoalesceAnalyticsRunAttribute : JobFilterAttribute, IClientFilter
{
    private const string LeaseItem = "analytics-recurring-creation-lease";
    private const string JobIdField = "JobId";

    private static string Key(Job job) => $"analytics:pending:{job.Type.FullName}:{job.Method.Name}";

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
            if (previous is not null && previous.State != SucceededState.StateName &&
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
