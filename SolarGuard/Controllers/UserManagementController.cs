using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using SolarGuard.Data;
using SolarGuard.Models;
using SolarGuard.Security;
using SolarGuard.Services;

namespace SolarGuard.Controllers;

[Authorize(Policy = AuthorizationPolicies.RootAdministratorOnly)]
[Route("Admin/Users")]
public sealed class UserManagementController(
    UserManager<ApplicationUser> userManager,
    SolarDbContext db,
    SecurityAuditWriter auditWriter) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index(int page = 1) => View(await BuildPageAsync(page: page));

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(AdminUsersViewModel model, CancellationToken cancellationToken)
    {
        var request = model.NewOperator ?? new CreateOperatorViewModel();
        var email = request.Email?.Trim() ?? string.Empty;
        if (!ModelState.IsValid)
        {
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountCreate", email, "RejectedValidation", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync(request));
        }

        var temporaryPassword = GenerateTemporaryPassword();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            DisplayName = request.DisplayName.Trim(),
            IsActive = true,
            MustChangePassword = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        var created = await userManager.CreateAsync(user, temporaryPassword);
        if (!created.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountCreate", email, "Failed", cancellationToken: cancellationToken);
            AddIdentityErrors(created);
            return View("Index", await BuildPageAsync(request));
        }

        var assigned = await userManager.AddToRoleAsync(user, AppRoles.Operator);
        if (!assigned.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountCreate", email, "Failed", cancellationToken: cancellationToken);
            AddIdentityErrors(assigned);
            return View("Index", await BuildPageAsync(request));
        }

        await auditWriter.RecordAsync(HttpContext, "OperatorAccountCreate", user.Id, "Succeeded", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        TempData["Status"] = "Operator account created. The temporary password is shown once; share it securely with the operator.";
        TempData["TemporaryEmail"] = email;
        TempData["TemporaryPassword"] = temporaryPassword;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("{id}/Edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(string id, EditOperatorViewModel request, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(id);
        if (user is null || !await IsOperatorAsync(user))
        {
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountUpdate", id, "Denied", cancellationToken: cancellationToken);
            return NotFound();
        }
        if (!ModelState.IsValid)
        {
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountUpdate", id, "RejectedValidation", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }

        var newEmail = request.Email?.Trim() ?? string.Empty;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var emailResult = await userManager.SetEmailAsync(user, newEmail);
        if (!emailResult.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(emailResult);
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountUpdate", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }
        var usernameResult = await userManager.SetUserNameAsync(user, newEmail);
        if (!usernameResult.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(usernameResult);
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountUpdate", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }
        user.DisplayName = request.DisplayName.Trim();
        var updateResult = await userManager.UpdateAsync(user);
        if (!updateResult.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(updateResult);
            await auditWriter.RecordAsync(HttpContext, "OperatorAccountUpdate", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }

        await auditWriter.RecordAsync(HttpContext, "OperatorAccountUpdate", id, "Succeeded", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        TempData["Status"] = "Operator account updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("{id}/ResetPassword")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(string id, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(id);
        if (user is null || !await IsOperatorAsync(user))
        {
            await auditWriter.RecordAsync(HttpContext, "OperatorPasswordReset", id, "Denied", cancellationToken: cancellationToken);
            return NotFound();
        }

        var temporaryPassword = GenerateTemporaryPassword();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var resetToken = await userManager.GeneratePasswordResetTokenAsync(user);
        var reset = await userManager.ResetPasswordAsync(user, resetToken, temporaryPassword);
        if (!reset.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(reset);
            await auditWriter.RecordAsync(HttpContext, "OperatorPasswordReset", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }
        user.MustChangePassword = true;
        var update = await userManager.UpdateAsync(user);
        if (!update.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(update);
            await auditWriter.RecordAsync(HttpContext, "OperatorPasswordReset", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }
        var stampUpdate = await userManager.UpdateSecurityStampAsync(user);
        if (!stampUpdate.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(stampUpdate);
            await auditWriter.RecordAsync(HttpContext, "OperatorPasswordReset", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }
        await auditWriter.RecordAsync(HttpContext, "OperatorPasswordReset", user.Id, "Succeeded", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        TempData["Status"] = "Operator password reset. The temporary password is shown once.";
        TempData["TemporaryEmail"] = user.Email;
        TempData["TemporaryPassword"] = temporaryPassword;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("{id}/Deactivate")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Deactivate(string id, CancellationToken cancellationToken) => SetActiveAsync(id, false, cancellationToken);

    [HttpPost("{id}/Activate")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Activate(string id, CancellationToken cancellationToken) => SetActiveAsync(id, true, cancellationToken);

    private async Task<IActionResult> SetActiveAsync(string id, bool isActive, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(id);
        if (user is null || !await IsOperatorAsync(user))
        {
            await auditWriter.RecordAsync(HttpContext, isActive ? "OperatorActivate" : "OperatorDeactivate", id, "Denied", cancellationToken: cancellationToken);
            return NotFound();
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        user.IsActive = isActive;
        var result = await userManager.UpdateAsync(user);
        if (!result.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(result);
            await auditWriter.RecordAsync(HttpContext, isActive ? "OperatorActivate" : "OperatorDeactivate", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }
        var stampResult = await userManager.UpdateSecurityStampAsync(user);
        if (!stampResult.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            AddIdentityErrors(stampResult);
            await auditWriter.RecordAsync(HttpContext, isActive ? "OperatorActivate" : "OperatorDeactivate", id, "Failed", cancellationToken: cancellationToken);
            return View("Index", await BuildPageAsync());
        }
        await auditWriter.RecordAsync(HttpContext, isActive ? "OperatorActivate" : "OperatorDeactivate", user.Id, "Succeeded", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        TempData["Status"] = isActive ? "Operator account activated." : "Operator account deactivated.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<bool> IsOperatorAsync(ApplicationUser user) =>
        !user.IsRootAdministrator && await userManager.IsInRoleAsync(user, AppRoles.Operator);

    private async Task<AdminUsersViewModel> BuildPageAsync(
        CreateOperatorViewModel? request = null,
        int page = 1)
    {
        const int pageSize = 10;

        var operators = await userManager.GetUsersInRoleAsync(AppRoles.Operator);
        var orderedOperators = operators
            .Where(user => !user.IsRootAdministrator)
            .OrderBy(user => user.Email ?? user.UserName)
            .ToList();

        var totalOperators = orderedOperators.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalOperators / (double)pageSize));
        var currentPage = Math.Clamp(page, 1, totalPages);

        var viewModel = new AdminUsersViewModel
        {
            NewOperator = request ?? new CreateOperatorViewModel(),
            OneTimeTemporaryEmail = TempData["TemporaryEmail"] as string,
            OneTimeTemporaryPassword = TempData["TemporaryPassword"] as string,
            CurrentPage = currentPage,
            PageSize = pageSize,
            TotalOperators = totalOperators,
            TotalPages = totalPages
        };

        viewModel.Operators.AddRange(
            orderedOperators
                .Skip((currentPage - 1) * pageSize)
                .Take(pageSize)
                .Select(user => new ManagedUserViewModel(
                    user.Id,
                    user.DisplayName,
                    user.Email ?? user.UserName ?? string.Empty,
                    user.IsActive,
                    user.MustChangePassword,
                    user.CreatedAtUtc,
                    user.LastLoginAtUtc)));

        ViewData["Status"] = TempData["Status"];
        return viewModel;
    }

    private static string GenerateTemporaryPassword() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "aA1!";

    private void AddIdentityErrors(IdentityResult result)
    {
        foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
    }
}
