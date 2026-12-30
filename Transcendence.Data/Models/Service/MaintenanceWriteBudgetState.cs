using System.ComponentModel.DataAnnotations;

namespace Transcendence.Data.Models.Service;

public sealed class MaintenanceWriteBudgetState
{
    public int Id { get; set; }
    [ConcurrencyCheck]
    public Guid Revision { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public double SharedBytes { get; set; }
    public double ArchiveBytes { get; set; }
    public double ReliefBytes { get; set; }
    public double ArchiveBytesPerRow { get; set; } = 128;
    public double JournalBytesPerRow { get; set; } = 640;
    public string? PendingWorkload { get; set; }
    public bool PendingReserveOnly { get; set; }
    public long PendingEstimate { get; set; }
    public long PendingWalPosition { get; set; }
}
