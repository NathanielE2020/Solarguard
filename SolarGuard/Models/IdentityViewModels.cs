using System.ComponentModel.DataAnnotations;

namespace SolarGuard.Models;

public sealed class LoginViewModel
{
    [Required, EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required, DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;

    public bool RememberMe { get; set; }
    public string? ReturnUrl { get; set; }
}

public sealed class FirstRunSetupViewModel
{
    [Required, StringLength(120, MinimumLength = 1)]
    public string DisplayName { get; set; } = string.Empty;

    [Required, EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required, MinLength(12), DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;

    [Required, DataType(DataType.Password), Compare(nameof(Password))]
    public string ConfirmPassword { get; set; } = string.Empty;
}

public sealed class ChangePasswordViewModel
{
    [Required, DataType(DataType.Password)]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required, MinLength(12), DataType(DataType.Password)]
    public string NewPassword { get; set; } = string.Empty;

    [Required, DataType(DataType.Password), Compare(nameof(NewPassword))]
    public string ConfirmPassword { get; set; } = string.Empty;
}

public sealed class AdminUsersViewModel
{
    public CreateOperatorViewModel NewOperator { get; set; } = new();
    public List<ManagedUserViewModel> Operators { get; set; } = [];
    public string? OneTimeTemporaryEmail { get; set; }
    public string? OneTimeTemporaryPassword { get; set; }
}

public sealed class CreateOperatorViewModel
{
    [Required, StringLength(120, MinimumLength = 1)]
    public string DisplayName { get; set; } = string.Empty;

    [Required, EmailAddress]
    public string Email { get; set; } = string.Empty;
}

public sealed class EditOperatorViewModel
{
    [Required, StringLength(120, MinimumLength = 1)]
    public string DisplayName { get; set; } = string.Empty;

    [Required, EmailAddress]
    public string Email { get; set; } = string.Empty;
}

public sealed record ManagedUserViewModel(
    string Id,
    string DisplayName,
    string Email,
    bool IsActive,
    bool MustChangePassword,
    DateTime? CreatedAtUtc,
    DateTime? LastLoginAtUtc);

public sealed class SecurityAuditViewModel
{
    public List<SecurityAuditEntry> Entries { get; set; } = [];
    public List<DeviceCommand> Commands { get; set; } = [];
}
