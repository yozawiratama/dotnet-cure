using System.Diagnostics;
using System.Globalization;

// Pembangkit beban HTTP closed-loop sederhana.
// Pemakaian: loadgen <url> [--connections 64] [--duration 10] [--warmup 3]
// Keluaran: satu baris JSON (rps, p50/p95/p99 dalam milidetik, jumlah galat).
// Catatan jujur: pembangkit berjalan di mesin yang sama dengan server, jadi angka
// mutlaknya tidak mewakili produksi; yang sah dibandingkan hanyalah antar-kandidat
// pada mesin, durasi, dan jumlah koneksi yang sama.
if (args.Length == 0 || args[0].StartsWith('-'))
{
    Console.Error.WriteLine("pemakaian: loadgen <url> [--connections N] [--duration detik] [--warmup detik]");
    return 2;
}

string url = args[0];
int connections = IntOption("--connections", 64);
int duration = IntOption("--duration", 10);
int warmup = IntOption("--warmup", 3);

using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = connections, PooledConnectionLifetime = Timeout.InfiniteTimeSpan };
using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

await RunPhase(TimeSpan.FromSeconds(warmup), record: false);
var (latencies, errors, elapsed) = await RunPhase(TimeSpan.FromSeconds(duration), record: true);

latencies.Sort();
double Percentile(double p) => latencies.Count == 0 ? 0 : latencies[Math.Min(latencies.Count - 1, (int)Math.Ceiling(p * latencies.Count) - 1)];
string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

Console.WriteLine(
    $"{{\"url\":\"{url}\",\"connections\":{connections},\"durationSeconds\":{F(elapsed)},\"requests\":{latencies.Count},\"errors\":{errors}," +
    $"\"rps\":{F(latencies.Count / elapsed)},\"p50Ms\":{F(Percentile(0.50))},\"p95Ms\":{F(Percentile(0.95))},\"p99Ms\":{F(Percentile(0.99))}}}");
return errors > 0 && latencies.Count == 0 ? 1 : 0;

async Task<(List<double> Latencies, long Errors, double Elapsed)> RunPhase(TimeSpan length, bool record)
{
    using var cts = new CancellationTokenSource(length);
    long errorCount = 0;
    var clock = Stopwatch.StartNew();
    var workers = Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
    {
        var local = new List<double>(record ? 65536 : 0);
        while (!cts.IsCancellationRequested)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token);
                if (!response.IsSuccessStatusCode) { Interlocked.Increment(ref errorCount); continue; }
                if (record) local.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
            catch (Exception) { Interlocked.Increment(ref errorCount); }
        }
        return local;
    })).ToArray();

    var parts = await Task.WhenAll(workers);
    clock.Stop();
    return (parts.SelectMany(p => p).ToList(), Interlocked.Read(ref errorCount), clock.Elapsed.TotalSeconds);
}

int IntOption(string name, int fallback)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var v) && v > 0 ? v : fallback;
}
