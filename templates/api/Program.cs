var app = CureApp.Build(args);

app.MapGet("/", () => Greeting.For("__NAME__"));

await app.RunAsync();
