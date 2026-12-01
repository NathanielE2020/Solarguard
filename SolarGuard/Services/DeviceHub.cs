using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using SolarGuard.Security;

namespace SolarGuard.Services;

[Authorize(Policy = AuthorizationPolicies.DeviceOperator)]
public sealed class DeviceHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, "devices");
        await base.OnConnectedAsync();
    }
}
