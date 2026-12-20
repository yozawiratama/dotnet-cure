using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Cure.AspNetCore;
using Cure.Async;
using Cure.Diagnostics;
using Cure.Memory;

// Aplikasi acuan: memakai seluruh pustaka Cure dalam satu API yang bisa dipublish NativeAOT.
var builder = WebApplication.CreateSlimBuilder(args);
builder.AddCureApiDefaults();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJsonContext.Default));

var app = builder.Build();
app.MapCureHealthEndpoints();

app.MapGet("/json", () => new Message("Hello, World!"));

// Dua pengambilan data konkuren dalam satu scope: bila satu gagal, yang lain dibatalkan.
app.MapGet("/dashboard/{userId:int}", async (int userId, CancellationToken ct) =>
    await TaskScope.Run(async scope =>
    {
        var user = scope.Spawn(token => FakeStore.GetUserAsync(userId, token));
        var orders = scope.Spawn(token => FakeStore.GetOrderCountAsync(userId, token));
        return new Dashboard(await user, await orders);
    }, cancellationToken: ct));

// Buffer sewaan dengan panjang logis: tidak ada alokasi array per permintaan.
app.MapGet("/checksum/{size:int}", (int size) =>
{
    if (size is < 1 or > 1_048_576) return Results.BadRequest(new Message("size must be between 1 and 1048576"));
    using var buffer = MemoryBuffer.Rent(size);
    buffer.Span.Fill(0x5A);
    return Results.Ok(new Checksum(size, Convert.ToHexString(SHA256.HashData(buffer.Span))));
});

app.MapGet("/diagnostics", () => CureDiagnostics.Snapshot());

if (args.Contains("--smoke"))
{
    app.Urls.Clear();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    using var http = new HttpClient();
    var baseUrl = app.Urls.First();
    bool ok = (await http.GetAsync(baseUrl + CureAspNetCoreExtensions.LivePath)).IsSuccessStatusCode
        && (await http.GetAsync(baseUrl + "/dashboard/7")).IsSuccessStatusCode
        && (await http.GetAsync(baseUrl + "/checksum/4096")).IsSuccessStatusCode;
    await app.StopAsync();
    Console.WriteLine(ok ? "smoke: ok" : "smoke: gagal");
    return ok ? 0 : 1;
}

await app.RunAsync();
return 0;

public sealed record Message(string Text);
public sealed record Dashboard(string User, int Orders);
public sealed record Checksum(int Size, string Sha256);

internal static class FakeStore
{
    public static async Task<string> GetUserAsync(int id, CancellationToken token)
    {
        await Task.Delay(5, token);
        return "user-" + id;
    }

    public static async Task<int> GetOrderCountAsync(int id, CancellationToken token)
    {
        await Task.Delay(5, token);
        return id % 10;
    }
}

[JsonSerializable(typeof(Message))]
[JsonSerializable(typeof(Dashboard))]
[JsonSerializable(typeof(Checksum))]
[JsonSerializable(typeof(ProcessSnapshot))]
internal sealed partial class ApiJsonContext : JsonSerializerContext;
