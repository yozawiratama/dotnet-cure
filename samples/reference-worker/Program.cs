using System.Threading.Channels;
using Cure.Async;
using Cure.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.AddCureDefaults();
builder.Services.AddHostedService<PipelineWorker>();

using var host = builder.Build();
return await host.RunOrSmokeAsync(args);

/// <summary>
/// Produsen dan konsumen dalam satu scope, dihubungkan kanal berbatas:
/// produsen tertahan saat konsumen tertinggal (backpressure), dan keduanya
/// berhenti bersama saat host dimatikan.
/// </summary>
internal sealed class PipelineWorker(ILogger<PipelineWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var channel = CureChannel.CreateBounded<int>(capacity: 64, singleReader: true, singleWriter: true);
        try
        {
            await TaskScope.Run(async scope =>
            {
                _ = scope.Spawn(token => ProduceAsync(channel.Writer, token));
                _ = scope.Spawn(token => ConsumeAsync(channel.Reader, token));
                await scope.JoinAsync();
            }, cancellationToken: stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Berhenti karena host dimatikan: bukan kegagalan.
        }
    }

    private static async Task ProduceAsync(ChannelWriter<int> writer, CancellationToken token)
    {
        try
        {
            for (int i = 0; ; i++)
            {
                await writer.WriteAsync(i, token);
                await Task.Delay(100, token);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task ConsumeAsync(ChannelReader<int> reader, CancellationToken token)
    {
        await foreach (var item in reader.ReadAllAsync(token))
        {
            if (item % 50 == 0) logger.LogInformation("diproses: {Item}", item);
        }
    }
}
