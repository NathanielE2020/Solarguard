namespace SolarGuard.Security;

public static class AppRoles
{
    public const string RootAdministrator = "RootAdministrator";
    public const string Operator = "Operator";
    public const string LegacyAdministrator = "Administrator";
}

public static class AuthorizationPolicies
{
    public const string DeviceOperator = "DeviceOperator";
    public const string RootAdministratorOnly = "RootAdministratorOnly";
}
