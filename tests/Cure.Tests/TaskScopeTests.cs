using System.Diagnostics;
using Cure.Async;

namespace Cure.Tests;

public class TaskScopeTests
{
    [Fact]
    public async Task Success_returns_results_of_all_children()
    {
        var result = await TaskScope.Run(async scope =>
        {
            var a = scope.Spawn(async token => { await Task.Delay(5, token); return 2; });
            var b = scope.Spawn(async token => { await Task.Delay(5, token); return 40; });
            await scope.JoinAsync();
            return await a + await b;
        });

        Assert.Equal(42, result);
    }

    [Fact]
    public async Task One_child_failure_cancels_siblings_and_surfaces_original_exception()
    {
        bool siblingCancelled = false;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TaskScope.Run(async scope =>
        {
            _ = scope.Spawn(async token =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { siblingCancelled = true; throw; }
            });
            _ = scope.Spawn(async _ =>
            {
                await Task.Delay(10);
                throw new InvalidOperationException("boom");
            });
            await scope.JoinAsync();
        }));

        Assert.Equal("boom", ex.Message);
        Assert.True(siblingCancelled, "saudara harus melihat pembatalan sebelum scope selesai");
    }

    [Fact]
    public async Task Multiple_child_failures_are_all_reported()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = TaskScope.Run(async scope =>
        {
            _ = scope.Spawn(async _ => { await gate.Task; throw new InvalidOperationException("a"); });
            _ = scope.Spawn(async _ => { await gate.Task; throw new ArgumentException("b"); });
            await Task.Delay(20);
            gate.SetResult();
        });

        var ex = await Assert.ThrowsAsync<TaskScopeException>(() => run);
        Assert.Equal(2, ex.Failures.Count);
        Assert.Contains(ex.Failures, f => f is InvalidOperationException);
        Assert.Contains(ex.Failures, f => f is ArgumentException);
        Assert.Same(ex.Failures[0], ex.InnerException);
    }

    [Fact]
    public async Task Parent_cancellation_propagates_to_children()
    {
        using var cts = new CancellationTokenSource();
        bool childCancelled = false;

        var run = TaskScope.Run(async scope =>
        {
            _ = scope.Spawn(async token =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { childCancelled = true; throw; }
            });
            await scope.JoinAsync();
        }, cancellationToken: cts.Token);

        cts.CancelAfter(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(childCancelled);
    }

    [Fact]
    public async Task Early_body_exit_waits_for_children_by_default()
    {
        bool finished = false;

        await TaskScope.Run(scope =>
        {
            _ = scope.Spawn(async _ => { await Task.Delay(50); finished = true; });
            return Task.CompletedTask;
        });

        Assert.True(finished, "scope tidak boleh selesai sebelum anaknya mencapai keadaan akhir");
    }

    [Fact]
    public async Task Late_child_failure_after_body_exit_is_not_lost()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => TaskScope.Run(scope =>
        {
            _ = scope.Spawn(async _ => { await Task.Delay(30); throw new InvalidOperationException("late"); });
            return Task.CompletedTask;
        }));
    }

    [Fact]
    public async Task CancelChildren_policy_cancels_running_children_on_body_exit()
    {
        bool cancelled = false;

        await TaskScope.Run(scope =>
        {
            _ = scope.Spawn(async token =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled = true; throw; }
            });
            return Task.CompletedTask;
        }, new TaskScopeOptions { OnBodyExit = BodyExitPolicy.CancelChildren });

        Assert.True(cancelled);
    }

    [Fact]
    public async Task Body_awaiting_failed_child_reports_failure_once()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TaskScope.Run(async scope =>
        {
            var child = scope.Spawn<int>(async _ => { await Task.Yield(); throw new InvalidOperationException("once"); });
            return await child;
        }));

        Assert.Equal("once", ex.Message);
    }

    [Fact]
    public async Task Body_failure_cancels_children_and_is_surfaced()
    {
        bool cancelled = false;

        await Assert.ThrowsAsync<FormatException>(() => TaskScope.Run(async scope =>
        {
            _ = scope.Spawn(async token =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled = true; throw; }
            });
            await Task.Delay(10);
            throw new FormatException("body");
        }));

        Assert.True(cancelled);
    }

    [Fact]
    public async Task Non_cooperative_child_is_abandoned_after_grace_period_with_explicit_exception()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopwatch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<TaskScopeException>(() => TaskScope.Run(async scope =>
        {
            _ = scope.Spawn(async _ => await release.Task); // mengabaikan token
            _ = scope.Spawn(async _ => { await Task.Delay(10); throw new InvalidOperationException("boom"); });
            await scope.JoinAsync();
        }, new TaskScopeOptions { CancellationGracePeriod = TimeSpan.FromMilliseconds(100) }));

        stopwatch.Stop();
        release.SetResult();

        Assert.Contains(ex.Failures, f => f is InvalidOperationException);
        var abandoned = Assert.Single(ex.Failures.OfType<TaskScopeAbandonedException>());
        Assert.Equal(1, abandoned.AbandonedCount);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "scope tidak boleh menggantung pada anak yang tidak kooperatif");
    }

    [Fact]
    public async Task Without_grace_period_scope_waits_for_non_cooperative_child()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = TaskScope.Run(async scope =>
        {
            _ = scope.Spawn(async _ => await release.Task);
            _ = scope.Spawn(async _ => { await Task.Yield(); throw new InvalidOperationException("boom"); });
            await scope.JoinAsync();
        });

        var first = await Task.WhenAny(run, Task.Delay(150));
        Assert.NotSame(run, first); // masih menunggu: kontrol negatif untuk tes masa tenggang

        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => run);
    }

    [Fact]
    public async Task Spawn_after_scope_closed_is_rejected()
    {
        TaskScope? leaked = null;
        await TaskScope.Run(scope =>
        {
            leaked = scope;
            return Task.CompletedTask;
        });

        Assert.Throws<InvalidOperationException>(() => { _ = leaked!.Spawn(_ => Task.CompletedTask); });
    }

    [Fact]
    public async Task MaxConcurrency_bounds_simultaneous_children()
    {
        int running = 0, peak = 0;

        await TaskScope.Run(scope =>
        {
            for (int i = 0; i < 12; i++)
            {
                _ = scope.Spawn(async token =>
                {
                    int now = Interlocked.Increment(ref running);
                    InterlockedMax(ref peak, now);
                    await Task.Delay(15, token);
                    Interlocked.Decrement(ref running);
                });
            }
            return Task.CompletedTask;
        }, new TaskScopeOptions { MaxConcurrency = 3 });

        Assert.InRange(peak, 1, 3);
    }

    [Fact]
    public void Unbounded_channel_requires_written_justification()
    {
        Assert.Throws<ArgumentException>(() => CureChannel.CreateUnbounded<int>(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => CureChannel.CreateBounded<int>(0));
    }

    [Fact]
    public async Task Bounded_channel_applies_backpressure()
    {
        var channel = CureChannel.CreateBounded<int>(1);
        await channel.Writer.WriteAsync(1);

        var blocked = channel.Writer.WriteAsync(2).AsTask();
        await Task.Delay(30);
        Assert.False(blocked.IsCompleted, "penulis harus tertahan saat kanal penuh");

        Assert.Equal(1, await channel.Reader.ReadAsync());
        await blocked;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }
}
