
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SolarGuard.Services;

/// <summary>
/// Starts the installed Mosquitto Windows service when appropriate and reports
/// broker TCP availability. MQTT authentication is verified by MqttHostedService.
/// Also tests ordinary outbound HTTPS connectivity for hosted-environment diagnosis.
/// </summary>
public sealed class MqttBrokerStartupService : BackgroundService
{
    private const string WindowsServiceName = "Mosquitto";
    private const string MosquittoDownloadUrl = "https://mosquitto.org/download/";

    private static readonly TimeSpan BrokerWaitTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ServiceWaitTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TcpAttemptTimeout = TimeSpan.FromSeconds(2);

    private static readonly HttpClient ConnectivityHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static readonly Regex ServiceStatePattern = new(
        @"STATE\s*:\s*\d+\s+([A-Z_]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly MqttSettings _settings;
    private readonly ILogger<MqttBrokerStartupService> _logger;

    private readonly TaskCompletionSource _startupCheckCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StartupCheckCompleted => _startupCheckCompleted.Task;

    public MqttBrokerStartupService(
        IOptions<MqttSettings> settings,
        ILogger<MqttBrokerStartupService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _logger.LogInformation(
                "MQTT startup check beginning for {Host}:{Port}",
                _settings.Host,
                _settings.Port);

            if (OperatingSystem.IsWindows() && IsLoopbackHost(_settings.Host))
            {
                await EnsureMosquittoServiceAsync(stoppingToken);
            }
            else if (!OperatingSystem.IsWindows())
            {
                _logger.LogInformation(
                    "Windows Mosquitto service management skipped because the application is not running on Windows");
            }
            else
            {
                _logger.LogInformation(
                    "Windows Mosquitto service management skipped because MQTT host {Host} is not local",
                    _settings.Host);
            }

            // Diagnostic: test ordinary outbound HTTPS independently of MQTT TCP.
            await TestHttpsConnectivityAsync(stoppingToken);

            // Preserve the existing MQTT broker availability check.
            await WaitForBrokerAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "MQTT startup checks were cancelled during application shutdown");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "MQTT startup checks failed unexpectedly; the web application will continue and the MQTT client will retry independently");
        }
        finally
        {
            _startupCheckCompleted.TrySetResult();
        }
    }

    private async Task TestHttpsConnectivityAsync(CancellationToken cancellationToken)
    {
        const string testUrl = "https://example.com/";

        try
        {
            _logger.LogInformation(
                "Testing outbound HTTPS connectivity to {Url}",
                testUrl);

            using var response = await ConnectivityHttpClient.GetAsync(
                testUrl,
                cancellationToken);

            _logger.LogInformation(
                "Outbound HTTPS test succeeded. HTTP status: {StatusCode}",
                (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Outbound HTTPS test failed. Check whether the hosting environment permits outbound HTTPS connectivity.");
        }
    }

    private async Task EnsureMosquittoServiceAsync(
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Checking whether the Mosquitto Windows service is installed");

        ServiceCommandResult query;

        try
        {
            query = await RunScAsync(
                "query",
                WindowsServiceName,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex,
                "Could not query the Mosquitto Windows service; SolarGuard will continue its MQTT reconnect attempts");

            return;
        }

        if (query.ExitCode != 0 &&
            query.Output.Contains("1060", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "Mosquitto Windows service '{ServiceName}' is not installed. Install Eclipse Mosquitto for Windows from {DownloadUrl}, then install and configure its Windows service. SolarGuard will continue startup and MQTT reconnect attempts.",
                WindowsServiceName,
                MosquittoDownloadUrl);

            return;
        }

        var state = GetServiceState(query.Output);

        if (query.ExitCode != 0 || state is null)
        {
            _logger.LogError(
                "Could not determine Mosquitto service state (exit code {ExitCode}); details: {ServiceOutput}",
                query.ExitCode,
                Summarize(query.Output));

            return;
        }

        _logger.LogInformation(
            "Mosquitto Windows service is installed and currently {ServiceState}",
            state);

        if (state.Equals("RUNNING", StringComparison.OrdinalIgnoreCase))
            return;

        if (state.Equals("STOPPED", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation(
                "Attempting to start stopped Mosquitto Windows service {ServiceName}",
                WindowsServiceName);

            try
            {
                var start = await RunScAsync(
                    "start",
                    WindowsServiceName,
                    cancellationToken);

                if (start.ExitCode == 0)
                {
                    _logger.LogInformation(
                        "Mosquitto service start request accepted; waiting for the service to run");
                }
                else if (
                    start.Output.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
                    start.Output.Contains("error 5", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogError(
                        "Windows denied the Mosquitto service start request. Open PowerShell as Administrator and run 'Start-Service Mosquitto', then rerun SolarGuard. Details: {ServiceOutput}",
                        Summarize(start.Output));
                }
                else
                {
                    _logger.LogWarning(
                        "Mosquitto service start request failed with exit code {ExitCode}; details: {ServiceOutput}",
                        start.ExitCode,
                        Summarize(start.Output));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(
                    ex,
                    "Could not request Mosquitto service startup; check Windows service permissions and configuration");

                return;
            }
        }
        else
        {
            _logger.LogInformation(
                "Mosquitto service is transitioning ({ServiceState}); waiting for it to become available",
                state);
        }

        var deadline = DateTime.UtcNow + ServiceWaitTimeout;

        while (!cancellationToken.IsCancellationRequested &&
               DateTime.UtcNow < deadline)
        {
            await Task.Delay(RetryInterval, cancellationToken);

            try
            {
                query = await RunScAsync(
                    "query",
                    WindowsServiceName,
                    cancellationToken);

                state = query.ExitCode == 0
                    ? GetServiceState(query.Output)
                    : null;

                if (state?.Equals("RUNNING", StringComparison.OrdinalIgnoreCase) == true)
                {
                    _logger.LogInformation(
                        "Mosquitto Windows service is running");

                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Error while checking Mosquitto service startup progress");
            }
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(
                "Mosquitto Windows service did not reach RUNNING within {TimeoutSeconds} seconds; the web application will still start and MQTT reconnects will continue",
                ServiceWaitTimeout.TotalSeconds);
        }
    }

    private async Task WaitForBrokerAsync(
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Waiting asynchronously for MQTT broker TCP availability at {Host}:{Port}",
            _settings.Host,
            _settings.Port);

        var deadline = DateTime.UtcNow + BrokerWaitTimeout;
        var attempts = 0;

        while (!cancellationToken.IsCancellationRequested &&
               DateTime.UtcNow < deadline)
        {
            attempts++;

            try
            {
                using var client = new TcpClient();

                using var attemptTimeout =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                attemptTimeout.CancelAfter(TcpAttemptTimeout);

                await client.ConnectAsync(
                    _settings.Host,
                    _settings.Port,
                    attemptTimeout.Token);

                _logger.LogInformation(
                    "MQTT broker TCP endpoint {Host}:{Port} is available after {AttemptCount} check(s)",
                    _settings.Host,
                    _settings.Port,
                    attempts);

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (
                ex is SocketException or OperationCanceledException)
            {
                if (attempts == 1 || attempts % 5 == 0)
                {
                    _logger.LogWarning(
                        "MQTT broker is not available at {Host}:{Port} yet (check {AttemptCount}): {Failure}",
                        _settings.Host,
                        _settings.Port,
                        attempts,
                        ex.Message);
                }

                await Task.Delay(RetryInterval, cancellationToken);
            }
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(
                "MQTT broker did not become available at {Host}:{Port} within {TimeoutSeconds} seconds. SolarGuard web and SignalR services will start; the MQTT client will continue its configured reconnect loop.",
                _settings.Host,
                _settings.Port,
                BrokerWaitTimeout.TotalSeconds);
        }
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var address) &&
         IPAddress.IsLoopback(address));

    private static string? GetServiceState(string output)
    {
        var match = ServiceStatePattern.Match(output);

        return match.Success
            ? match.Groups[1].Value
            : null;
    }

    private static string Summarize(string output) =>
        string.Join(
            " ",
            output.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries))
        .Trim();

    private static async Task<ServiceCommandResult> RunScAsync(
        string verb,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "sc.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add(verb);
        startInfo.ArgumentList.Add(serviceName);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(
                "Windows service control utility could not be started.");

        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }

            if (cancellationToken.IsCancellationRequested)
                throw;

            throw new TimeoutException(
                "Windows service control command exceeded its 8-second timeout.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return new ServiceCommandResult(
            process.ExitCode,
            string.Join(Environment.NewLine, stdout, stderr));
    }

    private sealed record ServiceCommandResult(
        int ExitCode,
        string Output);
}
