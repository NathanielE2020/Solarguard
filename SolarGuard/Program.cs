using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using SolarGuard.Data;
using SolarGuard.Security;
using SolarGuard.Services;
using SolarGuard.Models;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);

// In hosted Windows environments the default Event Log provider may be unavailable.
// Console logging keeps broker outages from becoming logger failures.
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Critical);

builder.Services.AddControllersWithViews(options =>
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()));
builder.Services.AddSignalR();

var solarGuardConnectionString = builder.Configuration.GetConnectionString("SolarGuard");
var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];

if (!builder.Environment.IsDevelopment())
{
    var appDataPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
    Directory.CreateDirectory(appDataPath);

    var databasePath = Path.Combine(appDataPath, "solarguard.db");
    solarGuardConnectionString = $"Data Source={databasePath}";

    if (string.IsNullOrWhiteSpace(dataProtectionKeysPath))
    {
        dataProtectionKeysPath = Path.Combine(appDataPath, "DataProtection-Keys");
    }
}

builder.Services.AddDbContext<SolarDbContext>(options =>
    options.UseSqlite(solarGuardConnectionString));

if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    var fullDataProtectionKeysPath = Path.GetFullPath(dataProtectionKeysPath);
    Directory.CreateDirectory(fullDataProtectionKeysPath);

    builder.Services.AddDataProtection()
        .SetApplicationName("SolarGuard")
        .PersistKeysToFileSystem(new DirectoryInfo(fullDataProtectionKeysPath));
}

builder.Services.Configure<MqttSettings>(builder.Configuration.GetSection("Mqtt"));
builder.Services.Configure<BatteryStateOfChargeOptions>(builder.Configuration.GetSection("BatteryStateOfCharge"));
builder.Services.AddSingleton<BatteryStateOfChargeEstimator>();
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = true;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<SolarDbContext>()
    .AddDefaultTokenProviders();
builder.Services.AddScoped<IUserClaimsPrincipalFactory<ApplicationUser>, SolarGuardClaimsPrincipalFactory>();
builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero);
builder.Services.AddScoped<SecurityAuditWriter>();
builder.Services.AddSingleton<IAccountEmailSender, SmtpAccountEmailSender>();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "SolarGuard.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.Events.OnValidatePrincipal = async context =>
    {
        await SecurityStampValidator.ValidatePrincipalAsync(context);
        if (context.Principal?.Identity?.IsAuthenticated != true) return;
        var users = context.HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.GetUserAsync(context.Principal);
        if (user is null || !user.IsActive)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
    };
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    options.AddPolicy(AuthorizationPolicies.DeviceOperator,
        policy => policy.RequireRole(AppRoles.RootAdministrator, AppRoles.Operator));
    options.AddPolicy(AuthorizationPolicies.RootAdministratorOnly,
        policy => policy.RequireRole(AppRoles.RootAdministrator).RequireClaim(SolarGuardClaims.RootAdministrator, "true"));
});
builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(15),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.OnRejected = async (context, _) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        var http = context.HttpContext;

        var logger = http.RequestServices
            .GetRequiredService<ILogger<Program>>();

        logger.LogWarning(
            "RATE LIMIT REJECTED: Path={Path}; RemoteIP={RemoteIP}; ForwardedFor={ForwardedFor}",
            http.Request.Path,
            http.Connection.RemoteIpAddress,
            http.Request.Headers["X-Forwarded-For"].ToString());
        try
        {
            var audit = context.HttpContext.RequestServices.GetRequiredService<SecurityAuditWriter>();
            await audit.RecordAsync(context.HttpContext, "LoginRateLimited", context.HttpContext.Request.Path, "Rejected");
        }
        catch (Exception exception)
        {
            context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>()
                .LogError(exception, "Could not persist a login throttling audit record");
        }
    };
});
builder.Services.AddSingleton<MqttBrokerStartupService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttBrokerStartupService>());
builder.Services.AddSingleton<MqttHostedService>();
builder.Services.AddSingleton<IMqttPublisher>(sp => sp.GetRequiredService<MqttHostedService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttHostedService>());

var configuredDeviceId = builder.Configuration["Mqtt:DeviceId"] ?? "device001";
if (!Regex.IsMatch(configuredDeviceId, "^[A-Za-z0-9_-]{1,64}$"))
    throw new InvalidOperationException("Mqtt:DeviceId must contain 1–64 letters, numbers, underscores, or hyphens.");

var app = builder.Build();

app.Logger.LogInformation("Initializing SolarGuard SQLite database");
try
{
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SolarDbContext>();
    await db.Database.MigrateAsync();
    app.Logger.LogInformation("SolarGuard database migrations completed");
}

if (args.Length > 0 && args[0] == "--reset-root-password")
{
    if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]))
    {
        Console.Error.WriteLine("Usage: dotnet run --project SolarGuard/SolarGuard.csproj -- --reset-root-password <root-email>");
        Environment.ExitCode = 2;
        return;
    }

    Environment.ExitCode = await RootPasswordResetCommand.ExecuteAsync(app.Services, args[1]);
    return;
}

await IdentityBootstrapper.InitializeAsync(
    app.Services,
    app.Configuration,
    app.Logger,
    allowInteractiveSetup: app.Environment.IsDevelopment());
}
catch (Exception ex)
{
    app.Logger.LogCritical(ex, "SolarGuard database initialization failed; the web server will not start");
    throw;
}

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Dashboard/Error");
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<AuditDeniedAdminAccessMiddleware>();
app.UseMiddleware<RequirePasswordChangeMiddleware>();
app.UseAuthorization();
app.UseAntiforgery();
app.MapControllers();
app.MapHub<DeviceHub>("/hubs/devices");
app.MapControllerRoute(name: "default", pattern: "{controller=Dashboard}/{action=Index}/{id?}");
app.Logger.LogInformation("SignalR device hub mapped at /hubs/devices; dashboard API and routes are configured");
app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation("SolarGuard web server has started"));

await app.RunAsync();

public partial class Program { }
