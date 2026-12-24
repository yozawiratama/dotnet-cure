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
                _console.Warn(L.T($"Output folder '{final}' holds files that {ProductInfo.CommandName} did not produce; the old files are kept and will be counted in the size report.", $"Folder keluaran '{final}' berisi berkas yang bukan hasil {ProductInfo.CommandName}; berkas lama tidak dihapus dan akan ikut terhitung di laporan ukuran."));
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
            _console.Error(L.T($"Project file not found: {request.ProjectPath}", $"Berkas proyek tidak ditemukan: {request.ProjectPath}"), L.T("pass --project <path to .csproj> or run from the project folder.", "berikan --project <jalur .csproj> atau jalankan dari folder proyek."));
            return new PublishOutcome(ExitCodes.Usage, null, null);
        }

        if (request.Target.Support == TargetSupport.Unvalidated)
            _console.Warn(L.T($"Target {request.Target.Rid} has not been validated by {ProductInfo.ProductName}; the support matrix makes no promise about the result.", $"Target {request.Target.Rid} belum divalidasi oleh {ProductInfo.ProductName}; hasil tidak dijamin oleh matriks dukungan."));
        else if (request.Target.Support == TargetSupport.Candidate)
            _console.Warn(L.T($"Target {request.Target.Rid} is a candidate: its toolchain and native dependencies are not fully validated.", $"Target {request.Target.Rid} berstatus kandidat: toolchain dan dependensi native belum tervalidasi penuh."));

        if (request.Package == PackageShape.Container && request.Target.Os != "linux")
        {
            _console.Error(L.T("Container packaging in 0.1 is for linux targets only.", "Kemasan container di 0.1 hanya untuk target linux."), L.T("choose --target linux-x64 / linux-arm64 / linux-musl-x64.", "pilih --target linux-x64 / linux-arm64 / linux-musl-x64."));
            return new PublishOutcome(ExitCodes.UnsupportedTarget, null, null);
        }
        if (request.ReadyToRun && request.Mode == DeploymentMode.NativeAot)
            _console.Warn(L.T("--ready-to-run ignored: ReadyToRun is a CoreCLR optimisation, not part of NativeAOT.", "--ready-to-run diabaikan: ReadyToRun adalah optimasi CoreCLR, bukan bagian dari NativeAOT."));

        var facts = await EnvironmentProbe.ReadProjectAsync(request.ProjectPath, ct).ConfigureAwait(false);
        if (facts is null)
        {
            _console.Error(L.T("Could not read the project properties through 'dotnet msbuild'.", "Tidak bisa membaca properti proyek lewat 'dotnet msbuild'."), L.T($"run '{ProductInfo.CommandName} doctor' to check the SDK.", $"jalankan '{ProductInfo.CommandName} doctor' untuk memeriksa SDK."));
            return new PublishOutcome(ExitCodes.BuildFailed, null, null);
        }

        var mode = request.Mode;
        string? fallbackReason = null;

        if (mode == DeploymentMode.NativeAot)
        {
            var check = NativeToolchain.Check(_host, request.Target, request.Cross);
            foreach (var w in check.Warnings) _console.Warn(w);
            if (!check.Ok)
            {
                if (request.AllowFallback == DeploymentMode.SelfContained)
                {
                    fallbackReason = check.Error;
                    AnnounceFallback(fallbackReason!);
                    mode = DeploymentMode.SelfContained;
                    request = PublishPlanner.ForFallback(request, Array.Empty<CompatibilityIssue>());
                    staged = request with { OutputDirectory = staging };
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
                _console.Error(L.T("The SDK refused to compile NativeAOT across operating systems.", "SDK menolak kompilasi NativeAOT lintas OS."), L.T("publish on a host with the same OS as the target.", "publish di host dengan OS yang sama dengan target."));
                return new PublishOutcome(ExitCodes.UnsupportedTarget, null, null);
            }
            if (attempt.ExitCode != 0 && attempt.Issues.Count == 0 && AotWarningParser.LooksLikeMissingToolchain(attempt.Output))
            {
                _console.Error(L.T("The native toolchain for NativeAOT was not found on this host.", "Toolchain native untuk NativeAOT tidak ditemukan di host ini."),
                    _host.Os == "win"
                        ? L.T("install the 'Desktop development with C++' workload in the Visual Studio Installer.", "pasang workload 'Desktop development with C++' di Visual Studio Installer.")
                        : _host.Os == "osx"
                            ? L.T("install the Xcode command line tools (xcode-select --install).", "pasang Xcode command line tools (xcode-select --install).")
                            : L.T("install clang and zlib1g-dev (Debian/Ubuntu: apt install clang zlib1g-dev).", "pasang clang dan zlib1g-dev (Debian/Ubuntu: apt install clang zlib1g-dev)."));
                return new PublishOutcome(ExitCodes.MissingToolchain, null, null);
            }
            // Error kompilasi biasa bisa muncul bersama peringatan IL dari analyzer. Itu build yang
            // rusak, bukan ketidakcocokan AOT, dan fallback tidak akan menolongnya.
            if (attempt.Issues.Count == 0 || attempt.ExitCode != 0 && AotWarningParser.HasNonAotErrors(attempt.Output))
            {
                if (ReportUnusedCode(attempt)) return new PublishOutcome(ExitCodes.BuildFailed, null, null);
                _console.Error(L.T("The application build failed before AOT analysis finished (this is not an AOT compatibility problem).", "Build aplikasi gagal sebelum analisis AOT selesai (bukan masalah kompatibilitas AOT)."),
                    L.T("fix the compile errors above; rerun with --verbose to see the SDK command used.", "perbaiki error kompilasi di atas; jalankan ulang dengan --verbose untuk perintah SDK yang dipakai."));
                return new PublishOutcome(ExitCodes.BuildFailed, null, null);
            }

            _console.Error(L.T($"The application is not NativeAOT-compatible yet: {attempt.Issues.Count} blocker(s).", $"Aplikasi belum kompatibel dengan NativeAOT: {attempt.Issues.Count} penghalang."));
            foreach (var issue in attempt.Issues)
                _console.Plain($"  {issue.Code}: {issue.Message}" + (issue.Origin.Length > 0 ? L.T("\n      at ", "\n      di ") + issue.Origin : ""));

            if (request.AllowFallback != DeploymentMode.SelfContained)
            {
                _console.Plain("");
                _console.Plain(L.T("No artifact was declared valid; the mode was NOT lowered automatically.", "Tidak ada artefak yang dinyatakan sah; mode TIDAK diturunkan secara otomatis."));
                _console.Plain(L.T("Options:", "Pilihan:"));
                _console.Plain(L.T("  1. Fix or replace the code or dependency named above.", "  1. Perbaiki atau ganti kode/dependensi yang disebut di atas."));
                _console.Plain(L.T("  2. Accept the fallback explicitly: ", "  2. Terima fallback secara eksplisit: ") + $"{ProductInfo.CommandName} publish --target {request.Target.Rid} --mode native --allow-fallback self-contained");
                _console.Plain(L.T("  3. Choose the compatibility mode: ", "  3. Pilih mode kompatibilitas: ") + $"{ProductInfo.CommandName} publish --target {request.Target.Rid} --mode self-contained{PublishPlanner.SwitchesWithout(attempt.Issues)}");
                return new PublishOutcome(ExitCodes.AotIncompatible, null, null);
            }

            fallbackReason = $"NativeAOT not compatible: {string.Join(", ", attempt.Issues.Select(i => i.Code).Distinct())} ({attempt.Issues.Count} blocker(s)).";
            AnnounceFallback(fallbackReason);
            mode = DeploymentMode.SelfContained;
            request = PublishPlanner.ForFallback(request, attempt.Issues);
            staged = request with { OutputDirectory = staging };
            if (!request.Trim)
                _console.Plain(L.T("  trimming: off, because the code above would break when trimmed; the program is larger.", "  trimming: mati, karena kode di atas akan rusak bila di-trim; programnya lebih besar."));
            DeleteDirectory(staging);
            attempt = await PublishOnceAsync(staged, mode, ct).ConfigureAwait(false);
        }

        if (attempt.ExitCode != 0)
        {
            if (ReportUnusedCode(attempt)) return new PublishOutcome(ExitCodes.BuildFailed, null, null);
            _console.Error(L.T($"'dotnet publish' failed with code {attempt.ExitCode}.", $"'dotnet publish' gagal dengan kode {attempt.ExitCode}."), L.T("check the build errors above; --verbose shows the full SDK command.", "periksa error build di atas; --verbose menampilkan perintah SDK lengkap."));
            return new PublishOutcome(ExitCodes.BuildFailed, null, null);
        }

        if (mode == DeploymentMode.SelfContained && PublishPlanner.SelfContainedBlockers(request, attempt.Issues) is { Count: > 0 } blockers)
        {
            _console.Error(L.T($"The small self-contained build would break this application: {blockers.Count} blocker(s).", $"Build self-contained yang kecil akan merusak aplikasi ini: {blockers.Count} penghalang."));
            foreach (var issue in blockers)
                _console.Plain($"  {issue.Code}: {issue.Message}" + (issue.Origin.Length > 0 ? L.T("\n      at ", "\n      di ") + issue.Origin : ""));
            _console.Plain("");
            _console.Plain(L.T("No artifact was declared valid; nothing was switched off automatically.", "Tidak ada artefak yang dinyatakan sah; tidak ada yang dimatikan otomatis."));
            _console.Plain(L.T("Options:", "Pilihan:"));
            _console.Plain(L.T("  1. Fix or replace the code or dependency named above.", "  1. Perbaiki atau ganti kode/dependensi yang disebut di atas."));
            _console.Plain(L.T("  2. Accept a larger program: ", "  2. Terima program yang lebih besar: ") + $"{ProductInfo.CommandName} publish --target {request.Target.Rid} --mode self-contained{PublishPlanner.SwitchesWithout(blockers)}");
            return new PublishOutcome(ExitCodes.AotIncompatible, null, null);
        }

        Promote(staging, request.OutputDirectory);

        var manifest = await BuildManifestAsync(request, mode, fallbackReason, facts, attempt, ct).ConfigureAwait(false);
        var manifestPath = Path.Combine(request.OutputDirectory, ProductInfo.ManifestFileName);
        ManifestStore.Save(manifestPath, manifest);

        PrintReport(request, manifest);
        _console.Info($"Manifest: {manifestPath}");
        _console.Info(L.T("The clean-environment test has not been run. Run: ", "Uji di lingkungan bersih belum dijalankan. Jalankan: ") + $"{ProductInfo.CommandName} smoke --publish-dir \"{request.OutputDirectory}\"");
        return new PublishOutcome(ExitCodes.Ok, manifest, manifestPath);
    }

    /// <summary>Unused code is refused here (production and strict); say that instead of "the build failed".</summary>
    private bool ReportUnusedCode(Attempt attempt)
    {
        if (AotWarningParser.OnlyUnusedCodeErrors(attempt.Output) is not { } places) return false;
        _console.Error(L.T($"The code has {places} unused part(s), named above; a publish refuses them.", $"Ada {places} bagian kode yang tidak terpakai, disebut di atas; publish menolaknya."),
            L.T("remove them. To drop a result on purpose write '_ = Call();'. To allow a rule, set its severity in .editorconfig, for example: dotnet_diagnostic.IDE0051.severity = warning",
                "hapus. Untuk membuang hasil dengan sengaja tulis '_ = Panggil();'. Untuk mengizinkan satu aturan, atur di .editorconfig, misalnya: dotnet_diagnostic.IDE0051.severity = warning"));
        return true;
    }

    private void AnnounceFallback(string reason)
    {
        _console.Warn(L.T("EXPLICIT FALLBACK to self-contained CoreCLR (requested through --allow-fallback).", "FALLBACK EKSPLISIT ke self-contained CoreCLR (diminta lewat --allow-fallback)."));
        _console.Plain(L.T("  reason:   ", "  alasan:   ") + reason);
        _console.Plain(L.T("  runtime:  CoreCLR and the JIT are bundled; the target still needs no .NET Runtime installed.", "  runtime:  CoreCLR dan JIT ikut dibundel; target tetap tidak perlu memasang .NET Runtime."));
        _console.Plain(L.T("  impact:   a larger artifact and a slower start than NativeAOT; the real numbers are in the size report.", "  dampak:   artefak lebih besar dan start lebih lambat dibanding NativeAOT; angka nyata ada di laporan ukuran."));
    }


    /// <summary>
    /// Terbukti 2026-12-20: biner NativeAOT linux-arm64 berhenti saat start di lingkungan tanpa
    /// libicu. ICU dimuat saat jalan (dlopen), jadi tidak muncul di daftar ldd.
    /// </summary>
    internal const string IcuAssumption =
        "libicu MUST be present on the target: without it the application stops at startup. ICU is loaded at run time, so it does not show up in the ldd dependency list. "
        + "The requirement goes away with --invariant-globalization (culture and sorting behaviour change; opt-in).";

    /// <summary>
    /// Terbukti 2026-12-20: API acuan linux-arm64 berhenti dengan "No usable version of libssl was
    /// found" saat menghitung SHA-256 di lingkungan tanpa OpenSSL. Juga dimuat saat jalan.
    /// </summary>
    internal const string OpenSslAssumption =
        "OpenSSL (libssl) MUST be present on the target when the application uses cryptography, hashing, HTTPS, or TLS: without it the process stops at first use. "
        + "It is loaded at run time, so it does not show up in the ldd dependency list.";

    private bool IsCross(PublishRequest request, DeploymentMode mode) =>
        request.Cross && mode == DeploymentMode.NativeAot && _host.Os != request.Target.Os;

    private sealed record Attempt(int ExitCode, IReadOnlyList<string> Output, IReadOnlyList<CompatibilityIssue> Issues, IReadOnlyList<string> Arguments);

    private async Task<Attempt> PublishOnceAsync(PublishRequest request, DeploymentMode mode, CancellationToken ct)
    {
        var args = PublishPlanner.BuildArguments(request, mode).ToList();
        // Properti yang ditulis pengguna menang atas tebakan toolchain.
        if (!args.Any(a => a.StartsWith("-p:ObjCopyName=", StringComparison.OrdinalIgnoreCase)))
            args.AddRange(NativeToolchain.CrossArchitectureArguments(_host, request.Target, mode));
        var environment = NativeToolchain.BuildEnvironment(_host, mode);
        if (IsCross(request, mode))
        {
            var targets = CrossToolchain.WriteTargets(_host, request.ProjectPath);
            args.Add("-p:CustomAfterMicrosoftCommonTargets=" + targets);
            // Stripping needs an objcopy for the target, which the toolchain does not bring.
            if (!args.Any(a => a.StartsWith("-p:StripSymbols=", StringComparison.OrdinalIgnoreCase))) args.Add("-p:StripSymbols=false");
            _console.Info(L.T("Restoring the cross-OS link toolchain from NuGet ...", "Memulihkan toolchain link lintas OS dari NuGet ..."));
            var restore = await ProcessRunner.RunAsync("dotnet", new[]
            {
                "restore", request.ProjectPath, "-r", request.Target.Rid, "--nologo",
                "-p:PublishAot=true", "-p:CustomAfterMicrosoftCommonTargets=" + targets,
            }, cancellationToken: ct).ConfigureAwait(false);
            var zig = restore.ExitCode == 0 ? CrossToolchain.FindZigDirectory(_host) : null;
            if (zig is null)
            {
                foreach (var line in restore.Output.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))) _console.Plain("  " + line);
                _console.Error(L.T($"The cross-OS toolchain ({CrossToolchain.Describe(_host)}) could not be restored.", $"Toolchain lintas OS ({CrossToolchain.Describe(_host)}) tidak bisa dipulihkan."),
                    L.T("check the connection to nuget.org, or publish on a host with the same OS as the target.", "periksa koneksi ke nuget.org, atau publish di host dengan OS yang sama dengan target."));
                return new Attempt(restore.ExitCode == 0 ? 1 : restore.ExitCode, restore.Output, Array.Empty<CompatibilityIssue>(), args);
            }
            var basePath = environment is not null && environment.TryGetValue("PATH", out var p) && p is not null
                ? p : Environment.GetEnvironmentVariable("PATH") ?? "";
            environment = new Dictionary<string, string?> { ["PATH"] = zig + Path.PathSeparator + basePath };
        }
        // Gerbang kompatibilitas bergantung pada peringatan IL. Build inkremental melewati
        // kompilasi dan ikut menelan peringatan itu, jadi folder antara per-RID dibuang dulu.
        var intermediate = await EnvironmentProbe.RidIntermediateDirectoryAsync(request.ProjectPath, request.Target.Rid, ct).ConfigureAwait(false);
        if (intermediate is not null) DeleteDirectory(intermediate);
        else if (mode != DeploymentMode.FrameworkDependent)
            _console.Warn(L.T("The per-RID intermediate folder could not be determined; AOT analysis may reuse an old build. Delete the obj folder when in doubt.", "Folder antara per-RID tidak bisa dipastikan; analisis AOT mungkin memakai hasil build lama. Hapus folder obj bila ragu."));
        _console.Info(L.T($"Publishing {Names.Of(mode)} for {request.Target.Rid} ...", $"Publish {Names.Of(mode)} untuk {request.Target.Rid} ..."));
        _console.Detail(ProcessRunner.Describe("dotnet", args));
        var result = await ProcessRunner.RunAsync("dotnet", args, onLine: line =>
        {
            // CLI-003: keluaran build yang bermakna tetap terlihat.
            if (_console.Verbose || line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("warning", StringComparison.OrdinalIgnoreCase))
                _console.Plain("  " + line);
        }, environment: environment, cancellationToken: ct).ConfigureAwait(false);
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
            Compressed = request.Package == PackageShape.SingleFile && request.Compress && mode == DeploymentMode.SelfContained,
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
            manifest.AbiAssumptions.Add($"libc: {target.Libc} (declared by the RID)");
            if (IsCross(request, mode))
            {
                manifest.CrossToolchain = CrossToolchain.Describe(_host);
                manifest.AbiAssumptions.Add("glibc baseline: chosen by the cross-OS link toolchain, not measured on this host (declared).");
                manifest.ExternalAssumptions.Add("Linked across operating systems (experimental): symbols are not stripped, so the executable is larger than a build made on the target OS.");
            }
            if (mode != DeploymentMode.FrameworkDependent && _host.Os == "linux")
            {
                var glibc = await EnvironmentProbe.GlibcVersionAsync(viaWsl: false).ConfigureAwait(false);
                if (glibc is not null && target.Libc == "glibc" && mode == DeploymentMode.NativeAot)
                    manifest.AbiAssumptions.Add($"glibc >= {glibc} (measured: the build host's version; the native binary is bound to this version or newer)");
            }
            manifest.ExternalAssumptions.Add("OS facilities are still required: DNS, the TLS certificate store, time zone data (declared).");
            if (mode != DeploymentMode.FrameworkDependent) manifest.ExternalAssumptions.Add(OpenSslAssumption);
            if (!request.InvariantGlobalization)
                manifest.ExternalAssumptions.Add(IcuAssumption);
        }
        else if (target.Os == "win")
        {
            manifest.AbiAssumptions.Add("A Windows x64/arm64 release supported by .NET is installed; the tool does not check a minimum version (declared).");
        }

        if (mode == DeploymentMode.FrameworkDependent)
            manifest.ExternalAssumptions.Add($"A .NET Runtime matching {facts.TargetFramework} MUST be installed on the target.");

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
                    _console.Warn(L.T("The container image was not built (docker unavailable or the build failed); the Dockerfile is still written, the image size is not measured.", "Image container tidak terbangun (docker tidak tersedia atau build gagal); Dockerfile tetap ditulis, ukuran image tidak diukur."));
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
        if (manifest.FallbackReason is not null) warnings.Add(L.T("Fallback from NativeAOT: ", "Fallback dari NativeAOT: ") + manifest.FallbackReason);
        foreach (var w in manifest.CompatibilityWarnings) warnings.Add($"{w.Code}: {w.Message}");
        if (manifest.ReadyToRun) warnings.Add(L.T("ReadyToRun adds artifact size and publish time compared with non-R2R output; compare against a baseline without --ready-to-run (SIZE-009).", "ReadyToRun menambah ukuran artefak dan waktu publish dibanding keluaran non-R2R; bandingkan dengan baseline tanpa --ready-to-run (SIZE-009)."));
        if (manifest.NativeDependencyDiscovery == "not-available") warnings.Add(L.T("Native library dependencies could not be discovered automatically on this host.", "Dependensi pustaka native tidak bisa ditemukan otomatis di host ini."));
        if (manifest.ExternalAssumptions.Contains(IcuAssumption)) warnings.Add(L.T("OS dependency: ", "Dependensi OS: ") + IcuAssumption);
        if (manifest.ExternalAssumptions.Contains(OpenSslAssumption)) warnings.Add(L.T("OS dependency: ", "Dependensi OS: ") + OpenSslAssumption);
        if (manifest.SingleFile) warnings.Add(L.T("Single-file: on. One file does not mean no external dependencies: native OS libraries and files next to the executable are still required (DEP-011).", "Single-file: aktif. Satu berkas bukan berarti tanpa dependensi eksternal: pustaka OS native dan berkas di samping executable tetap dibutuhkan (DEP-011)."));
        if (manifest.Container is { } c)
            warnings.Add(L.T($"Container packaging: base image {c.BaseImage}; .NET Runtime inside the image: {(c.IncludesDotnetRuntime ? "yes" : "no")}; ", $"Kemasan container: base image {c.BaseImage}; .NET Runtime di dalam image: {(c.IncludesDotnetRuntime ? "ya" : "tidak")}; ")
                + (c.ImageBytes is long bytes
                    ? L.T($"measured image size {SizeReport.FormatBytes(bytes)}.", $"ukuran image terukur {SizeReport.FormatBytes(bytes)}.")
                    : L.T("the image was NOT built, so its size is not measured (use --build-image with Docker running).", "image TIDAK dibangun, ukurannya tidak terukur (pakai --build-image dengan Docker aktif).")));
        if (manifest.RequiresInstalledDotnetRuntime) warnings.Add(L.T("The target MUST have a matching .NET Runtime installed; this is not an artifact for a clean machine.", "Target HARUS memasang .NET Runtime yang cocok; ini bukan artefak untuk mesin bersih."));

        string runtimeNote = manifest.DeploymentMode switch
        {
            "native-aot" => L.T("no .NET Runtime/CoreCLR/JIT; native OS dependencies may remain", "tanpa .NET Runtime/CoreCLR/JIT; dependensi OS native bisa tetap ada"),
            "self-contained" => L.T("CoreCLR + JIT bundled; no .NET Runtime needs to be installed", "CoreCLR + JIT dibundel; tidak perlu memasang .NET Runtime"),
            _ => L.T("needs a .NET Runtime installed on the target", "butuh .NET Runtime terpasang di target"),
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
            _console.Info(L.T($"Size baseline saved: {baselinePath}", $"Baseline ukuran disimpan: {baselinePath}"));
        }
    }
}
