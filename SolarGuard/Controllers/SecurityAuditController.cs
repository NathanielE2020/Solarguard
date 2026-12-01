using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SolarGuard.Data;
using SolarGuard.Models;
using SolarGuard.Security;

namespace SolarGuard.Controllers;

[Authorize(Policy = AuthorizationPolicies.RootAdministratorOnly)]
[Route("Admin/Audit")]
public sealed class SecurityAuditController(SolarDbContext db) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index(
        int auditPage = 1,
        int commandPage = 1,
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 10;

        var auditQuery = db.SecurityAuditEntries
            .AsNoTracking();

        var commandQuery = db.DeviceCommands
            .AsNoTracking()
            .Include(command => command.Device);

        var totalAuditEntries = await auditQuery.CountAsync(cancellationToken);
        var totalCommands = await commandQuery.CountAsync(cancellationToken);

        var auditTotalPages = Math.Max(
            1,
            (int)Math.Ceiling(totalAuditEntries / (double)pageSize));

        var commandTotalPages = Math.Max(
            1,
            (int)Math.Ceiling(totalCommands / (double)pageSize));

        var currentAuditPage = Math.Clamp(auditPage, 1, auditTotalPages);
        var currentCommandPage = Math.Clamp(commandPage, 1, commandTotalPages);

        var model = new SecurityAuditViewModel
        {
            AuditCurrentPage = currentAuditPage,
            AuditPageSize = pageSize,
            TotalAuditEntries = totalAuditEntries,
            AuditTotalPages = auditTotalPages,

            CommandCurrentPage = currentCommandPage,
            CommandPageSize = pageSize,
            TotalCommands = totalCommands,
            CommandTotalPages = commandTotalPages,

            Entries = await auditQuery
                .OrderByDescending(entry => entry.OccurredAtUtc)
                .Skip((currentAuditPage - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken),

            Commands = await commandQuery
                .OrderByDescending(command => command.CreatedAt)
                .Skip((currentCommandPage - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken)
        };

        ViewData["Title"] = "Security audit";
        return View(model);
    }
}