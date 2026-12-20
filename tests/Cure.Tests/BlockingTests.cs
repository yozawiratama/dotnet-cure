using Cure.Analyzers;
using Microsoft.CodeAnalysis;

namespace Cure.Tests;

/// <summary>CURE1004 and CURE1005: calls that hold a pool thread inside async code or a task.</summary>
public class BlockingTests
{
    private const string Prelude = """
        using System;
        using System.IO;
        using System.Net.Http;
        using System.Threading;
        using System.Threading.Tasks;

        """;

    private static async Task<List<Diagnostic>> Run(string members)
    {
        var all = await RoslynHelpers.AnalyzeAsync(Prelude + "class C {\n" + members + "\n}", new BlockingAnalyzer());
        return all.Where(d => d.Id is BlockingAnalyzer.BlockingWaitId or BlockingAnalyzer.BlockingIoId).ToList();
    }

    [Theory]
    [InlineData("async Task M() { Thread.Sleep(50); await Task.Yield(); }", "Thread.Sleep", "the async method 'M'", "Task.Delay")]
    [InlineData("Task M() => Task.Run(() => Thread.Sleep(50));", "Thread.Sleep", "a task started by 'Run'", "Task.Delay")]
    [InlineData("void M() { Func<Task> f = async () => { Thread.Sleep(1); await Task.Yield(); }; }", "Thread.Sleep", "an async lambda", "Task.Delay")]
    [InlineData("async Task M(Task a, Task b) { Task.WaitAll(a, b); await a; }", "Task.WaitAll", "the async method 'M'", "Task.WhenAll")]
    [InlineData("async Task M(SemaphoreSlim s) { s.Wait(); await Task.Yield(); }", "SemaphoreSlim.Wait", "the async method 'M'", "WaitAsync")]
    [InlineData("async Task M(ManualResetEvent e) { e.WaitOne(); await Task.Yield(); }", "WaitHandle.WaitOne", "the async method 'M'", "TaskCompletionSource")]
    [InlineData("void M() { async Task Inner() { Thread.Sleep(1); await Task.Yield(); } }", "Thread.Sleep", "the async function 'Inner'", "Task.Delay")]
    public async Task A_blocking_wait_in_async_code_is_CURE1004(string member, string call, string where, string fix)
    {
        var only = Assert.Single(await Run(member));
        Assert.Equal(BlockingAnalyzer.BlockingWaitId, only.Id);
        Assert.Contains("'" + call + "'", only.GetMessage());
        Assert.Contains(where, only.GetMessage());
        Assert.Contains(fix, only.GetMessage());
    }

    [Theory]
    [InlineData("async Task<string> M() { await Task.Yield(); return File.ReadAllText(\"a\"); }", "File.ReadAllText", "File.ReadAllTextAsync")]
    [InlineData("async Task M(FileStream s, byte[] b) { await Task.Yield(); s.Write(b, 0, 1); }", "FileStream.Write", "WriteAsync")]
    [InlineData("async Task<string?> M(StreamReader r) { await Task.Yield(); return r.ReadLine(); }", "StreamReader.ReadLine", "ReadLineAsync")]
    [InlineData("async Task M(HttpClient c, HttpRequestMessage m) { await Task.Yield(); c.Send(m); }", "HttpClient.Send", "SendAsync")]
    public async Task Synchronous_io_in_async_code_is_CURE1005(string member, string call, string fix)
    {
        var only = Assert.Single(await Run(member));
        Assert.Equal(BlockingAnalyzer.BlockingIoId, only.Id);
        Assert.Contains("'" + call + "'", only.GetMessage());
        Assert.Contains(fix, only.GetMessage());
    }

    [Theory]
    // Synchronous code may block: it is the caller's own thread.
    [InlineData("void M() { Thread.Sleep(50); File.ReadAllText(\"a\"); }")]
    // A lambda inside async code that is not itself async and is not handed to a task starter.
    [InlineData("async Task M() { Action a = () => Thread.Sleep(1); await Task.Yield(); }")]
    // The awaitable forms.
    [InlineData("async Task M(SemaphoreSlim s) { await Task.Delay(50); await s.WaitAsync(); await File.ReadAllTextAsync(\"a\"); }")]
    // In-memory streams and readers never wait.
    [InlineData("async Task M(MemoryStream s, byte[] b) { await Task.Yield(); s.Write(b, 0, 1); new StringReader(\"x\").ReadToEnd(); }")]
    // A dedicated thread is allowed to block.
    [InlineData("Task M() => Task.Factory.StartNew(() => Thread.Sleep(50), TaskCreationOptions.LongRunning);")]
    public async Task Code_that_does_not_hold_a_shared_thread_passes(string member)
    {
        Assert.Empty(await Run(member));
    }
}
