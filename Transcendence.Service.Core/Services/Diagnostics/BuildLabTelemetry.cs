using System.Diagnostics.Metrics;

namespace Transcendence.Service.Core.Services.Diagnostics;

/// <summary>
/// Worker telemetry for the Build Lab stats refresh. Every series exists from construction and reads 0
/// while Build Lab is disabled or has never run, which is what the provisioned alert rules rely on:
/// each guards on <c>&gt; 0</c> with noDataState OK, so a disabled feature never pages, and a zero
/// series proves the worker is alive where an absent one would not.
/// </summary>
public sealed class BuildLabTelemetry : IDisposable
{
    public const string MeterName = "Transcendence.BuildLab";

    private static readonly string[] Results = ["success", "error", "skipped"];

    private readonly Meter meter = new(MeterName, "2.0.0");
    private readonly Counter<long> eligibleTimelineArrivals;
    private readonly Counter<long> committedMatches;
    private readonly Counter<long> admissions;
    private readonly Counter<long> compactionRows;
    private readonly Histogram<double> sourceToCount;
    private readonly Counter<long> refreshRuns;
    private readonly Counter<long> matchesCounted;
    private readonly Counter<long> factPublications;
    private readonly Counter<long> firstFactPublications;
    private readonly Counter<long> factCaptures;
    private readonly Counter<long> factCaptureWal;
    private readonly Counter<long> pressureRetryMatches;
    // An anchor, not an age: the gauge subtracts it from the observation time so the reported age keeps
    // growing between runs instead of freezing at the value the last run wrote.
    private long lastSuccessUnixSeconds;
    private long backlogMatches;
    private long backlogSampleUnixSeconds;

    public BuildLabTelemetry()
    {
        eligibleTimelineArrivals = meter.CreateCounter<long>("transcendence_buildlab_eligible_timeline_arrivals",
            description: "Eligible detailed timelines committed by patch.");
        committedMatches = meter.CreateCounter<long>("transcendence_buildlab_committed_matches",
            description: "Matches committed by Build Lab discovery lane.");
        admissions = meter.CreateCounter<long>("transcendence_buildlab_journal_admission",
            description: "Journal admission events for rolled-back pages by mode and outcome.");
        compactionRows = meter.CreateCounter<long>("transcendence_buildlab_compaction_rows",
            description: "Source and written rows in committed Build Lab compaction slices.");
        sourceToCount = meter.CreateHistogram<double>("transcendence_buildlab_source_to_count", "s",
            "Seconds from timeline success to a committed Build Lab contribution in a recent discovery lane.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 10, 30, 60, 120, 300, 600, 1800, 3600, 7200, 86400] });
        refreshRuns = meter.CreateCounter<long>(
            "transcendence_buildlab_refresh_runs",
            description: "Build Lab stats refresh runs by result.");
        factCaptures = meter.CreateCounter<long>("transcendence_buildlab_fact_captures");
        factCaptureWal = meter.CreateCounter<long>("transcendence_buildlab_fact_capture_wal_bytes");
        firstFactPublications = meter.CreateCounter<long>("transcendence_buildlab_first_fact_publications");
        factPublications = meter.CreateCounter<long>("transcendence_buildlab_fact_publications");
        matchesCounted = meter.CreateCounter<long>(
            "transcendence_buildlab_matches_counted",
            description: "Matches whose build decisions were added to the Build Lab stats.");
        pressureRetryMatches = meter.CreateCounter<long>("transcendence_buildlab_pressure_retry_matches",
            description: "Matches committed by a delayed historical pressure retry.");
        meter.CreateObservableGauge(
            "transcendence_buildlab_last_success_age_seconds",
            () =>
            {
                var anchor = Interlocked.Read(ref lastSuccessUnixSeconds);
                return anchor == 0 ? 0 : Math.Max(1, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - anchor);
            },
            unit: "s",
            description: "Seconds since the Build Lab refresh last completed; 0 before the first run.");
        meter.CreateObservableGauge(
            "transcendence_buildlab_backlog_matches",
            () => Interlocked.Read(ref backlogMatches),
            description: "Eligible matches still to be counted, as of the latest successful backlog sample.");
        meter.CreateObservableGauge(
            "transcendence_buildlab_backlog_sample_unixtime",
            () => Interlocked.Read(ref backlogSampleUnixSeconds),
            unit: "s",
            description: "Unix timestamp of the latest exact backlog sample; 0 before the first sample.");

        foreach (var lane in new[] { "fresh", "overlap", "incremental", "backfill" })
            RecordCommitted(lane, 0);
        foreach (var operation in new[] { "tail", "merge", "cleanup" })
            RecordCompaction(operation, 0, 0);
        foreach (var result in Results)
            refreshRuns.Add(0, new KeyValuePair<string, object?>("result", result));
        matchesCounted.Add(0);
        pressureRetryMatches.Add(0);
    }

    public void RecordEligibleTimelineArrival(string patch) =>
        eligibleTimelineArrivals.Add(1, new KeyValuePair<string, object?>("patch", patch));

    public void RecordFactCapture(bool fresh, int matches, long wal)
    {
        var lane = new KeyValuePair<string, object?>("lane", fresh ? "fresh" : "history");
        factCaptures.Add(matches, lane);
        factCaptureWal.Add(wal, lane);
    }

    public void RecordFactPublication(bool fresh, int count, int first)
    {
        var lane = new KeyValuePair<string, object?>("lane", fresh ? "fresh" : "history");
        factPublications.Add(count, lane);
        firstFactPublications.Add(first, lane);
    }

    public void RecordCommitted(string lane, int matches) =>
        committedMatches.Add(matches, new KeyValuePair<string, object?>("lane", lane));

    public void RecordSourceToCount(string lane, TimeSpan latency) =>
        sourceToCount.Record(Math.Max(0, latency.TotalSeconds), new KeyValuePair<string, object?>("lane", lane));

    public void RecordAdmission(string mode, string result) =>
        admissions.Add(1, new KeyValuePair<string, object?>("mode", mode), new KeyValuePair<string, object?>("result", result));

    public void RecordCompaction(string operation, int sourceRows, int writtenRows)
    {
        compactionRows.Add(sourceRows, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("kind", "source"));
        compactionRows.Add(writtenRows, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("kind", "written"));
    }

    public void RecordRun(string result) =>
        refreshRuns.Add(1, new KeyValuePair<string, object?>("result", result));

    public void RecordMatchesCounted(int count) => matchesCounted.Add(count);
    public void RecordPressureRetryMatches(int count) => pressureRetryMatches.Add(count);

    public void RecordResult(long backlog, DateTime? backlogSampledAtUtc, bool completedOrMadeProgress)
    {
        if (completedOrMadeProgress)
            Interlocked.Exchange(ref lastSuccessUnixSeconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (backlogSampledAtUtc is not { } sampledAt) return;
        Interlocked.Exchange(ref backlogMatches, backlog);
        Interlocked.Exchange(ref backlogSampleUnixSeconds, new DateTimeOffset(sampledAt).ToUnixTimeSeconds());
    }

    public void Dispose() => meter.Dispose();
}
