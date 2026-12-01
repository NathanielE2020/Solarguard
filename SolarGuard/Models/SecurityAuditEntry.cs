namespace SolarGuard.Models;

public sealed class SecurityAuditEntry
{
    public long Id { get; set; }
    public string? ActorId { get; set; }
    public string? ActorEmail { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? Target { get; set; }
    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
    public string Outcome { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
}
