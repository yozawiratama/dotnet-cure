using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Cure.Diagnostics;

/// <summary>
/// Nama sumber telemetri standar .NET milik platform. Tidak ada backend khusus:
/// cukup daftarkan nama ini ke OpenTelemetry atau <c>dotnet-counters</c> (§10.3).
/// </summary>
public static class CureDiagnostics
{
    public const string ActivitySourceName = "Cure";
    public const string AsyncMeterName = "Cure.Async";
    public const string AppMeterName = "Cure.App";

    public static ActivitySource ActivitySource { get; } = new(ActivitySourceName);
    public static Meter AppMeter { get; } = new(AppMeterName);

    /// <summary>Semua meter platform, untuk didaftarkan sekaligus.</summary>
    public static IReadOnlyList<string> MeterNames { get; } = new[] { AsyncMeterName, AppMeterName };

    /// <summary>Ringkasan proses untuk diagnosis cepat tanpa alat tambahan.</summary>
    public static ProcessSnapshot Snapshot()
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        return new ProcessSnapshot(
            WorkingSetBytes: process.WorkingSet64,
            ManagedHeapBytes: GC.GetTotalMemory(forceFullCollection: false),
            TotalAllocatedBytes: GC.GetTotalAllocatedBytes(),
            Gen0Collections: GC.CollectionCount(0),
            Gen2Collections: GC.CollectionCount(2),
            TotalPauseMilliseconds: GC.GetTotalPauseDuration().TotalMilliseconds,
            HeapSizeBytes: gc.HeapSizeBytes,
            UptimeMilliseconds: (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds);
    }
}

public sealed record ProcessSnapshot(
    long WorkingSetBytes,
    long ManagedHeapBytes,
    long TotalAllocatedBytes,
    int Gen0Collections,
    int Gen2Collections,
    double TotalPauseMilliseconds,
    long HeapSizeBytes,
    double UptimeMilliseconds);
