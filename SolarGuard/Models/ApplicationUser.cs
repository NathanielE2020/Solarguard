using Microsoft.AspNetCore.Identity;

namespace SolarGuard.Models;

public sealed class ApplicationUser : IdentityUser
{
    public string DisplayName { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public bool MustChangePassword { get; set; }
    public bool IsRootAdministrator { get; set; }
    public DateTime? CreatedAtUtc { get; set; }
    public DateTime? LastLoginAtUtc { get; set; }
}
