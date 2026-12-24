using System.Diagnostics; using System.Net.Sockets; using System.Text; using System.Text.Json.Serialization;
Process.GetCurrentProcess().ProcessorAffinity = (nint)int.Parse(args[0]);
Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
var b = WebApplication.CreateSlimBuilder(); b.Logging.ClearProviders();
b.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, Ctx.Default));
var app = b.Build(); app.Urls.Add("http://127.0.0.1:0");
app.MapGet("/json", () => new Message("Hello, World!"));
app.MapGet("/list/{n:int}", (int n) => Enumerable.Range(0, n).Select(i => new Item(i, "item " + i, i * 1.5m, i % 2 == 0)).Where(i => i.Id % 3 != 0).OrderByDescending(i => i.Name).ToArray());
await app.StartAsync();
using var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }; var u = new Uri(app.Urls.First()); s.Connect(u.Host, u.Port);
var buf = new byte[65536];
foreach (var (path, n) in new[] { ("/json", 400), ("/list/100", 60) }) {
  var req = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: x\r\n\r\n"); s.Send(req); await Task.Delay(100); int len = s.Receive(buf);
  // 16 requests per write, so the server dominates and not the network. The best runs are kept:
  // on a busy laptop with fast and slow cores the average says nothing.
  var many = Enumerable.Repeat(req, 16).SelectMany(x => x).ToArray(); var all = new List<double>();
  for (int r = 0; r < 60; r++) { long t = Stopwatch.GetTimestamp(); for (int i = 0; i < n / 4; i++) { s.Send(many); int got = 0; while (got < len * 16) got += s.Receive(buf); }
    all.Add(Stopwatch.GetElapsedTime(t).TotalMicroseconds / (n / 4 * 16)); }
  all.Sort(); Console.WriteLine($"{path} {all[0]:F2} {all[6]:F2}");
}
record Message(string Text); record Item(int Id, string Name, decimal Price, bool Even);
[JsonSerializable(typeof(Message))][JsonSerializable(typeof(Item[]))] partial class Ctx : JsonSerializerContext;
