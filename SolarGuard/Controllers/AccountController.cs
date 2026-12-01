using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SolarGuard.Data;
using SolarGuard.Models;
using SolarGuard.Security;
using SolarGuard.Services;

namespace SolarGuard.Controllers;

[Route("Account")]
public sealed class AccountController(
    SignInManager<ApplicationUser> signInManager,
    UserManager<ApplicationUser> userManager,
    SecurityAuditWriter auditWriter,
    SolarDbContext db,
    IConfiguration configuration,
    IAccountEmailSender accountEmailSender,
    ILogger<AccountController> logger) : Controller
{
    [AllowAnonymous]
    [HttpGet("Login")]
    public async Task<IActionResult> Login(string? returnUrl = null)
    {
        if (!await HasRootAdministratorAsync())
        {
            if (IsLoopbackRequest()) return RedirectToAction(nameof(Setup));
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                "First-run account setup must be completed from the SolarGuard host computer.");
        }

        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [AllowAnonymous]
    [HttpGet("Setup")]
    public async Task<IActionResult> Setup()
    {
        if (!IsLoopbackRequest()) return NotFound();
        if (await HasRootAdministratorAsync()) return RedirectToAction(nameof(Login));
        return View(new FirstRunSetupViewModel());
    }

    [AllowAnonymous]
    [HttpPost("Setup")]
    [EnableRateLimiting("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Setup(FirstRunSetupViewModel model, CancellationToken cancellationToken)
    {
        if (!IsLoopbackRequest()) return NotFound();
        if (await HasRootAdministratorAsync()) return RedirectToAction(nameof(Login));

        if (!ModelState.IsValid)
        {
            await auditWriter.RecordAsync(HttpContext, "RootAdministratorSetup", model.Email, "RejectedValidation",
                cancellationToken: cancellationToken);
            ClearSetupSecrets(model);
            return View(model);
        }

        var email = model.Email.Trim();
        var root = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            DisplayName = model.DisplayName.Trim(),
            IsActive = true,
            MustChangePassword = false,
            LockoutEnabled = false,
            CreatedAtUtc = DateTime.UtcNow
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var created = await userManager.CreateAsync(root, model.Password);
            if (!created.Succeeded)
            {
                await transaction.RollbackAsync(cancellationToken);
                await transaction.DisposeAsync();
                db.ChangeTracker.Clear();
                AddIdentityErrors(created);
                await auditWriter.RecordAsync(HttpContext, "RootAdministratorSetup", email, "Failed",
                    cancellationToken: cancellationToken);
                ClearSetupSecrets(model);
                return View(model);
            }

            // Identity enables lockout for new users by default. Mark the root only
            // after explicitly disabling that setting so the database guard is honored.
            root.IsRootAdministrator = true;
            root.LockoutEnabled = false;
            root.LockoutEnd = null;
            var rootProtected = await userManager.UpdateAsync(root);
            if (!rootProtected.Succeeded)
            {
                await transaction.RollbackAsync(cancellationToken);
                await transaction.DisposeAsync();
                db.ChangeTracker.Clear();
                AddIdentityErrors(rootProtected);
                await auditWriter.RecordAsync(HttpContext, "RootAdministratorSetup", email, "Failed",
                    cancellationToken: cancellationToken);
                ClearSetupSecrets(model);
                return View(model);
            }

            var roleAssigned = await userManager.AddToRoleAsync(root, AppRoles.RootAdministrator);
            if (!roleAssigned.Succeeded)
            {
                await transaction.RollbackAsync(cancellationToken);
                await transaction.DisposeAsync();
                db.ChangeTracker.Clear();
                AddIdentityErrors(roleAssigned);
                await auditWriter.RecordAsync(HttpContext, "RootAdministratorSetup", email, "Failed",
                    cancellationToken: cancellationToken);
                ClearSetupSecrets(model);
                return View(model);
            }

            await auditWriter.RecordAsync(HttpContext, "RootAdministratorProvisioned", root.Id, "Succeeded",
                cancellationToken: cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            if (await HasRootAdministratorAsync())
            {
                await auditWriter.RecordAsync(HttpContext, "RootAdministratorSetup", email, "AlreadyConfigured",
                    cancellationToken: cancellationToken);
                return RedirectToAction(nameof(Login));
            }

            await auditWriter.RecordAsync(HttpContext, "RootAdministratorSetup", email, "Failed",
                cancellationToken: cancellationToken);
            ModelState.AddModelError(string.Empty, "Initial setup could not be completed. Check the email and try again.");
            ClearSetupSecrets(model);
            return View(model);
        }

        // Complete the normal identity upgrade now that the first root exists.
        await IdentityBootstrapper.InitializeAsync(HttpContext.RequestServices, configuration, logger);
        TempData["Status"] = "Root Administrator created. Sign in with the account you just set up.";
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    [HttpPost("Login")]
    [EnableRateLimiting("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken cancellationToken)
    {
        if (!await HasRootAdministratorAsync())
        {
            if (IsLoopbackRequest()) return RedirectToAction(nameof(Setup));
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                "First-run account setup must be completed from the SolarGuard host computer.");
        }

        var attemptedEmail = model.Email?.Trim() ?? string.Empty;
        if (!ModelState.IsValid)
        {
            await auditWriter.RecordAsync(HttpContext, "LoginAttempt", attemptedEmail, "RejectedValidation",
                actorEmail: attemptedEmail, cancellationToken: cancellationToken);
            ModelState.AddModelError(string.Empty, "Unable to sign in. Check your details and try again.");
            return View(model);
        }

        var user = await userManager.FindByEmailAsync(attemptedEmail);
        if (user is null || !user.IsActive)
        {
            await auditWriter.RecordAsync(HttpContext, "LoginAttempt", attemptedEmail, "Failed",
                actorEmail: attemptedEmail, cancellationToken: cancellationToken);
            ModelState.AddModelError(string.Empty, "Unable to sign in. Check your details and try again.");
            return View(model);
        }

        var result = await signInManager.CheckPasswordSignInAsync(user, model.Password, lockoutOnFailure: !user.IsRootAdministrator);
        if (result.Succeeded)
        {
            user.LastLoginAtUtc = DateTime.UtcNow;
            var update = await userManager.UpdateAsync(user);
            if (!update.Succeeded)
            {
                await auditWriter.RecordAsync(HttpContext, "LoginAttempt", user.Id, "Failed",
                    actorId: user.Id, actorEmail: user.Email, cancellationToken: cancellationToken);
                ModelState.AddModelError(string.Empty, "Unable to sign in. Check your details and try again.");
                return View(model);
            }
            await signInManager.SignInAsync(user, model.RememberMe);
            await auditWriter.RecordAsync(HttpContext, user.IsRootAdministrator ? "RootAdministratorLogin" : "LoginAttempt",
                user.Id, "Succeeded", actorId: user.Id, actorEmail: user.Email, cancellationToken: cancellationToken);
            return Url.IsLocalUrl(model.ReturnUrl) ? LocalRedirect(model.ReturnUrl!) : RedirectToAction("Index", "Dashboard");
        }

        await auditWriter.RecordAsync(HttpContext, user.IsRootAdministrator ? "RootAdministratorLogin" : "LoginAttempt",
            user.Id, result.IsLockedOut ? "LockedOut" : "Failed", actorId: user.Id, actorEmail: user.Email,
            cancellationToken: cancellationToken);
        ModelState.AddModelError(string.Empty, "Unable to sign in. Check your details and try again.");
        return View(model);
    }

    [AllowAnonymous]
    [HttpGet("ForgotPassword")]
    public IActionResult ForgotPassword() => View(new ForgotPasswordViewModel());

    [AllowAnonymous]
    [HttpPost("ForgotPassword")]
    [EnableRateLimiting("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return View(model);

        var email = model.Email.Trim();
        var user = await userManager.FindByEmailAsync(email);
        var outcome = "Accepted";
        if (user is { IsActive: true, EmailConfirmed: true })
        {
            var publicBaseUrl = configuration["Email:PublicBaseUrl"];
            var path = Url.Action(nameof(ResetPassword), "Account");
            if (Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var baseUri) &&
                baseUri.Scheme is "http" or "https" && !string.IsNullOrWhiteSpace(path))
            {
                var token = await userManager.GeneratePasswordResetTokenAsync(user);
                var encodedToken = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
                var resetPath = Url.Action(nameof(ResetPassword), "Account", new { userId = user.Id, token = encodedToken });
                var resetLink = resetPath is null ? null : new Uri(baseUri, resetPath).AbsoluteUri;
                if (resetLink is not null)
                {
                    try
                    {
                        var sent = await accountEmailSender.SendPasswordResetAsync(email, resetLink, cancellationToken);
                        outcome = sent ? "EmailSent" : "DeliveryUnavailable";
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        outcome = "DeliveryFailed";
                        logger.LogError(exception, "Password reset email delivery failed; account details and reset token are omitted");
                    }
                }
            }
            else
            {
                outcome = "DeliveryUnavailable";
                logger.LogWarning("Password reset requested but Email:PublicBaseUrl is missing or invalid");
            }
        }

        await auditWriter.RecordAsync(HttpContext, "PasswordResetRequested", email, outcome,
            cancellationToken: cancellationToken);
        return RedirectToAction(nameof(ForgotPasswordConfirmation));
    }

    [AllowAnonymous]
    [HttpGet("ForgotPasswordConfirmation")]
    public IActionResult ForgotPasswordConfirmation() => View();

    [AllowAnonymous]
    [HttpGet("ResetPassword")]
    public IActionResult ResetPassword(string? userId, string? token)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(token))
            return View(new ResetPasswordViewModel { InvalidLink = true });
        return View(new ResetPasswordViewModel { UserId = userId, Token = token });
    }

    [AllowAnonymous]
    [HttpPost("ResetPassword")]
    [EnableRateLimiting("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model, CancellationToken cancellationToken)
    {
        if (model.InvalidLink || !ModelState.IsValid)
        {
            ClearResetSecrets(model);
            return View(model);
        }

        var user = await userManager.FindByIdAsync(model.UserId);
        if (user is not { IsActive: true } || !user.EmailConfirmed)
        {
            model.InvalidLink = true;
            ClearResetSecrets(model);
            await auditWriter.RecordAsync(HttpContext, "PasswordReset", model.UserId, "InvalidLink",
                cancellationToken: cancellationToken);
            return View(model);
        }

        string resetToken;
        try
        {
            resetToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(model.Token));
        }
        catch (FormatException)
        {
            model.InvalidLink = true;
            ClearResetSecrets(model);
            await auditWriter.RecordAsync(HttpContext, "PasswordReset", user.Id, "InvalidLink",
                cancellationToken: cancellationToken);
            return View(model);
        }

        var result = await userManager.ResetPasswordAsync(user, resetToken, model.Password);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
            ClearResetSecrets(model);
            await auditWriter.RecordAsync(HttpContext, "PasswordReset", user.Id, "Rejected",
                cancellationToken: cancellationToken);
            return View(model);
        }

        await auditWriter.RecordAsync(HttpContext, "PasswordReset", user.Id, "Succeeded",
            cancellationToken: cancellationToken);
        TempData["Status"] = "Your password has been reset. Sign in with your new password.";
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    [HttpGet("ForgotEmail")]
    public IActionResult ForgotEmail() => View();

    [Authorize]
    [HttpGet("ChangePassword")]
    public IActionResult ChangePassword() => View(new ChangePasswordViewModel());

    [Authorize]
    [HttpPost("ChangePassword")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return View(model);
        var user = await userManager.GetUserAsync(User);
        if (user is null || !user.IsActive) return Challenge();

        var result = await userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
        if (!result.Succeeded)
        {
            await auditWriter.RecordAsync(HttpContext, "PasswordChange", user.Id, "Failed",
                actorId: user.Id, actorEmail: user.Email, cancellationToken: cancellationToken);
            ModelState.AddModelError(string.Empty, "Unable to change the password. Check the current password and requirements.");
            return View(model);
        }

        user.MustChangePassword = false;
        var update = await userManager.UpdateAsync(user);
        if (!update.Succeeded)
        {
            ModelState.AddModelError(string.Empty, "Unable to complete the password change. Please contact the Root Administrator.");
            return View(model);
        }
        await userManager.UpdateSecurityStampAsync(user);
        await signInManager.RefreshSignInAsync(user);
        await auditWriter.RecordAsync(HttpContext, "PasswordChange", user.Id, "Succeeded",
            actorId: user.Id, actorEmail: user.Email, cancellationToken: cancellationToken);
        TempData["Status"] = "Password changed successfully.";
        return RedirectToAction("Index", "Dashboard");
    }

    [Authorize]
    [HttpPost("Logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        var actorId = userManager.GetUserId(User);
        var actorEmail = User.Identity?.Name;
        await signInManager.SignOutAsync();
        await auditWriter.RecordAsync(HttpContext, "Logout", actorId, "Succeeded", actorId, actorEmail);
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    [HttpGet("AccessDenied")]
    public IActionResult AccessDenied() => View();

    private Task<bool> HasRootAdministratorAsync() =>
        userManager.Users.AnyAsync(user => user.IsRootAdministrator);

    private bool IsLoopbackRequest()
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress;
        return remoteIp is not null && IPAddress.IsLoopback(remoteIp);
    }

    private void AddIdentityErrors(IdentityResult result)
    {
        foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
    }

    private void ClearSetupSecrets(FirstRunSetupViewModel model)
    {
        model.Password = string.Empty;
        model.ConfirmPassword = string.Empty;
        ModelState.Remove(nameof(model.Password));
        ModelState.Remove(nameof(model.ConfirmPassword));
    }

    private void ClearResetSecrets(ResetPasswordViewModel model)
    {
        model.Password = string.Empty;
        model.ConfirmPassword = string.Empty;
        ModelState.Remove(nameof(model.Password));
        ModelState.Remove(nameof(model.ConfirmPassword));
    }
}
