using Cure.Core;
using Cure.Publish;

namespace Cure.Cli;

public static class PublishCommand
{
    private static readonly string[] ValueOptions =
        { "target", "profile", "mode", "quality", "opt", "package", "allow-fallback", "project", "output" };
    private static readonly string[] FlagOptions =
        { "ready-to-run", "trim", "invariant-globalization", "build-image", "save-baseline", "cross" };

    /// <summary>Menyusun permintaan publish dari argumen. Dipisah agar bisa diuji tanpa menjalankan SDK.</summary>
    public static PublishRequest? BuildRequest(IReadOnlyList<string> args, CureConsole console, string? projectOverride = null)
    {
        var reader = CliApp.ParseOrReport(args, ValueOptions, FlagOptions, forwardUnknown: false, console, "publish");
        if (reader is null) return null;
        if (reader.Positionals.Count > 0)
        {
            console.Error(L.T($"Unexpected argument: {reader.Positionals[0]}", $"Argumen tak terduga: {reader.Positionals[0]}"),
                L.T("options start with --; see 'cure publish --help'.", "opsi ditulis dengan awalan --; lihat 'cure publish --help'."));
            return null;
        }

        var rid = reader.Value("target");
        if (rid is null)
        {
            // PUB-001: target tidak pernah ditebak dari host build.
            console.Error(L.T("--target is required; the deployment target is never inferred from the build machine.", "--target wajib diisi; target deployment tidak disimpulkan dari mesin build."),
                L.T($"example: {ProductInfo.CommandName} publish --target linux-x64 (this host: {HostInfo.Current.Rid}).", $"contoh: {ProductInfo.CommandName} publish --target linux-x64 (host ini: {HostInfo.Current.Rid})."));
            return null;
        }
        if (!TargetInfo.TryParse(rid, out var target, out var targetError))
        {
            console.Error(targetError!, L.T("see the RID list in 'cure publish --help'.", "lihat daftar RID di 'cure publish --help'."));
            return null;
        }

        DeploymentMode mode = DeploymentMode.NativeAot;
        QualityProfile quality = QualityProfile.Production;
        OptimizationPolicy opt = OptimizationPolicy.Balanced;
        PackageShape package = PackageShape.Directory;

        var profile = reader.Value("profile");
        if (profile is not null)
        {
            if (!ProfileResolver.TryResolve(profile, out var selection, out var profileError))
            {
                console.Error(profileError!);
                return null;
            }
            foreach (var note in selection!.Notes) console.Warn(note);
            mode = selection.Mode ?? mode;
            quality = selection.Quality ?? quality;
            opt = selection.Optimization ?? opt;
            package = selection.Package ?? package;
        }

        if (reader.Value("mode") is { } modeText && !Names.TryParseMode(modeText, out mode))
        {
            console.Error(L.T($"Unknown --mode '{modeText}'.", $"--mode '{modeText}' tidak dikenal."), L.T("choose: native, self-contained, framework-dependent.", "pilih: native, self-contained, framework-dependent."));
            return null;
        }
        if (reader.Value("quality") is { } qualityText && !Enum.TryParse(qualityText, ignoreCase: true, out quality))
        {
            console.Error(L.T($"Unknown --quality '{qualityText}'.", $"--quality '{qualityText}' tidak dikenal."), L.T("choose: dev, production, strict.", "pilih: dev, production, strict."));
            return null;
        }
        if (reader.Value("opt") is { } optText && !Enum.TryParse(optText, ignoreCase: true, out opt))
        {
            console.Error(L.T($"Unknown --opt '{optText}'.", $"--opt '{optText}' tidak dikenal."), L.T("choose: size, balanced, speed.", "pilih: size, balanced, speed."));
            return null;
        }
        if (reader.Value("package") is { } packageText && !Names.TryParsePackage(packageText, out package))
        {
            console.Error(L.T($"Unknown --package '{packageText}'.", $"--package '{packageText}' tidak dikenal."), L.T("choose: dir, single-file, container.", "pilih: dir, single-file, container."));
            return null;
        }

        DeploymentMode? fallback = null;
        if (reader.Value("allow-fallback") is { } fallbackText)
        {
            if (!Names.TryParseMode(fallbackText, out var fb) || fb != DeploymentMode.SelfContained)
            {
                // DEP-009: framework-dependent tidak pernah menjadi fallback otomatis.
                console.Error(L.T($"--allow-fallback '{fallbackText}' is not allowed.", $"--allow-fallback '{fallbackText}' tidak diizinkan."),
                    L.T("the only valid fallback is 'self-contained'.", "satu-satunya fallback yang sah adalah 'self-contained'."));
                return null;
            }
            fallback = fb;
        }

        var project = projectOverride ?? CliApp.FindProject(reader.Value("project"), console);
        if (project is null) return null;

        var output = reader.Value("output")
            ?? Path.Combine(Path.GetDirectoryName(project)!, "artifacts", "publish", target!.Rid, Names.Of(mode));

        return new PublishRequest
        {
            ProjectPath = project,
            Target = target!,
            OutputDirectory = Path.GetFullPath(output),
            Mode = mode,
            Quality = quality,
            Optimization = opt,
            Package = package,
            ReadyToRun = reader.Flag("ready-to-run"),
            Trim = reader.Flag("trim"),
            InvariantGlobalization = reader.Flag("invariant-globalization"),
            AllowFallback = fallback,
            Cross = reader.Flag("cross"),
            BuildContainerImage = reader.Flag("build-image"),
            SaveBaseline = reader.Flag("save-baseline"),
            ProfileName = profile,
        };
    }

    public static async Task<int> RunAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var request = BuildRequest(args, console);
        if (request is null) return ExitCodes.Usage;
        var outcome = await new PublishRunner(console).RunAsync(request, ct).ConfigureAwait(false);
        return outcome.ExitCode;
    }

    public static async Task<int> SmokeAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "publish-dir", "timeout" }, Array.Empty<string>(), forwardUnknown: false, console, "smoke");
        if (reader is null) return ExitCodes.Usage;
        var dir = reader.Value("publish-dir");
        if (dir is null || !Directory.Exists(dir))
        {
            console.Error(L.T("--publish-dir is required and must point at a publish output folder.", "--publish-dir wajib diisi dan harus menunjuk folder hasil publish."),
                L.T("example: cure smoke --publish-dir artifacts/publish/linux-x64/native-aot", "contoh: cure smoke --publish-dir artifacts/publish/linux-x64/native-aot"));
            return ExitCodes.Usage;
        }
        int seconds = 30;
        if (reader.Value("timeout") is { } t && (!int.TryParse(t, out seconds) || seconds <= 0))
        {
            console.Error(L.T($"--timeout '{t}' is not a valid number of seconds.", $"--timeout '{t}' bukan bilangan detik yang sah."));
            return ExitCodes.Usage;
        }
        return await new CleanTargetSmoke(console).RunAsync(Path.GetFullPath(dir), TimeSpan.FromSeconds(seconds), reader.Passthrough, ct).ConfigureAwait(false);
    }
}
