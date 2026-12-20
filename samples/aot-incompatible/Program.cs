using System.Text.Json;

// Fixture ketidakcocokan AOT. Dua pola yang tidak bisa dianalisis statis:
// 1) serialisasi JSON berbasis refleksi, 2) pembuatan tipe dari nama string.
if (args.Contains("--smoke"))
{
    Console.WriteLine("smoke: ok");
    return 0;
}

var payload = new Payload("contoh", 42);
Console.WriteLine(JsonSerializer.Serialize(payload));

var typeName = args.Length > 0 ? args[0] : "System.Text.StringBuilder";
var instance = Activator.CreateInstance(Type.GetType(typeName)!);
Console.WriteLine(instance?.GetType().FullName);
return 0;

internal sealed record Payload(string Name, int Value);
