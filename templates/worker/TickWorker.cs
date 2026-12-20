namespace __NS__;

/// <summary>A background worker with an owner (the host), cancellation, and a clean shutdown.</summary>
public sealed partial class TickWorker(ILogger<TickWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                LogTick(logger);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Stopped because the host is shutting down: not a failure.
        }
    }

    // Source-generated logging: no boxing and no message parsing at run time.
    [LoggerMessage(Level = LogLevel.Information, Message = "tick")]
    private static partial void LogTick(ILogger logger);
}
