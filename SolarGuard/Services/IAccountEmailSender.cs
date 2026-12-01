namespace SolarGuard.Services;

public interface IAccountEmailSender
{
    Task<bool> SendPasswordResetAsync(string recipient, string resetLink, CancellationToken cancellationToken);
}
