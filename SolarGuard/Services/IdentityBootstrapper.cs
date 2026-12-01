using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SolarGuard.Data;
using SolarGuard.Models;
using SolarGuard.Security;

namespace SolarGuard.Services;

public static class IdentityBootstrapper
{
    public static async Task InitializeAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        bool allowInteractiveSetup = false)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SolarDbContext>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        await EnsureRoleAsync(roleManager, AppRoles.RootAdministrator);
        await EnsureRoleAsync(roleManager, AppRoles.Operator);

        var rootUsers = await userManager.Users.Where(user => user.IsRootAdministrator).ToListAsync();
        if (rootUsers.Count > 1)
            throw new InvalidOperationException("SolarGuard found more than one Root Administrator. Startup is blocked to protect the single-root policy.");

        var rootRoleUsers = await userManager.GetUsersInRoleAsync(AppRoles.RootAdministrator);
        if (rootRoleUsers.Any(user => !user.IsRootAdministrator))
            throw new InvalidOperationException("A Root Administrator role is assigned to an unmarked account. Review the Identity database before starting SolarGuard.");

        ApplicationUser root;
        if (rootUsers.Count == 1)
        {
            root = rootUsers[0];
        }
        else
        {
            var email = configuration["SolarGuard:BootstrapAdmin:Email"]?.Trim();
            var password = configuration["SolarGuard:BootstrapAdmin:Password"];
            if (string.IsNullOrWhiteSpace(email) && string.IsNullOrEmpty(password) && allowInteractiveSetup)
            {
                logger.LogWarning("No Root Administrator exists. First-run setup is enabled for loopback requests; the initial account must be created from the SolarGuard host.");
                return;
            }
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                throw new InvalidOperationException("No Root Administrator exists. For first-time setup, set both SolarGuard__BootstrapAdmin__Email and SolarGuard__BootstrapAdmin__Password, then restart SolarGuard. No account was created.");

            await using var transaction = await db.Database.BeginTransactionAsync();
            var existingAccount = await userManager.FindByEmailAsync(email);
            root = existingAccount ?? new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                DisplayName = email.Split('@')[0],
                CreatedAtUtc = DateTime.UtcNow
            };

            if (existingAccount is null)
            {
                EnsureSucceeded(await userManager.CreateAsync(root, password), "Could not create the configured Root Administrator");
            }
            else
            {
                // First-time adoption is an explicit deployment action. Once marked root,
                // startup never resets this password again.
                var resetToken = await userManager.GeneratePasswordResetTokenAsync(root);
                EnsureSucceeded(await userManager.ResetPasswordAsync(root, resetToken, password), "Could not set the initial Root Administrator password");
                root.EmailConfirmed = true;
            }

            root.IsRootAdministrator = true;
            root.IsActive = true;
            root.MustChangePassword = false;
            root.LockoutEnabled = false;
            root.LockoutEnd = null;
            EnsureSucceeded(await userManager.UpdateAsync(root), "Could not protect the Root Administrator account");
            EnsureSucceeded(await userManager.AddToRoleAsync(root, AppRoles.RootAdministrator), "Could not assign the Root Administrator role");
            db.SecurityAuditEntries.Add(new SecurityAuditEntry
            {
                Action = "RootAdministratorProvisioned",
                Target = root.Id,
                OccurredAtUtc = DateTime.UtcNow,
                Outcome = "Succeeded"
            });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            logger.LogInformation("Provisioned the initial Root Administrator account {RootAdministratorId}", root.Id);
        }

        if (!await userManager.IsInRoleAsync(root, AppRoles.RootAdministrator))
            EnsureSucceeded(await userManager.AddToRoleAsync(root, AppRoles.RootAdministrator), "Could not restore the Root Administrator role membership");

        if (!root.IsActive || root.MustChangePassword || root.LockoutEnabled || root.LockoutEnd is not null)
        {
            root.IsActive = true;
            root.MustChangePassword = false;
            root.LockoutEnabled = false;
            root.LockoutEnd = null;
            EnsureSucceeded(await userManager.UpdateAsync(root), "Could not restore protected Root Administrator account settings");
            db.SecurityAuditEntries.Add(new SecurityAuditEntry
            {
                Action = "RootAdministratorSecurityRepair",
                Target = root.Id,
                OccurredAtUtc = DateTime.UtcNow,
                Outcome = "Succeeded"
            });
            await db.SaveChangesAsync();
            logger.LogWarning("Restored protected status and lockout settings for Root Administrator {RootAdministratorId}", root.Id);
        }

        // Preserve legacy accounts, but remove the former privileged role.
        await using var legacyMigration = await db.Database.BeginTransactionAsync();
        var legacyAdministrators = await userManager.GetUsersInRoleAsync(AppRoles.LegacyAdministrator);
        foreach (var legacyUser in legacyAdministrators)
        {
            EnsureSucceeded(await userManager.RemoveFromRoleAsync(legacyUser, AppRoles.LegacyAdministrator), "Could not remove a legacy Administrator role");
            if (legacyUser.Id != root.Id && !await userManager.IsInRoleAsync(legacyUser, AppRoles.Operator))
                EnsureSucceeded(await userManager.AddToRoleAsync(legacyUser, AppRoles.Operator), "Could not preserve a legacy account as an Operator");
            db.SecurityAuditEntries.Add(new SecurityAuditEntry
            {
                ActorId = root.Id,
                ActorEmail = root.Email,
                Action = "LegacyAdministratorConverted",
                Target = legacyUser.Id,
                OccurredAtUtc = DateTime.UtcNow,
                Outcome = legacyUser.Id == root.Id ? "RootPreserved" : "Operator",
                IpAddress = null
            });
        }

        var legacyRole = await roleManager.FindByNameAsync(AppRoles.LegacyAdministrator);
        if (legacyRole is not null && (await userManager.GetUsersInRoleAsync(AppRoles.LegacyAdministrator)).Count == 0)
            EnsureSucceeded(await roleManager.DeleteAsync(legacyRole), "Could not retire the legacy Administrator role");
        if (legacyAdministrators.Count > 0) await db.SaveChangesAsync();
        await legacyMigration.CommitAsync();
    }

    private static async Task EnsureRoleAsync(RoleManager<IdentityRole> roleManager, string roleName)
    {
        if (await roleManager.RoleExistsAsync(roleName)) return;
        EnsureSucceeded(await roleManager.CreateAsync(new IdentityRole(roleName)), $"Could not create the {roleName} role");
    }

    private static void EnsureSucceeded(IdentityResult result, string message)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"{message}: {string.Join("; ", result.Errors.Select(error => error.Description))}");
    }
}
