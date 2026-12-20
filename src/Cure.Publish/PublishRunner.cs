using Cure.Core;
using Cure.SizeOptimization;

namespace Cure.Publish;

public sealed record PublishOutcome(int ExitCode, PublishManifest? Manifest, string? ManifestPath);

/// <summary>
/// Alur publish native-first. Tidak pernah menurunkan mode secara diam-diam (DEP-003):
/// fallback hanya terjadi bila diminta eksplisit, dan alasannya dicatat (DEP-004).
/// </summary>
public sealed class PublishRunner
{
    private readonly CureConsole _console;
    private readonly HostInfo _host;

    public PublishRunner(CureConsole console, HostInfo? host = null)
    {
        _console = console;
        _host = host ?? HostInfo.Current;
    }

    /// <summary>
    /// Publish selalu ditulis ke folder staging dan baru dipindah ke folder tujuan setelah
    /// gerbang lolos. Artefak yang ditolak tidak pernah tertinggal di folder tujuan.
    /// </summary>
    public async Task<PublishOutcome> RunAsync(PublishRequest request, CancellationToken ct = default)
    {
        var final = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.OutputDirectory));
        var staging = final + ".staging";
        DeleteDirectory(staging);
        try
        {
            return await RunCoreAsync(request with { OutputDirectory = final }, staging, ct).ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectory(staging);
        }
    }

    private static void DeleteDirectory(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private void Promote(string staging, string final)
    {
        if (Directory.Exists(final))
        {
            bool ours = File.Exists(Path.Combine(final, ProductInfo.ManifestFileName)) || !Directory.EnumerateFileSystemEntries(final).Any();
            if (ours)
            {
                Directory.Delete(final, recursive: true);
            }
            else
            {
                _console.Warn($"Folder keluaran '{final}' berisi berkas yang bukan hasil {ProductInfo.CommandName}; berkas lama tidak dihapus dan akan ikut terhitung di laporan ukuran.");
                foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(final, Path.GetRelativePath(staging, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(file, target, overwrite: true);
                }
                return;
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        Directory.Move(staging, final);
    }

    private async Task<PublishOutcome> RunCoreAsync(PublishRequest request, string staging, CancellationToken ct)
    {
        var staged = request with { OutputDirectory = staging };
        if (!File.Exists(request.ProjectPath))
        {
            _console.Error($"Berkas proyek tidak ditemukan: {request.ProjectPath}", "berikan --project <jalur .csproj> atau jalankan dari folder proyek.");
            return new PublishOutcome(ExitCodes.Usage, null, null);
        }

        if (request.Target.Support == TargetSupport.Unvalidated)
            _console.Warn($"Target {request.Target.Rid} belum divalidasi oleh {ProductInfo.ProductName}; hasil tidak dijamin oleh matriks dukungan.");
        else if (request.Target.Support == TargetSupport.Candidate)
            _console.Warn($"Target {request.Target.Rid} berstatus kandidat: toolchain dan dependensi native belum tervalidasi penuh.");

        if (request.Package == PackageShape.Container && request.Target.Os != "linux")
        {
            _console.Error("Kemasan container di 0.1 hanya untuk target linux.", "pilih --target linux-x64 / linux-arm64 / linux-musl-x64.");
            return new PublishOutcome(ExitCodes.UnsupportedTarget, null, null);
        }
        if (request.ReadyToRun && request.Mode == DeploymentMode.NativeAot)
            _console.Warn("--ready-to-run diabaikan: ReadyToRun adalah optimasi CoreCLR, bukan bagian dari NativeAOT.");
        if (request.Trim && request.Mode == DeploymentMode.FrameworkDependent)
            _console.Warn("--trim diabaikan: trimming tidak berlaku untuk mode framework-dependent.");

        var facts = await EnvironmentProbe.ReadProjectAsync(request.ProjectPath, ct).ConfigureAwait(false);
        if (facts is null)
        {
            _console.Error("Tidak bisa membaca properti proyek lewat 'dotnet msbuild'.", $"jalankan '{ProductInfo.CommandName} doctor' untuk memeriksa SDK.");
            return new PublishOutcome(ExitCodes.BuildFailed, null, null);
        }

        var mode = request.Mode;
        string? fallbackReason = null;

        if (mode == DeploymentMode.NativeAot)
        {
            var check = NativeToolchain.Check(_host, request.Target);
            foreach (var w in check.Warnings) _console.Warn(w);
            if (!check.Ok)
            {
                if (request.AllowFallback == DeploymentMode.SelfContained)
                {
                    fallbackReason = check.Error;
                    AnnounceFallback(fallbackReason!);
                    mode = DeploymentMode.SelfContained;
                }
                else
                {
                    _console.Error(check.Error!, check.NextStep);
                    return new PublishOutcome(ExitCodes.UnsupportedTarget, null, null);
                }
            }
        }

        var attempt = await PublishOnceAsync(staged, mode, ct).ConfigureAwait(false);

        if (mode == DeploymentMode.NativeAot && (attempt.ExitCode != 0 || attempt.Issues.Count > 0))
        {
            if (attempt.ExitCode != 0 && AotWarningParser.LooksLikeCrossOs(attempt.Output))
            {
                _console.Error("SDK menolak kompilasi NativeAOT lintas OS.", "publish di host dengan OS yang sama dengan target.");
                return new PublishOutcome(ExitCodes.UnsupportedTarget, null, null);
            }
            if (attempt.ExitCode != 0 && attempt.Issues.Count == 0 && AotWarningParser.LooksLikeMissingToolchain(attempt.Output))
            {
                _console.Error("Toolchain native untuk NativeAOT tidak ditemukan di host ini.",
                    _host.Os == "win"
                        ? "pasang workload 'Desktop development with C++' di Visual Studio Installer."
                        : "pasang clang dan zlib1g-dev (Debian/Ubuntu: apt install clang zlib1g-dev).");
                return new PublishOutcome(ExitCodes.MissingToolchain, null, null);
            }
            // Error kompilasi biasa bisa muncul bersama peringatan IL dari analyzer. Itu build yang
            // rusak, bukan ketidakcocokan AOT, dan fallback tidak akan menolongnya.
            if (attempt.Issues.Count == 0 || attempt.ExitCode != 0 && AotWarningParser.HasNonAotErrors(attempt.Output))
            {
                _console.Error("Build aplikasi gagal sebelum analisis AOT selesai (bukan masalah kompatibilitas AOT).",
                    $"perbaiki error kompilasi di atas; jalankan ulang dengan --verbose untuk perintah SDK yang dipakai.");
                return new PublishOutcome(ExitCodes.BuildFailed, null, null);
            }

            _console.Error($"Aplikasi belum kompatibel dengan NativeAOT: {attempt.Issues.Count} penghalang.");
            foreach (var issue in attempt.Issues)
                _console.Plain($"  {issue.Code}: {issue.Message}" + (issue.Origin.Length > 0 ? $"\n      di {issue.Origin}" : ""));

            if (request.AllowFallback != DeploymentMode.SelfContained)
            {
                _console.Plain("");
                _console.Plain("Tidak ada artefak yang dinyatakan sah; mode TIDAK diturunkan secara otomatis.");
                _console.Plain("Pilihan:");
                _console.Plain("  1. Perbaiki atau ganti kode/dependensi yang disebut di atas.");
                _console.Plain($"  2. Terima fallback secara eksplisit: {ProductInfo.CommandName} publish --target {request.Target.Rid} --mode native --allow-fallback self-contained");
                _console.Plain($"  3. Pilih mode kompatibilitas: {ProductInfo.CommandName} publish --target {request.Target.Rid} --mode self-contained");
                return new PublishOutcome(ExitCodes.AotIncompatible, null, null);
            }

            fallbackReason = $"NativeAOT tidak kompatibel: {string.Join(", ", attempt.Issues.Select(i => i.Code).Distinct())} ({attempt.Issues.Count} penghalang).";
            AnnounceFallback(fallbackReason);
            mode = DeploymentMode.SelfContained;
            DeleteDirectory(staging);
            attempt = await PublishOnceAsync(staged, mode, ct).ConfigureAwait(false);
        }

        if (attempt.ExitCode != 0)
        {
            _console.Error($"'dotnet publish' gagal dengan kode {attempt.ExitCode}.", "periksa error build di atas; --verbose menampilkan perintah SDK lengkap.");
            return new PublishOutcome(ExitCodes.BuildFailed, null, null);
        }

        Promote(staging, request.OutputDirectory);

        var manifest = await BuildManifestAsync(request, mode, fallbackReason, facts, attempt, ct).ConfigureAwait(false);
        var manifestPath = Path.Combine(request.OutputDirectory, ProductInfo.ManifestFileName);
        ManifestStore.Save(manifestPath, manifest);

        PrintReport(request, manifest);
        _console.Info($"Manifest: {manifestPath}");
        _console.Info($"Uji di lingkungan bersih belum dijalankan. Jalankan: {ProductInfo.CommandName} smoke --publish-dir \"{request.OutputDirectory}\"");
        return new PublishOutcome(ExitCodes.Ok, manifest, manifestPath);
    }

    private void AnnounceFallback(string reason)
    {
        _console.Warn("FALLBACK EKSPLISIT ke self-contained CoreCLR (diminta lewat --allow-fallback).");
        _console.Plain("  alasan:   " + reason);
        _console.Plain("  runtime:  CoreCLR dan JIT ikut dibundel; target tetap tidak perlu memasang .NET Runtime.");
        _console.Plain("  dampak:   artefak lebih besar dan start lebih lambat dibanding NativeAOT; angka nyata ada di laporan ukuran.");
    }


    /// <summary>
    /// Terbukti 2026-12-20: biner NativeAOT linux-arm64 berhenti saat start di lingkungan tanpa
    /// libicu. ICU dimuat saat jalan (dlopen), jadi tidak muncul di daftar ldd.
    /// </summary>
    internal const string IcuAssumption =
        "libicu WAJIB ada di target: tanpa itu aplikasi berhenti saat start. ICU dimuat saat jalan, jadi tidak terlihat di daftar dependensi ldd. "
        + "Kebutuhan ini hilang dengan --invariant-globalization (perilaku budaya/pengurutan berubah; opt-in).";

    /// <summary>
    /// Terbukti 2026-12-20: API acuan linux-arm64 berhenti dengan "No usable version of libssl was
    /// found" saat menghitung SHA-256 di lingkungan tanpa OpenSSL. Juga dimuat saat jalan.
    /// </summary>
    internal const string OpenSslAssumption =
        "OpenSSL (libssl) WAJIB ada di target bila aplikasi memakai kriptografi, hash, HTTPS, atau TLS: tanpa itu proses berhenti saat pemakaian pertama. "
        + "Dimuat saat jalan, jadi tidak terlihat di daftar dependensi ldd.";

    private sealed record Attempt(int ExitCode, IReadOnlyList<string> Output, IReadOnlyList<CompatibilityIssue> Issues, IReadOnlyList<string> Arguments);

    private async Task<Attempt> PublishOnceAsync(PublishRequest request, DeploymentMode mode, CancellationToken ct)
    {
        var args = PublishPlanner.BuildArguments(request, mode).ToList();
        // Properti yang ditulis pengguna menang atas tebakan toolchain.
        if (!args.Any(a => a.StartsWith("-p:ObjCopyName=", StringComparison.OrdinalIgnoreCase)))
            args.AddRange(NativeToolchain.CrossArchitectureArguments(_host, request.Target, mode));
        // Gerbang kompatibilitas bergantung pada peringatan IL. Build inkremental melewati
        // kompilasi dan ikut menelan peringatan itu, jadi folder antara per-RID dibuang dulu.
        var intermediate = await EnvironmentProbe.RidIntermediateDirectoryAsync(request.ProjectPath, request.Target.Rid, ct).ConfigureAwait(false);
        if (intermediate is not null) DeleteDirectory(intermediate);
        else if (mode != DeploymentMode.FrameworkDependent)
            _console.Warn("Folder antara per-RID tidak bisa dipastikan; analisis AOT mungkin memakai hasil build lama. Hapus folder obj bila ragu.");
        _console.Info($"Publish {Names.Of(mode)} untuk {request.Target.Rid} ...");
        _console.Detail(ProcessRunner.Describe("dotnet", args));
        var result = await ProcessRunner.RunAsync("dotnet", args, onLine: line =>
        {
            // CLI-003: keluaran build yang bermakna tetap terlihat.
            if (_console.Verbose || line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("warning", StringComparison.OrdinalIgnoreCase))
                _console.Plain("  " + line);
        }, environment: NativeToolchain.BuildEnvironment(_host, mode), cancellationToken: ct).ConfigureAwait(false);
        var issues = mode == DeploymentMode.FrameworkDependent
            ? Array.Empty<CompatibilityIssue>()
            : AotWarningParser.Parse(result.Output);
        return new Attempt(result.ExitCode, result.Output, issues, args);
    }

    private async Task<PublishManifest> BuildManifestAsync(
        PublishRequest request, DeploymentMode mode, string? fallbackReason, ProjectFacts facts, Attempt attempt, CancellationToken ct)
    {
        var artifacts = ArtifactInventory.Scan(request.OutputDirectory, facts.AssemblyName);
        var summary = SizeSummary.From(artifacts);
        var target = request.Target;

        var manifest = new PublishManifest
        {
            ApplicationName = facts.AssemblyName,
            ApplicationVersion = facts.Version,
            CureVersion = ProductInfo.Version,
            SdkVersion = await EnvironmentProbe.SdkVersionAsync(ct).ConfigureAwait(false),
            TargetFramework = facts.TargetFramework,
            RuntimeIdentifier = target.Rid,
            Os = target.Os,
            Architecture = target.Architecture,
            Libc = target.Libc,
            TargetSupport = target.Support.ToString().ToLowerInvariant(),
            BuildHost = _host.Rid,
            RequestedDeploymentMode = Names.Of(request.Mode),
            DeploymentMode = Names.Of(mode),
            FallbackReason = fallbackReason,
            RequiresInstalledDotnetRuntime = mode == DeploymentMode.FrameworkDependent,
            RequiresCoreClr = mode != DeploymentMode.NativeAot,
            RequiresJit = mode != DeploymentMode.NativeAot,
            NativeAot = mode == DeploymentMode.NativeAot,
            SelfContained = mode == DeploymentMode.NativeAot ? null : mode == DeploymentMode.SelfContained,
            ReadyToRun = request.ReadyToRun && mode != DeploymentMode.NativeAot,
            SingleFile = request.Package == PackageShape.SingleFile && mode != DeploymentMode.NativeAot,
            Trimming = PublishPlanner.DescribeTrimming(request, mode),
            InvariantGlobalization = request.InvariantGlobalization,
            OptimizationPolicy = Names.Of(request.Optimization),
            QualityProfile = Names.Of(request.Quality),
            PackageShape = Names.Of(request.Package),
            MainExecutableBytes = summary.MainExecutable,
            TotalBytes = summary.Total,
            PublishArguments = attempt.Arguments.ToList(),
            CreatedAtUtc = DateTime.UtcNow.ToString("O"),
        };

        foreach (var a in artifacts)
            manifest.Artifacts.Add(new ManifestArtifact { Path = a.Path, Bytes = a.Size, Category = a.Category.ToString(), Sha256 = a.Sha256 });
        foreach (var i in attempt.Issues)
            manifest.CompatibilityWarnings.Add(new ManifestIssue { Code = i.Code, Message = i.Message, Origin = i.Origin });

        // Asumsi ABI: dibedakan mana yang terukur dan mana yang hanya dideklarasikan.
        if (target.Os == "linux")
        {
            manifest.AbiAssumptions.Add($"libc: {target.Libc} (dideklarasikan oleh RID)");
            if (mode != DeploymentMode.FrameworkDependent && _host.Os == "linux")
            {
                var glibc = await EnvironmentProbe.GlibcVersionAsync(viaWsl: false).ConfigureAwait(false);
                if (glibc is not null && target.Libc == "glibc" && mode == DeploymentMode.NativeAot)
                    manifest.AbiAssumptions.Add($"glibc >= {glibc} (terukur: versi host build; biner native terikat pada versi ini atau lebih baru)");
            }
            manifest.ExternalAssumptions.Add("Fasilitas OS tetap dibutuhkan: DNS, penyimpanan sertifikat TLS, data zona waktu (dideklarasikan).");
            if (mode != DeploymentMode.FrameworkDependent) manifest.ExternalAssumptions.Add(OpenSslAssumption);
            if (!request.InvariantGlobalization)
                manifest.ExternalAssumptions.Add(IcuAssumption);
        }
        else if (target.Os == "win")
        {
            manifest.AbiAssumptions.Add("Windows x64/arm64 yang didukung .NET terpasang; tidak ada pemeriksaan versi minimum oleh tool (dideklarasikan).");
        }

        if (mode == DeploymentMode.FrameworkDependent)
            manifest.ExternalAssumptions.Add($".NET Runtime yang cocok dengan {facts.TargetFramework} HARUS terpasang di target.");

        var mainExe = artifacts.FirstOrDefault(a => a.Category == ArtifactCategory.MainExecutable);
        if (mainExe is not null)
        {
            var deps = await NativeDependencyInspector.InspectAsync(Path.Combine(request.OutputDirectory, mainExe.Path), target, _host).ConfigureAwait(false);
            manifest.NativeDependencyDiscovery = deps.Discovery;
            manifest.NativeDependencies = deps.Libraries;
        }

        if (request.Package == PackageShape.Container)
        {
            var info = ContainerFile.Describe(target, mode);
            var dockerfile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(request.OutputDirectory))!, facts.AssemblyName + ".Dockerfile");
            File.WriteAllText(dockerfile, ContainerFile.Render(info, facts.AssemblyName, mode));
            info.Dockerfile = dockerfile;
            if (request.BuildContainerImage)
            {
                var tag = $"{facts.AssemblyName.ToLowerInvariant()}:{facts.Version}";
                var build = await ProcessRunner.RunAsync("docker", new[] { "build", "-f", dockerfile, "-t", tag, request.OutputDirectory },
                    onLine: l => _console.Detail(l), cancellationToken: ct).ConfigureAwait(false);
                if (build.ExitCode == 0)
                {
                    info.ImageTag = tag;
                    var inspect = await ProcessRunner.RunAsync("docker", new[] { "image", "inspect", "-f", "{{.Size}}", tag }, cancellationToken: ct).ConfigureAwait(false);
                    if (inspect.ExitCode == 0 && inspect.Output.Count > 0 && long.TryParse(inspect.Output[0].Trim(), out var size)) info.ImageBytes = size;
                }
                else
                {
                    _console.Warn("Image container tidak terbangun (docker tidak tersedia atau build gagal); Dockerfile tetap ditulis, ukuran image tidak diukur.");
                }
            }
            manifest.Container = info;
        }

        return manifest;
    }

    private void PrintReport(PublishRequest request, PublishManifest manifest)
    {
        var files = manifest.Artifacts.Select(a => new ArtifactFile(a.Path, a.Bytes, Enum.Parse<ArtifactCategory>(a.Category), a.Sha256));
        var summary = SizeSummary.From(files);
        var baselinePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(request.OutputDirectory))!, ProductInfo.SizeBaselineFileName);
        var baseline = SizeReport.LoadBaseline(baselinePath);

        var warnings = new List<string>();
        if (manifest.FallbackReason is not null) warnings.Add("Fallback dari NativeAOT: " + manifest.FallbackReason);
        foreach (var w in manifest.CompatibilityWarnings) warnings.Add($"{w.Code}: {w.Message}");
        if (manifest.ReadyToRun) warnings.Add("ReadyToRun menambah ukuran artefak dan waktu publish dibanding keluaran non-R2R; bandingkan dengan baseline tanpa --ready-to-run (SIZE-009).");
        if (manifest.NativeDependencyDiscovery == "not-available") warnings.Add("Dependensi pustaka native tidak bisa ditemukan otomatis di host ini.");
        if (manifest.ExternalAssumptions.Contains(IcuAssumption)) warnings.Add("Dependensi OS: " + IcuAssumption);
        if (manifest.ExternalAssumptions.Contains(OpenSslAssumption)) warnings.Add("Dependensi OS: " + OpenSslAssumption);
        if (manifest.SingleFile) warnings.Add("Single-file: aktif. Satu berkas bukan berarti tanpa dependensi eksternal: pustaka OS native dan berkas di samping executable tetap dibutuhkan (DEP-011).");
        if (manifest.Container is { } c)
            warnings.Add($"Kemasan container: base image {c.BaseImage}; .NET Runtime di dalam image: {(c.IncludesDotnetRuntime ? "ya" : "tidak")}; "
                + (c.ImageBytes is long bytes ? $"ukuran image terukur {SizeReport.FormatBytes(bytes)}." : "image TIDAK dibangun, ukurannya tidak terukur (pakai --build-image dengan Docker aktif)."));
        if (manifest.RequiresInstalledDotnetRuntime) warnings.Add("Target HARUS memasang .NET Runtime yang cocok; ini bukan artefak untuk mesin bersih.");

        string runtimeNote = manifest.DeploymentMode switch
        {
            "native-aot" => "tanpa .NET Runtime/CoreCLR/JIT; dependensi OS native bisa tetap ada",
            "self-contained" => "CoreCLR + JIT dibundel; tidak perlu memasang .NET Runtime",
            _ => "butuh .NET Runtime terpasang di target",
        };

        _console.Plain("");
        _console.Plain(SizeReport.Render(new SizeReportInput(
            manifest.ApplicationName, manifest.RuntimeIdentifier, manifest.DeploymentMode, runtimeNote, summary,
            manifest.ReadyToRun,
            manifest.SelfContained switch { null => "not applicable (NativeAOT)", true => "yes", false => "no" },
            manifest.NativeAot, manifest.Trimming, manifest.OptimizationPolicy, warnings, baseline, manifest.Container?.ImageBytes)));

        if (request.SaveBaseline)
        {
            SizeReport.SaveBaseline(baselinePath, new SizeBaseline
            {
                RuntimeIdentifier = manifest.RuntimeIdentifier,
                DeploymentMode = manifest.DeploymentMode,
                TotalBytes = summary.Total,
                MainExecutableBytes = summary.MainExecutable,
                RecordedAtUtc = manifest.CreatedAtUtc,
            });
            _console.Info($"Baseline ukuran disimpan: {baselinePath}");
        }
    }
}
