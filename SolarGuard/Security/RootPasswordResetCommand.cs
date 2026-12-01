using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SolarGuard.Data;
using SolarGuard.Models;

namespace SolarGuard.Security;

public static class RootPasswordResetCommand
{
    public static async Task<int> ExecuteAsync(IServiceProvider services, string email)
    {
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("Password reset requires an interactive terminal so the new password can be entered without echo.");
            return 2;
        }

        await using var scope = services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var db = scope.ServiceProvider.GetRequiredService<SolarDbContext>();

        var rootCount = await userManager.Users.CountAsync(user => user.IsRootAdministrator);
        if (rootCount != 1)
        {
            Console.Error.WriteLine("Password reset stopped: SolarGuard must have exactly one Root Administrator account.");
            return 1;
        }

        var root = await userManager.FindByEmailAsync(email.Trim());
        if (root is not { IsRootAdministrator: true } ||
            !await userManager.IsInRoleAsync(root, AppRoles.RootAdministrator))
        {
            Console.Error.WriteLine("No matching Root Administrator was found. No account was changed.");
            return 1;
        }

        Console.WriteLine("Enter the new Root Administrator password. Input is hidden.");
        var password = ReadHiddenPassword("New password: ");
        var confirmation = ReadHiddenPassword("Confirm password: ");
        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            Console.Error.WriteLine("The passwords did not match. No account was changed.");
            return 1;
        }

        var token = await userManager.GeneratePasswordResetTokenAsync(root);
        var result = await userManager.ResetPasswordAsync(root, token, password);
        if (!result.Succeeded)
        {
            Console.Error.WriteLine("Password reset failed:");
            foreach (var error in result.Errors)
                Console.Error.WriteLine($"- {error.Description}");
            return 1;
        }

        db.SecurityAuditEntries.Add(new SecurityAuditEntry
        {
            Action = "RootPasswordResetFromConsole",
            Target = root.Id,
            OccurredAtUtc = DateTime.UtcNow,
            Outcome = "Succeeded"
        });
        await db.SaveChangesAsync();
        Console.WriteLine("Root Administrator password reset successfully.");
        return 0;
    }

    private static string ReadHiddenPassword(string prompt)
    {
        Console.Write(prompt);
        var characters = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return new string(characters.ToArray());
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (characters.Count > 0) characters.RemoveAt(characters.Count - 1);
                continue;
            }

            if (!char.IsControl(key.KeyChar)) characters.Add(key.KeyChar);
        }
    }
}
