using System.Text.Json;
using System.Text.RegularExpressions;
using Cure.Core;

namespace Cure.Publish;

public enum ProbeStatus { Works, Refused, NotFound, TimedOut }

/// <summary>Hasil bertanya ke perintah luar. "Tidak ada", "menolak", dan "belum menjawab" adalah tiga hal berbeda.</summary>
public sealed record ProbeResult(ProbeStatus Status, int ExitCode = 0, string? Output = null)
{
    public bool Works => Status == ProbeStatus.Works;
}

public sealed record ProjectFacts(string AssemblyName, string Version, string TargetFramework);

/// <summary>Fakta proyek dan lingkungan, ditanyakan ke SDK resmi (bukan ditebak).</summary>
public static partial class EnvironmentProbe
{
    public static async Task<ProjectFacts?> ReadProjectAsync(string projectPath, CancellationToken ct = default)
    {
        var result = await ProcessRunner.RunAsync("dotnet", new[]
        {
            "msbuild", projectPath, "-nologo",
            "-getProperty:AssemblyName", "-getProperty:Version", "-getProperty:TargetFramework",
        }, cancellationToken: ct).ConfigureAwait(false);
        if (result.ExitCode != 0) return null;
        var json = string.Join("\n", result.Output);
        int start = json.IndexOf('{');
        if (start < 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(json[start..]);
            var props = doc.RootElement.GetProperty("Properties");
            return new ProjectFacts(
                props.GetProperty("AssemblyName").GetString() ?? "",
                props.GetProperty("Version").GetString() ?? "",
                props.GetProperty("TargetFramework").GetString() ?? "");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Folder antara (obj) khusus RID untuk konfigurasi Release. Dipakai untuk memaksa analisis
    /// ulang: build inkremental melewati kompilasi dan dengan itu ikut menelan peringatan IL.
    /// Mengembalikan <c>null</c> bila tidak bisa dipastikan aman untuk dihapus.
    /// </summary>
    public static async Task<string?> RidIntermediateDirectoryAsync(string projectPath, string rid, CancellationToken ct = default)
    {
        var result = await ProcessRunner.RunAsync("dotnet", new[]
        {
            "msbuild", projectPath, "-nologo", "-p:Configuration=Release", "-p:RuntimeIdentifier=" + rid,
            "-getProperty:IntermediateOutputPath",
        }, cancellationToken: ct).ConfigureAwait(false);
        if (result.ExitCode != 0) return null;
        var value = result.Output.Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return ResolveRidIntermediateDirectory(projectPath, value, rid);
    }

    /// <summary>
    /// MSBuild mengembalikan <c>obj\Release/net10.0/linux-x64/</c> juga di Linux. Di sana garis miring
    /// terbalik adalah karakter nama biasa, jadi tanpa penormalan jalurnya menunjuk folder yang tidak
    /// ada, penghapusan menjadi tanpa-efek, dan gerbang AOT lolos palsu (terbukti 2026-12-20).
    /// </summary>
    public static string? ResolveRidIntermediateDirectory(string projectPath, string? value, string rid)
    {
        if (string.IsNullOrEmpty(value)) return null;
        value = value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectPath))!, value));
        var segments = full.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        // Pagar: hanya folder yang jelas-jelas folder antara per-RID.
        return segments.Contains(rid, StringComparer.OrdinalIgnoreCase) && segments.Contains("obj", StringComparer.OrdinalIgnoreCase) ? full : null;
    }

    public static async Task<string> SdkVersionAsync(CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync("dotnet", new[] { "--version" }, cancellationToken: ct).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Output.Count > 0 ? r.Output[0].Trim() : "unknown";
    }

    public static async Task<bool> CommandWorksAsync(string file, params string[] args) =>
        (await ProbeAsync(TimeSpan.FromSeconds(20), file, args).ConfigureAwait(false)).Works;

    public static async Task<ProbeResult> ProbeAsync(TimeSpan timeout, string file, params string[] args)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var r = await ProcessRunner.RunAsync(file, args, cancellationToken: cts.Token).ConfigureAwait(false);
            if (!r.Started) return new ProbeResult(r.Blocked ? ProbeStatus.Refused : ProbeStatus.NotFound, r.ExitCode, r.Output.FirstOrDefault());
            if (r.ExitCode == 0) return new ProbeResult(ProbeStatus.Works);
            var said = r.Output.Select(l => StripNul(l).Trim()).FirstOrDefault(l => l.Length > 0);
            return new ProbeResult(ProbeStatus.Refused, r.ExitCode, said);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(ProbeStatus.TimedOut);
        }
    }

    /// <summary>WSL yang tidur harus menyalakan mesin virtualnya dulu; di komputer sibuk itu bisa lama.</summary>
    public static readonly TimeSpan WslStartTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Memastikan WSL menjawab. Penolakan diulang sekali, karena WSL yang sedang bangun atau berhenti
    /// bisa menolak sesaat; perintah yang memang tidak ada tidak diulang.
    /// </summary>
    public static async Task<ProbeResult> WslAsync(Func<Task<ProbeResult>>? probe = null, TimeSpan? pause = null)
    {
        probe ??= () => ProbeAsync(WslStartTimeout, "wsl", "-e", "true");
        var first = await probe().ConfigureAwait(false);
        if (first.Status != ProbeStatus.Refused) return first;
        await Task.Delay(pause ?? TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        return await probe().ConfigureAwait(false);
    }

    /// <summary>Mengubah jalur Windows menjadi jalur WSL lewat <c>wslpath</c>.</summary>
    public static async Task<string?> ToWslPathAsync(string windowsPath)
    {
        var r = await ProcessRunner.RunAsync("wsl", new[] { "-e", "wslpath", "-a", windowsPath }).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Output.Count > 0 ? StripNul(r.Output[0]).Trim() : null;
    }

    /// <summary>wsl.exe kadang menulis UTF-16; buang NUL agar teks terbaca.</summary>
    public static string StripNul(string s) => s.Replace("\0", "", StringComparison.Ordinal);

    [GeneratedRegex(@"(\d+\.\d+)\s*$")]
    private static partial Regex TrailingVersion();

    public static async Task<string?> GlibcVersionAsync(bool viaWsl)
    {
        var r = viaWsl
            ? await ProcessRunner.RunAsync("wsl", new[] { "-e", "ldd", "--version" }).ConfigureAwait(false)
            : await ProcessRunner.RunAsync("ldd", new[] { "--version" }).ConfigureAwait(false);
        if (!r.Started || r.Output.Count == 0) return null;
        var m = TrailingVersion().Match(StripNul(r.Output[0]));
        return m.Success ? m.Groups[1].Value : null;
    }
}

public sealed record NativeDependencyResult(string Discovery, List<string>? Libraries);

/// <summary>Daftar pustaka native yang dibutuhkan executable, bila bisa ditemukan (DEP-007).</summary>
public static partial class NativeDependencyInspector
{
    [GeneratedRegex(@"^\s*(?<name>\S+)\s*(=>\s*(?<path>\S+))?")]
    private static partial Regex LddLine();

    public static async Task<NativeDependencyResult> InspectAsync(string executablePath, TargetInfo target, HostInfo host)
    {
        if (target.Os != "linux" || !File.Exists(executablePath)) return new NativeDependencyResult("not-available", null);

        ProcessResult r;
        string discovery;
        if (host.Os == "linux")
        {
            r = await ProcessRunner.RunAsync("ldd", new[] { executablePath }).ConfigureAwait(false);
            discovery = "ldd";
        }
        else if (host.Os == "win")
        {
            var wslPath = await EnvironmentProbe.ToWslPathAsync(executablePath).ConfigureAwait(false);
            if (wslPath is null) return new NativeDependencyResult("not-available", null);
            r = await ProcessRunner.RunAsync("wsl", new[] { "-e", "ldd", wslPath }).ConfigureAwait(false);
            discovery = "ldd (wsl)";
        }
        else
        {
            return new NativeDependencyResult("not-available", null);
        }

        if (!r.Started || r.ExitCode != 0) return new NativeDependencyResult("not-available", null);
        var libs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in r.Output)
        {
            var line = EnvironmentProbe.StripNul(raw);
            var m = LddLine().Match(line);
            if (!m.Success) continue;
            var name = m.Groups["name"].Value;
            if (name.Length == 0 || name.StartsWith("linux-vdso", StringComparison.Ordinal)) continue;
            libs.Add(Path.GetFileName(name));
        }
        return new NativeDependencyResult(discovery, libs.ToList());
    }
}

/// <summary>Kemasan container: gambar dasar dan isi runtime harus terlihat (§6.2).</summary>
public static class ContainerFile
{
    public static ContainerInfo Describe(TargetInfo target, DeploymentMode mode)
    {
        bool musl = target.Libc == "musl";
        string baseImage = mode == DeploymentMode.FrameworkDependent
            ? (musl ? "mcr.microsoft.com/dotnet/aspnet:10.0-alpine" : "mcr.microsoft.com/dotnet/aspnet:10.0")
            : (musl ? "mcr.microsoft.com/dotnet/runtime-deps:10.0-alpine" : "mcr.microsoft.com/dotnet/runtime-deps:10.0");
        return new ContainerInfo
        {
            BaseImage = baseImage,
            IncludesDotnetRuntime = mode != DeploymentMode.NativeAot,
        };
    }

    public static string Render(ContainerInfo info, string appName, DeploymentMode mode)
    {
        string entry = mode == DeploymentMode.FrameworkDependent
            ? $"ENTRYPOINT [\"dotnet\", \"/app/{appName}.dll\"]"
            : $"ENTRYPOINT [\"/app/{appName}\"]";
        return string.Join("\n", new[]
        {
            $"# Generated by {ProductInfo.CommandName} publish --package container",
            $"# Mode: {Names.Of(mode)}; .NET runtime inside the image: {(info.IncludesDotnetRuntime ? "yes" : "no")}",
            $"FROM {info.BaseImage}",
            "WORKDIR /app",
            "COPY . /app",
            "# Least privilege: the non-root user that ships with the .NET images.",
            "USER $APP_UID",
            entry,
            "",
        });
    }
}
