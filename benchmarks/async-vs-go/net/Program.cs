using System.Diagnostics;
using System.Threading.Channels;

var w = args[0];
var sw = Stopwatch.StartNew();
switch (w)
{
    case "spawn":
    {
        const int n = 1_000_000; long c = 0;
        var tasks = new Task[n];
        for (int i = 0; i < n; i++)
            tasks[i] = Task.Run(async () => { await Task.Yield(); Interlocked.Increment(ref c); });
        await Task.WhenAll(tasks);
        if (c != n) throw new Exception("count");
        break;
    }
    case "chan":
    {
        const int n = 5_000_000;
        var ch = Channel.CreateBounded<int>(new BoundedChannelOptions(128) { SingleReader = true, SingleWriter = true });
        var reader = Task.Run(async () => { long s = 0; await foreach (var v in ch.Reader.ReadAllAsync()) s += v; return s; });
        for (int i = 0; i < n; i++) await ch.Writer.WriteAsync(i);
        ch.Writer.Complete();
        await reader;
        break;
    }
    case "block":        // what people write by mistake: a blocking call inside a task
    case "block-tuned":  // same code, thread pool told to expect it
    {
        const int n = 2000;
        if (w == "block-tuned") { ThreadPool.GetMinThreads(out _, out var io); if (!ThreadPool.SetMinThreads(n, io)) throw new Exception("SetMinThreads refused"); }
        var tasks = new Task[n];
        for (int i = 0; i < n; i++) tasks[i] = Task.Run(() => Thread.Sleep(50));
        await Task.WhenAll(tasks);
        break;
    }
    case "block-dedicated":  // same blocking code, each call on its own thread (what Go does for blocking syscalls)
    {
        const int n = 2000;
        var tasks = new Task[n];
        for (int i = 0; i < n; i++) tasks[i] = Task.Factory.StartNew(() => Thread.Sleep(50), TaskCreationOptions.LongRunning);
        await Task.WhenAll(tasks);
        break;
    }
    case "cpu":  // CPU-bound burst: more threads than cores only adds switching
    {
        const int n = 8000;
        var tasks = new Task[n];
        for (int i = 0; i < n; i++) tasks[i] = Task.Run(() => { var t = Stopwatch.StartNew(); long x = 0; while (t.ElapsedTicks < Stopwatch.Frequency / 1000) x++; return x; });
        await Task.WhenAll(tasks);
        break;
    }
    case "block-async":  // the correct version
    {
        const int n = 2000;
        var tasks = new Task[n];
        for (int i = 0; i < n; i++) tasks[i] = Task.Delay(50);
        await Task.WhenAll(tasks);
        break;
    }
    case "sleepers":
    {
        const int n = 100_000;
        var tasks = new Task[n];
        for (int i = 0; i < n; i++) tasks[i] = Task.Run(async () => await Task.Delay(1000));
        await Task.WhenAll(tasks);
        break;
    }
}
Console.WriteLine($"{w} {sw.ElapsedMilliseconds} ms");


