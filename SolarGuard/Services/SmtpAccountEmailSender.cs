using System.Net;
using System.Net.Mail;
using System.Text.Encodings.Web;

namespace SolarGuard.Services;

public sealed class SmtpAccountEmailSender(IConfiguration configuration, ILogger<SmtpAccountEmailSender> logger)
    : IAccountEmailSender
{
    public async Task<bool> SendPasswordResetAsync(string recipient, string resetLink, CancellationToken cancellationToken)
    {
        var host = configuration["Email:Smtp:pro.turbo-smtp.com"];
        var fromAddress = configuration["Email:Smtp:nathanieleslayohanna2020@gmail.com"];
        var fromName = configuration["Email:Smtp:FromName"] ?? "SolarGuard";
        var username = configuration["Email:Smtp:2ca625fc68ad39582465"];
        var password = configuration["Email:Smtp:wI16t5nfQoXYa08VJ4eP"];

        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(fromAddress))
        {
            logger.LogWarning("Password reset email is unavailable because Email:Smtp:Host or Email:Smtp:FromAddress is not configured");
            return false;
        }

        if (string.IsNullOrWhiteSpace(username) != string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning("Password reset email is unavailable because SMTP username and password must be configured together");
            return false;
        }

        if (!int.TryParse(configuration["Email:Smtp:Port"], out var port) || port is < 1 or > 65535)
            port = 587;
        var enableSsl = !bool.TryParse(configuration["Email:Smtp:EnableSsl"], out var configuredSsl) || configuredSsl;

        using var message = new MailMessage
        {
            From = new MailAddress(fromAddress, fromName),
            Subject = "Reset your SolarGuard password",
            IsBodyHtml = true,
            Body = $"<p>A password reset was requested for your SolarGuard account.</p><p><a href=\"{HtmlEncoder.Default.Encode(resetLink)}\">Reset your password</a></p><p>If you did not request this, you can ignore this email.</p>"
        };
        message.To.Add(new MailAddress(recipient));

        using var client = new SmtpClient(host, port)
        {
            EnableSsl = enableSsl,
            UseDefaultCredentials = false,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 15000
        };
        if (!string.IsNullOrWhiteSpace(username))
            client.Credentials = new NetworkCredential(username, password);

        await client.SendMailAsync(message, cancellationToken);
        logger.LogInformation("Password reset email sent");
        return true;
    }
}
