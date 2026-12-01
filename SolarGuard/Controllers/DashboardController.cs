using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using SolarGuard.Security;

namespace SolarGuard.Controllers;

[Authorize(Policy = AuthorizationPolicies.DeviceOperator)]
public sealed class DashboardController : Controller
{
    public IActionResult Index() => View();
    public IActionResult Analytics() => View();
    public IActionResult Control() => View();
    public IActionResult Monitoring() => View();
    public IActionResult Events() => View();
    [Authorize(Policy = AuthorizationPolicies.RootAdministratorOnly)]
    public IActionResult Settings() => View();
    public IActionResult Error() => View();
}
