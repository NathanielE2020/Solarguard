using System.Security.Claims;
using SolarGuard.Data;
using SolarGuard.Models;

namespace SolarGuard.Services;

public sealed class SecurityAuditWriter(SolarDbContext db)
{
    public async Task RecordAsync(
        HttpContext context,
        string action,
        string? target,
        string outcome,
        string? actorId = null,
        string? actorEmail = null,
        CancellationToken cancellationToken = default)
    {
        var principal = context.User;
        db.SecurityAuditEntries.Add(new SecurityAuditEntry
        {
            ActorId = Limit(actorId ?? principal.FindFirstValue(ClaimTypes.NameIdentifier), 450),
            ActorEmail = Limit(actorEmail ?? principal.FindFirstValue(ClaimTypes.Email) ?? principal.Identity?.Name, 256),
            Action = Limit(action, 80) ?? "Unknown",
            Target = Limit(target, 320),
            OccurredAtUtc = DateTime.UtcNow,
            Outcome = Limit(outcome, 40) ?? "Unknown",
            IpAddress = Limit(context.Connection.RemoteIpAddress?.ToString(), 45)
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string? Limit(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : value[..Math.Min(value.Length, maxLength)];
}
