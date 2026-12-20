using System.Buffers;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Cure.Async;
using Cure.Memory;

// Mikro-benchmark: abstraksi Cure dibandingkan dengan primitif .NET yang dibungkusnya.
// Hasil negatif (Cure lebih lambat / lebih banyak alokasi) ikut dilaporkan apa adanya.
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

[MemoryDiagnoser]
public class TaskScopeBenchmarks
{
    [Params(2, 16)]
    public int Children;

    private static async Task<int> Work(int value, CancellationToken token)
    {
        await Task.Yield();
        return value;
    }

    [Benchmark(Baseline = true)]
    public async Task<int> WhenAll()
    {
        var tasks = new Task<int>[Children];
        for (int i = 0; i < tasks.Length; i++) tasks[i] = Work(i, CancellationToken.None);
        var results = await Task.WhenAll(tasks);
        return results.Length;
    }

    [Benchmark]
    public Task<int> Scope() => TaskScope.Run(async scope =>
    {
        var tasks = new Task<int>[Children];
        for (int i = 0; i < tasks.Length; i++)
        {
            int value = i;
            tasks[i] = scope.Spawn(token => Work(value, token));
        }
        await scope.JoinAsync();
        return tasks.Length;
    });
}

[MemoryDiagnoser]
public class BufferBenchmarks
{
    [Params(256, 65536)]
    public int Size;

    [Benchmark(Baseline = true)]
    public int NewArray()
    {
        var array = new byte[Size];
        array[0] = 1;
        return array.Length;
    }

    [Benchmark]
    public int ArrayPoolDirect()
    {
        var array = ArrayPool<byte>.Shared.Rent(Size);
        try
        {
            array[0] = 1;
            return Size;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    [Benchmark]
    public int CureMemoryBuffer()
    {
        using var buffer = MemoryBuffer.Rent(Size);
        buffer.Span[0] = 1;
        return buffer.Length;
    }
}
