using System.ServiceProcess;

namespace Dnss;

internal sealed class DnssService : ServiceBase
{
    private readonly string _configPath;
    private volatile bool _enteredService;
    private CancellationTokenSource? _stop;
    private Task? _runTask;

    public DnssService(string configPath)
    {
        _configPath = configPath;
        ServiceName = "dnss";
        AutoLog = false;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
        CanHandlePowerEvent = false;
        CanHandleSessionChangeEvent = false;
    }

    public bool EnteredService => _enteredService;

    protected override void OnStart(string[] args)
    {
        _enteredService = true;
        // Validate the whole config before reporting Running, so an invalid config makes
        // Start-Service fail instead of leaving a service that immediately exits.
        var config = Config.Load(_configPath);
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _runTask = Task.Run(() => RunServerAsync(config, token));
    }

    protected override void OnStop()
    {
        _stop?.Cancel();
        try
        {
            _runTask?.Wait(TimeSpan.FromSeconds(10));
        }
        catch
        {
            // Stopping.
        }
    }

    protected override void OnShutdown()
    {
        OnStop();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop?.Cancel();
            _stop?.Dispose();
            _stop = null;
        }

        base.Dispose(disposing);
    }

    private async Task RunServerAsync(Config config, CancellationToken token)
    {
        try
        {
            await new DnsServer(config).RunAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Normal stop.
        }
        catch (Exception ex)
        {
            Logger.Fallback("service stopped with error: " + ex.Message);
            ExitCode = 1;
            // Do not call Stop() inline: OnStop waits for this task to finish.
            _ = Task.Run(() =>
            {
                try
                {
                    Stop();
                }
                catch
                {
                    // SCM may already be stopping us.
                }
            });
        }
    }
}

internal static class WindowsServiceHost
{
    public static int Run(string configPath)
    {
        var service = new DnssService(configPath);
        try
        {
            ServiceBase.Run(service);
        }
        catch (Exception ex)
        {
            var prefix = ex is ConfigException ? "config error: " : "service error: ";
            Logger.Fallback(prefix + ex.Message);
            return 1;
        }

        return service.EnteredService ? service.ExitCode : 1;
    }
}
