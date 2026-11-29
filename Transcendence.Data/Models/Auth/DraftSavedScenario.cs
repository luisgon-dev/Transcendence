namespace Transcendence.Data.Models.Auth;

public sealed class DraftSavedScenario
{
    public Guid Id { get; set; }
    public Guid UserAccountId { get; set; }
    public UserAccount UserAccount { get; set; } = null!;
    public string Name { get; set; } = "";
    public string DraftJson { get; set; } = "";
    public Guid Revision { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
