using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;

// dotnet run -c Release -- cure|signalr <port>
string mode = args.Length > 0 ? args[0] : "cure";
string port = args.Length > 1 ? args[1] : "5301";

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:" + port);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, BenchJson.Default));
if (mode == "signalr") builder.Services.AddSignalR();
var app = builder.Build();

Func<Tick, Task> send;
if (mode == "signalr")
{
    app.MapHub<TickHub>("/live/ticks");
    var hub = app.Services.GetRequiredService<IHubContext<TickHub>>();
    send = tick => hub.Clients.All.SendAsync("tick", tick);
}
else
{
    var ticks = app.Publish<Tick>("/live/ticks");
    send = tick => { ticks.Send(tick); return Task.CompletedTask; };
}

app.MapGet("/bench/memory", () => Environment.WorkingSet.ToString(System.Globalization.CultureInfo.InvariantCulture));
app.MapPost("/bench/send", async (int count) =>
{
    for (int i = 0; i < count; i++) await send(new Tick(i, "a message of ordinary length for a list"));
    return count.ToString(System.Globalization.CultureInfo.InvariantCulture);
});
await app.RunAsync();

public record Tick(int Number, string Text);

public sealed class TickHub : Hub;

[JsonSerializable(typeof(Tick))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
internal sealed partial class BenchJson : JsonSerializerContext;
