var app = CureApp.Build(args, builder => builder.Services.AddHostedService<TickWorker>());

await app.RunAsync();
