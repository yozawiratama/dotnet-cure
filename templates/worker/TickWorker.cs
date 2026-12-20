namespace __NS__;

/// <summary>Pekerja latar dengan pemilik (host), pembatalan, dan penghentian rapi.</summary>
public sealed class TickWorker(ILogger<TickWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                logger.LogInformation("tick");
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Berhenti karena host dimatikan: bukan kegagalan.
        }
    }
}
