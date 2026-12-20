using __NS__;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<TickWorker>();
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(15);
    // Layanan latar yang gagal menghentikan host, bukan mati diam-diam.
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
});

using var host = builder.Build();

if (args.Contains("--smoke"))
{
    // Mode asap untuk `cure smoke`: nyalakan, pastikan sampai siap, lalu berhenti rapi.
    await host.StartAsync();
    await host.StopAsync();
    Console.WriteLine("smoke: ok");
    return 0;
}

await host.RunAsync();
return 0;
