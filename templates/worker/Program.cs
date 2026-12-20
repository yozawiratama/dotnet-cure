using __NS__;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<TickWorker>();
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(15);
    // A failing background service stops the host instead of dying silently.
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
});

using var host = builder.Build();

if (args.Contains("--smoke"))
{
    // Smoke mode for `cure smoke`: start, make sure it gets ready, then stop cleanly.
    await host.StartAsync();
    await host.StopAsync();
    Console.WriteLine("smoke: ok");
    return 0;
}

await host.RunAsync();
return 0;
