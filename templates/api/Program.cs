using System.Text.Json.Serialization;
using __NS__;

// CreateSlimBuilder: a minimal host that is compatible with trimming and NativeAOT.
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));
builder.Services.AddHealthChecks();

var app = builder.Build();

app.MapGet("/", () => Greeter.For("__NAME__"));
app.MapHealthChecks("/health/live");

if (args.Contains("--smoke"))
{
    // Smoke mode for `cure smoke`: start on a random port, call itself, then stop.
    app.Urls.Clear();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    using var http = new HttpClient();
    var response = await http.GetAsync(app.Urls.First() + "/health/live");
    await app.StopAsync();
    Console.WriteLine(response.IsSuccessStatusCode ? "smoke: ok" : "smoke: failed");
    return response.IsSuccessStatusCode ? 0 : 1;
}

await app.RunAsync();
return 0;

// JSON serialisation through a source generator: no reflection, safe for NativeAOT.
[JsonSerializable(typeof(Greeting))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
