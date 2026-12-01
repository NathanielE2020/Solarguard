using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SolarGuard.Models;

namespace SolarGuard.Services;

public static class SolarGuardClaims
{
    public const string RootAdministrator = "solarguard:root-administrator";
    public const string MustChangePassword = "solarguard:must-change-password";
}

public sealed class SolarGuardClaimsPrincipalFactory(
    UserManager<ApplicationUser> userManager,
    RoleManager<IdentityRole> roleManager,
    IOptions<IdentityOptions> optionsAccessor)
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole>(userManager, roleManager, optionsAccessor)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        if (user.IsRootAdministrator)
            identity.AddClaim(new Claim(SolarGuardClaims.RootAdministrator, "true"));
        if (user.MustChangePassword)
            identity.AddClaim(new Claim(SolarGuardClaims.MustChangePassword, "true"));
        return identity;
    }
}
