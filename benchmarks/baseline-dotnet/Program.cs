using System.Text.Json.Serialization;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, BaselineJsonContext.Default));

var app = builder.Build();
app.MapGet("/json", () => new Message("Hello, World!"));
app.MapGet("/health/live", () => Results.Ok());

if (args.Contains("--smoke"))
{
    Console.WriteLine("smoke: ok");
    return 0;
}

await app.RunAsync();
return 0;

public sealed record Message(string Text);

[JsonSerializable(typeof(Message))]
internal sealed partial class BaselineJsonContext : JsonSerializerContext;
