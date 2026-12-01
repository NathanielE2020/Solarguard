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
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var model = new SecurityAuditViewModel
        {
            Entries = await db.SecurityAuditEntries.AsNoTracking()
                .OrderByDescending(entry => entry.OccurredAtUtc)
                .Take(500)
                .ToListAsync(cancellationToken),
            Commands = await db.DeviceCommands.AsNoTracking()
                .Include(command => command.Device)
                .OrderByDescending(command => command.CreatedAt)
                .Take(250)
                .ToListAsync(cancellationToken)
        };
        ViewData["Title"] = "Security audit";
        return View(model);
    }
}
