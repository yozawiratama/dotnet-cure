using System.Diagnostics.Metrics;
using System.Runtime.ExceptionServices;

namespace Cure.Async;

/// <summary>Apa yang terjadi pada anak yang masih berjalan saat badan scope selesai.</summary>
public enum BodyExitPolicy
{
    /// <summary>Tunggu semua anak selesai (default).</summary>
    WaitForChildren,
    /// <summary>Batalkan anak yang masih berjalan, lalu tunggu mereka berhenti.</summary>
    CancelChildren,
}

public sealed record TaskScopeOptions
{
    public static TaskScopeOptions Default { get; } = new();

    public BodyExitPolicy OnBodyExit { get; init; } = BodyExitPolicy.WaitForChildren;

    /// <summary>
    /// Batas waktu menunggu anak SETELAH pembatalan diminta. Pembatalan .NET bersifat kooperatif:
    /// anak yang mengabaikan token tidak bisa dihentikan paksa. <c>null</c> (default) berarti
    /// menunggu selamanya. Bila diisi dan terlampaui, scope melempar
    /// <see cref="TaskScopeAbandonedException"/> dan anak itu dilepas secara eksplisit (ASY-005).
    /// </summary>
    public TimeSpan? CancellationGracePeriod { get; init; }

    /// <summary>Batas anak yang berjalan bersamaan. <c>null</c> berarti tak terbatas (ASY-009).</summary>
    public int? MaxConcurrency { get; init; }
}

/// <summary>Beberapa anak gagal. <see cref="Exception.InnerException"/> adalah kegagalan pertama.</summary>
public sealed class TaskScopeException : Exception
{
    internal TaskScopeException(IReadOnlyList<Exception> failures, object scope)
        : base($"{failures.Count} operation(s) in the scope failed. First failure: {failures[0].Message}", failures[0])
    {
        Failures = failures;
        Scope = scope;
    }

    /// <summary>Semua kegagalan, urut waktu tercatat. Tidak ada yang dibuang (ASY-006).</summary>
    public IReadOnlyList<Exception> Failures { get; }

    internal object Scope { get; }
}

/// <summary>Anak tidak berhenti dalam masa tenggang setelah dibatalkan, lalu dilepas.</summary>
public sealed class TaskScopeAbandonedException : Exception
{
    internal TaskScopeAbandonedException(int abandoned, TimeSpan grace)
        : base($"{abandoned} operation(s) ignored cancellation for {grace.TotalMilliseconds:0} ms and were released from the scope. They are still running without an owner.")
    {
        AbandonedCount = abandoned;
    }

    public int AbandonedCount { get; }
}

/// <summary>
/// Scope konkurensi terstruktur di atas <see cref="Task"/> biasa. Bukan scheduler baru:
/// anak berjalan di ThreadPool/konteks yang sama seperti task lain, dan I/O konkuren
/// bukanlah paralelisme CPU (ASY-007).
/// </summary>
public sealed class TaskScope
{
    private static readonly Meter Meter = new("Cure.Async");
    private static readonly Counter<long> ScopesStarted = Meter.CreateCounter<long>("cure.async.scopes.started");
    private static readonly Counter<long> ChildrenSpawned = Meter.CreateCounter<long>("cure.async.children.spawned");
    private static readonly Counter<long> ChildrenFailed = Meter.CreateCounter<long>("cure.async.children.failed");
    private static readonly Counter<long> ChildrenAbandoned = Meter.CreateCounter<long>("cure.async.children.abandoned");

    private readonly object _gate = new();
    private readonly List<Task> _children = new();
    private readonly List<Exception> _failures = new();
    private readonly CancellationTokenSource _cts;
    private readonly TaskScopeOptions _options;
    private readonly SemaphoreSlim? _limiter;
    private bool _closed;

    private TaskScope(TaskScopeOptions options, CancellationToken parentToken)
    {
        if (options.MaxConcurrency is <= 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency must be positive.");
        _options = options;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        if (options.MaxConcurrency is int max) _limiter = new SemaphoreSlim(max, max);
        ScopesStarted.Add(1);
    }

    /// <summary>Token scope: dibatalkan saat induk batal atau saat satu anak gagal (fail-fast).</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>Jumlah anak yang belum selesai. Untuk diagnosis scope yang menggantung (ASY-010).</summary>
    public int RunningChildren
    {
        get
        {
            lock (_gate) return _children.Count(t => !t.IsCompleted);
        }
    }

    public static async Task<T> Run<T>(
        Func<TaskScope, Task<T>> body,
        TaskScopeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var scope = new TaskScope(options ?? TaskScopeOptions.Default, cancellationToken);
        T result = default!;
        Exception? bodyFailure = null;
        try
        {
            result = await body(scope).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bodyFailure = ex;
            scope.Cancel();
        }

        await scope.CloseAndWaitAsync().ConfigureAwait(false);
        scope.ThrowIfFailed(bodyFailure, cancellationToken);
        return result;
    }

    public static Task Run(
        Func<TaskScope, Task> body,
        TaskScopeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Run<bool>(async scope =>
        {
            await body(scope).ConfigureAwait(false);
            return true;
        }, options, cancellationToken);
    }

    /// <summary>Menjalankan operasi sebagai anak scope ini. Setiap anak punya pemilik (ASY-001).</summary>
    public Task<T> Spawn<T>(Func<CancellationToken, Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Task<T> child;
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("The scope is closed; new operations cannot start outside the scope's lifetime.");
            child = RunChildAsync(work);
            _children.Add(child);
        }
        ChildrenSpawned.Add(1);
        // Kegagalan sudah dicatat di scope; tandai teramati agar tidak memicu UnobservedTaskException.
        _ = child.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return child;
    }

    public Task Spawn(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return Spawn<bool>(async token =>
        {
            await work(token).ConfigureAwait(false);
            return true;
        });
    }

    /// <summary>
    /// Menunggu semua anak yang sudah dimulai. Melempar bila ada yang gagal.
    /// Opsional: scope tetap menunggu semua anak saat badan selesai (ASY-002).
    /// </summary>
    public async Task JoinAsync()
    {
        Task[] snapshot;
        lock (_gate) snapshot = _children.ToArray();
        // Masa tenggang berlaku juga di sini: anak yang mengabaikan pembatalan tidak boleh
        // membuat JoinAsync menggantung selamanya.
        int abandoned = await WaitWithGraceAsync(snapshot).ConfigureAwait(false);

        List<Exception> failures;
        lock (_gate) failures = new List<Exception>(_failures);
        if (abandoned > 0) failures.Add(new TaskScopeAbandonedException(abandoned, _options.CancellationGracePeriod!.Value));
        if (failures.Count == 1 && abandoned == 0) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 0) throw new TaskScopeException(failures, this);
        _cts.Token.ThrowIfCancellationRequested();
    }

    private async Task<T> RunChildAsync<T>(Func<CancellationToken, Task<T>> work)
    {
        // Yield lebih dulu: Spawn tidak pernah menjalankan kode pengguna secara sinkron di dalam kunci.
        await Task.Yield();
        bool entered = false;
        try
        {
            if (_limiter is not null)
            {
                await _limiter.WaitAsync(_cts.Token).ConfigureAwait(false);
                entered = true;
            }
            return await work(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Pembatalan yang berasal dari scope bukan kegagalan anak.
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure(ex);
            throw;
        }
        finally
        {
            if (entered) _limiter!.Release();
        }
    }

    private void RecordFailure(Exception ex)
    {
        lock (_gate) _failures.Add(ex);
        ChildrenFailed.Add(1);
        Cancel(); // fail-fast: minta saudara berhenti.
    }

    private void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
            // Callback pembatalan milik pengguna yang melempar tidak boleh menggagalkan scope.
        }
    }

    private int _abandoned;

    private async Task CloseAndWaitAsync()
    {
        Task[] snapshot;
        lock (_gate)
        {
            _closed = true;
            snapshot = _children.ToArray();
        }
        if (_options.OnBodyExit == BodyExitPolicy.CancelChildren && snapshot.Any(t => !t.IsCompleted)) Cancel();

        _abandoned = await WaitWithGraceAsync(snapshot).ConfigureAwait(false);
        if (_abandoned > 0)
        {
            ChildrenAbandoned.Add(_abandoned);
            return; // CTS sengaja tidak di-dispose: anak yang dilepas masih memegang tokennya.
        }
        _cts.Dispose();
    }

    /// <summary>
    /// Menunggu anak selesai. Tanpa masa tenggang: menunggu selamanya. Dengan masa tenggang:
    /// setelah pembatalan diminta, menunggu paling lama selama itu, lalu mengembalikan jumlah
    /// anak yang masih berjalan (dilepas).
    /// </summary>
    private async Task<int> WaitWithGraceAsync(Task[] snapshot)
    {
        var allDone = WhenAllNoThrow(snapshot);
        if (_options.CancellationGracePeriod is not TimeSpan grace)
        {
            await allDone.ConfigureAwait(false);
            return 0;
        }

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (_cts.Token.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), cancelled))
        {
            var first = await Task.WhenAny(allDone, cancelled.Task).ConfigureAwait(false);
            if (first == allDone) return 0;
        }
        using var graceCts = new CancellationTokenSource();
        var winner = await Task.WhenAny(allDone, Task.Delay(grace, graceCts.Token)).ConfigureAwait(false);
        graceCts.Cancel();
        return winner == allDone ? 0 : snapshot.Count(t => !t.IsCompleted);
    }

    private void ThrowIfFailed(Exception? bodyFailure, CancellationToken parentToken)
    {
        List<Exception> all;
        lock (_gate) all = new List<Exception>(_failures);

        if (bodyFailure is not null && !IsEcho(bodyFailure, all))
        {
            // Kegagalan badan yang bukan gema dari anak adalah kegagalan tersendiri.
            if (bodyFailure is not OperationCanceledException || all.Count == 0 && !parentToken.IsCancellationRequested)
                all.Add(bodyFailure);
        }
        if (_abandoned > 0) all.Add(new TaskScopeAbandonedException(_abandoned, _options.CancellationGracePeriod!.Value));

        if (all.Count == 0)
        {
            parentToken.ThrowIfCancellationRequested();
            if (bodyFailure is OperationCanceledException) ExceptionDispatchInfo.Capture(bodyFailure).Throw();
            return;
        }
        if (all.Count == 1) ExceptionDispatchInfo.Capture(all[0]).Throw();
        throw new TaskScopeException(all, this);
    }

    private bool IsEcho(Exception bodyFailure, List<Exception> childFailures)
    {
        if (bodyFailure is TaskScopeException tse && ReferenceEquals(tse.Scope, this)) return true;
        foreach (var f in childFailures)
            if (ReferenceEquals(f, bodyFailure)) return true;
        return false;
    }

    private static Task WhenAllNoThrow(Task[] tasks)
    {
        if (tasks.Length == 0) return Task.CompletedTask;
        return Task.WhenAll(tasks).ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
