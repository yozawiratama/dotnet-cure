using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cure.Core;

namespace Cure.SizeOptimization;

public sealed record SizeSummary(
    long MainExecutable,
    long ApplicationFiles,
    long RuntimeComponents,
    long NativeDependencies,
    long Symbols,
    long Other,
    long Total,
    int FileCount)
{
    public static SizeSummary From(IEnumerable<ArtifactFile> files)
    {
        long main = 0, app = 0, runtime = 0, native = 0, symbols = 0, other = 0;
        int count = 0;
        foreach (var f in files)
        {
            count++;
            switch (f.Category)
            {
                case ArtifactCategory.MainExecutable: main += f.Size; break;
                case ArtifactCategory.ApplicationAssembly: app += f.Size; break;
                case ArtifactCategory.RuntimeComponent: runtime += f.Size; break;
                case ArtifactCategory.NativeLibrary: native += f.Size; break;
                case ArtifactCategory.Symbols: symbols += f.Size; break;
                default: other += f.Size; break;
            }
        }
        return new SizeSummary(main, app, runtime, native, symbols, other, main + app + runtime + native + symbols + other, count);
    }
}

public sealed class SizeBaseline
{
    public string RuntimeIdentifier { get; set; } = "";
    public string DeploymentMode { get; set; } = "";
    public long TotalBytes { get; set; }
    public long MainExecutableBytes { get; set; }
    public string RecordedAtUtc { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SizeBaseline))]
internal sealed partial class SizeJsonContext : JsonSerializerContext;

public sealed record SizeReportInput(
    string Application,
    string Target,
    string Mode,
    string RuntimeNote,
    SizeSummary Summary,
    bool ReadyToRun,
    string SelfContained,
    bool NativeAot,
    string Trimming,
    string OptimizationPolicy,
    IReadOnlyList<string> Warnings,
    SizeBaseline? Baseline,
    long? ContainerImageBytes = null);

public static class SizeReport
{
    public static string FormatBytes(long bytes)
    {
        string human = bytes switch
        {
            >= 1024L * 1024 * 1024 => (bytes / (1024d * 1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " GB",
            >= 1024L * 1024 => (bytes / (1024d * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " MB",
            >= 1024L => (bytes / 1024d).ToString("0.00", CultureInfo.InvariantCulture) + " KB",
            _ => bytes.ToString(CultureInfo.InvariantCulture) + " B",
        };
        return $"{human} ({bytes.ToString("N0", CultureInfo.InvariantCulture)} B)";
    }

    /// <summary>Semua angka di laporan ini adalah hasil ukur, bukan estimasi (SIZE-012).</summary>
    public static string Render(SizeReportInput input)
    {
        var s = input.Summary;
        var sb = new StringBuilder();
        sb.AppendLine(L.T("CURE PUBLISH ANALYSIS (all sizes: measured from the publish directory)", "CURE PUBLISH ANALYSIS (semua ukuran: terukur dari direktori publish)"));
        sb.AppendLine();
        sb.AppendLine($"Application: {input.Application}");
        sb.AppendLine($"Target:      {input.Target}");
        sb.AppendLine($"Mode:        {input.Mode}");
        sb.AppendLine($"Runtime:     {input.RuntimeNote}");
        sb.AppendLine();
        sb.AppendLine($"Main executable:       {FormatBytes(s.MainExecutable)}");
        sb.AppendLine($"Application files:     {FormatBytes(s.ApplicationFiles)}");
        sb.AppendLine($"Runtime components:    {FormatBytes(s.RuntimeComponents)}");
        sb.AppendLine($"Native dependencies:   {FormatBytes(s.NativeDependencies)}");
        sb.AppendLine($"Symbols/debug files:   {FormatBytes(s.Symbols)}");
        sb.AppendLine($"Other files:           {FormatBytes(s.Other)}");
        sb.AppendLine("-----------------------------------------------");
        sb.AppendLine($"Total publish output:  {FormatBytes(s.Total)}  [{s.FileCount} {L.T("files", "berkas")}]");
        if (input.ContainerImageBytes is long image)
            sb.AppendLine($"Container image:       {FormatBytes(image)}");
        sb.AppendLine();
        sb.AppendLine($"ReadyToRun:            {(input.ReadyToRun ? "enabled" : "disabled")}");
        sb.AppendLine($"Self-contained:        {input.SelfContained}");
        sb.AppendLine($"NativeAOT:             {(input.NativeAot ? "enabled" : "disabled")}");
        sb.AppendLine($"Trimming:              {input.Trimming}");
        sb.AppendLine($"Optimization policy:   {input.OptimizationPolicy}");

        if (input.Baseline is { } b)
        {
            sb.AppendLine();
            if (!string.Equals(b.DeploymentMode, input.Mode, StringComparison.Ordinal)
                || !string.Equals(b.RuntimeIdentifier, input.Target, StringComparison.Ordinal))
            {
                sb.AppendLine(L.T($"Baseline ({b.RuntimeIdentifier}, {b.DeploymentMode}) is NOT comparable with this build; no difference is computed (SIZE-008).", $"Baseline ({b.RuntimeIdentifier}, {b.DeploymentMode}) TIDAK setara dengan build ini; selisih tidak dihitung (SIZE-008)."));
            }
            else
            {
                long delta = s.Total - b.TotalBytes;
                string pct = b.TotalBytes == 0 ? "n/a"
                    : (delta * 100d / b.TotalBytes).ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%";
                sb.AppendLine($"Baseline total:        {FormatBytes(b.TotalBytes)} ({L.T("recorded", "direkam")} {b.RecordedAtUtc})");
                sb.AppendLine($"{L.T("Change (measured):    ", "Perubahan (terukur):   ")}{(delta >= 0 ? "+" : "-")}{FormatBytes(Math.Abs(delta))}  {pct}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Warnings:");
        if (input.Warnings.Count == 0) sb.AppendLine(L.T("- (none)", "- (tidak ada)"));
        foreach (var w in input.Warnings) sb.AppendLine("- " + w);
        return sb.ToString();
    }

    public static SizeBaseline? LoadBaseline(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), SizeJsonContext.Default.SizeBaseline);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void SaveBaseline(string path, SizeBaseline baseline) =>
        File.WriteAllText(path, JsonSerializer.Serialize(baseline, SizeJsonContext.Default.SizeBaseline));
}
