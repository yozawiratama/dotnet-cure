using System.Text.RegularExpressions;
using Cure.Core;

namespace Cure.Cli;

/// <summary>Perintah yang mengorkestrasi SDK resmi tanpa menggantikannya.</summary>
public static partial class SdkCommands
{
    private static readonly string[] ProjectOption = { "project" };
    private static readonly string[] None = Array.Empty<string>();

    public static async Task<int> DevAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, ProjectOption, new[] { "plain" }, forwardUnknown: true, console, "dev");
        if (reader is null) return ExitCodes.Usage;
        var project = CliApp.FindProject(reader.Value("project"), console);
        if (project is null) return ExitCodes.Usage;
        bool live = console.Interactive && !reader.Flag("plain") && DevSession.IsWebProject(project);

        var sdkArgs = new List<string> { "run", "--project", project };
        sdkArgs.AddRange(SplitForward(reader, out var appArgs));
        if (appArgs.Count > 0 || reader.Positionals.Count > 0)
        {
            sdkArgs.Add("--");
            sdkArgs.AddRange(reader.Positionals);
            sdkArgs.AddRange(appArgs);
        }
        if (live)
        {
            console.Detail(ProcessRunner.Describe("dotnet", sdkArgs));
            async Task<int> RunAppAsync(Action<string> onLine, CancellationToken token)
            {
                var result = await ProcessRunner.RunAsync("dotnet", sdkArgs, onLine: onLine, cancellationToken: token, redirectInput: true).ConfigureAwait(false);
                if (!result.Started)
                    console.Error(L.T("The .NET SDK ('dotnet') was not found on PATH.", "SDK .NET ('dotnet') tidak ditemukan di PATH."));
                return result.ExitCode;
            }

            // A front end in web/ runs beside the application, started and stopped with it.
            string webDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(project))!, "web");
            DevSession.Launcher launcher = File.Exists(Path.Combine(webDir, "package.json"))
                ? (onLine, token) => DevSession.WithFrontEndAsync(RunAppAsync, (api, webLine, webToken) => FrontEnd.DevAsync(webDir, api, webLine, console, webToken), onLine, token)
                : RunAppAsync;

            Task<int> RunLiveAsync() => DevSession.RunAsync(
                Path.GetFileNameWithoutExtension(project),
                launcher,
                DevSession.ReadKeyAsync, url => DevSession.OpenBrowser(url, console), console, ct);

            // Ctrl+C at a terminal is a normal way to leave: the code says "interrupted", no error line.
            try { return await RunLiveAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 130; }
        }
        return await RunSdkAsync(sdkArgs, console, ct, L.T("The application exited with a non-zero code.", "Aplikasi berhenti dengan kode bukan nol."),
            L.T("read the error above; if the build failed, run 'cure build' for the details.", "baca pesan error di atas; bila build gagal, jalankan 'cure build' untuk rinciannya.")).ConfigureAwait(false);
    }

    public static async Task<int> BuildAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, ProjectOption, None, forwardUnknown: true, console, "build");
        if (reader is null) return ExitCodes.Usage;
        var sdkArgs = new List<string> { "build" };
        if (reader.Value("project") is { } p) sdkArgs.Add(p);
        else if (reader.Positionals.Count == 0 && DefaultSolution() is { } solution) sdkArgs.Add(solution);
        sdkArgs.AddRange(reader.Positionals);
        sdkArgs.AddRange(reader.Passthrough);
        return await RunSdkAsync(sdkArgs, console, ct, L.T("Build failed.", "Build gagal."), L.T("fix the compile errors shown above.", "perbaiki error kompilasi yang ditampilkan di atas.")).ConfigureAwait(false);
    }

    public static async Task<int> TestAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, ProjectOption, None, forwardUnknown: true, console, "test");
        if (reader is null) return ExitCodes.Usage;
        var sdkArgs = new List<string> { "test" };
        if (reader.Value("project") is { } p) sdkArgs.Add(p);
        else if (reader.Positionals.Count == 0 && DefaultSolution() is { } solution) sdkArgs.Add(solution);
        sdkArgs.AddRange(reader.Positionals);
        sdkArgs.AddRange(reader.Passthrough);
        return await RunSdkAsync(sdkArgs, console, ct, L.T("A test failed or the test project did not build.", "Ada tes yang gagal atau proyek tes tidak terbangun."),
            L.T("see the failing test names above; rerun a single test with --filter.", "lihat nama tes yang gagal di atas; jalankan ulang satu tes dengan --filter.")).ConfigureAwait(false);
    }

    public static async Task<int> BenchmarkAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, ProjectOption, None, forwardUnknown: true, console, "benchmark");
        if (reader is null) return ExitCodes.Usage;
        string? project = reader.Value("project");
        if (project is null)
        {
            var candidates = Directory.EnumerateFiles(Directory.GetCurrentDirectory(), "*Benchmarks*.csproj", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .ToList();
            if (candidates.Count != 1)
            {
                console.Error(L.T($"Found {candidates.Count} benchmark projects (*Benchmarks*.csproj).", $"Ditemukan {candidates.Count} proyek benchmark (*Benchmarks*.csproj)."),
                    L.T("name one with --project <csproj>.", "tentukan satu dengan --project <csproj>."));
                return ExitCodes.Usage;
            }
            project = candidates[0];
        }
        var sdkArgs = new List<string> { "run", "-c", "Release", "--project", project, "--" };
        sdkArgs.AddRange(reader.Positionals);
        sdkArgs.AddRange(reader.Passthrough);
        console.Info(L.T("Benchmark results only hold for this machine; record the CPU, RAM, OS, and SDK version when you report them.", "Hasil benchmark hanya sah untuk mesin ini; catat CPU, RAM, OS, dan versi SDK saat melaporkannya."));
        return await RunSdkAsync(sdkArgs, console, ct, L.T("The benchmark failed to run.", "Benchmark gagal dijalankan."), L.T("make sure the project builds in the Release configuration.", "pastikan proyek terbangun dalam konfigurasi Release.")).ConfigureAwait(false);
    }

    [GeneratedRegex(@"(?<sev>warning|error)\s+(?<code>[A-Z]+[0-9]+)\s*:")]
    private static partial Regex DiagnosticRegex();

    public static async Task<int> DiagnosticsAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, ProjectOption, None, forwardUnknown: true, console, "diagnostics");
        if (reader is null) return ExitCodes.Usage;

        var buildArgs = new List<string> { "build" };
        if (reader.Value("project") is { } p) buildArgs.Add(p);
        buildArgs.AddRange(new[] { "--no-incremental", "--nologo", "-p:CureQualityProfile=strict", "-p:TreatWarningsAsErrors=false" });
        buildArgs.AddRange(reader.Passthrough);
        console.Detail(ProcessRunner.Describe("dotnet", buildArgs));
        var build = await ProcessRunner.RunAsync("dotnet", buildArgs, onLine: l => console.Detail(l), cancellationToken: ct).ConfigureAwait(false);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var byCategory = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
        int errors = 0;
        foreach (var line in build.Output)
        {
            var m = DiagnosticRegex().Match(line);
            if (!m.Success || !seen.Add(line.Trim())) continue;
            if (m.Groups["sev"].Value == "error") errors++;
            var code = m.Groups["code"].Value;
            var category = Categorize(code);
            if (!byCategory.TryGetValue(category, out var codes)) byCategory[category] = codes = new SortedDictionary<string, int>(StringComparer.Ordinal);
            codes[code] = codes.GetValueOrDefault(code) + 1;
        }

        console.Plain(L.T("CURE DIAGNOSTICS (strict profile)", "CURE DIAGNOSTICS (profil strict)"));
        if (byCategory.Count == 0) console.Plain(L.T("  no findings.", "  tidak ada temuan."));
        foreach (var (category, codes) in byCategory)
        {
            console.Plain($"  {CategoryLabel(category)}:");
            foreach (var (code, count) in codes) console.Plain($"    {code} x{count}");
        }

        var auditArgs = new List<string> { "list" };
        if (reader.Value("project") is { } ap) auditArgs.Add(ap);
        auditArgs.AddRange(new[] { "package", "--vulnerable", "--include-transitive" });
        console.Detail(ProcessRunner.Describe("dotnet", auditArgs));
        var audit = await ProcessRunner.RunAsync("dotnet", auditArgs, cancellationToken: ct).ConfigureAwait(false);
        console.Plain(L.T("  dependency audit (dotnet list package --vulnerable):", "  audit dependensi (dotnet list package --vulnerable):"));
        foreach (var line in audit.Output.Where(l => l.Trim().Length > 0)) console.Plain("    " + line.Trim());

        if (build.ExitCode != 0 || errors > 0)
        {
            console.Error(L.T($"The strict build produced {errors} error(s).", $"Build strict menghasilkan {errors} error."),
                L.T("rerun with --verbose to see the full lines.", "jalankan ulang dengan --verbose untuk melihat baris lengkapnya."));
            return ExitCodes.BuildFailed;
        }
        return ExitCodes.Ok;
    }

    /// <summary>Kategori temuan dipisah: keamanan, kebenaran, kompatibilitas, performa (§6.5).</summary>
    public static string Categorize(string code)
    {
        if (code.StartsWith("NU19", StringComparison.Ordinal) || code.StartsWith("CA2", StringComparison.Ordinal) && code.CompareTo("CA2100") >= 0 && code.CompareTo("CA2200") < 0
            || code.StartsWith("CA3", StringComparison.Ordinal) || code.StartsWith("CA5", StringComparison.Ordinal))
            return "security";
        if (code.StartsWith("IL", StringComparison.Ordinal) || code.StartsWith("CURE3", StringComparison.Ordinal) || code.StartsWith("LAI", StringComparison.Ordinal))
            return "compatibility";
        if (code.StartsWith("CA18", StringComparison.Ordinal) && code is not ("CA1806" or "CA1812" or "CA1823") || code.StartsWith("CURE4", StringComparison.Ordinal))
            return "performance";
        if (code.StartsWith("CS", StringComparison.Ordinal) || code is "IDE0005" or "IDE0051" or "IDE0052" or "IDE0059" or "IDE0060" || code.StartsWith("CURE", StringComparison.Ordinal) || code.StartsWith("CA", StringComparison.Ordinal))
            return "correctness";
        return "other";
    }

    private static string CategoryLabel(string category) => !L.Indonesian ? category : category switch
    {
        "security" => "keamanan",
        "compatibility" => "kompatibilitas",
        "performance" => "performa",
        "correctness" => "kebenaran",
        _ => "lainnya",
    };

    /// <summary>
    /// Folder yang berisi solusi dan proyek sekaligus membuat 'dotnet build' bingung;
    /// bila ada tepat satu solusi, itulah yang dipakai.
    /// </summary>
    private static string? DefaultSolution()
    {
        var cwd = Directory.GetCurrentDirectory();
        var solutions = Directory.GetFiles(cwd, "*.slnx").Concat(Directory.GetFiles(cwd, "*.sln")).ToList();
        return solutions.Count == 1 ? solutions[0] : null;
    }

    private static List<string> SplitForward(ArgReader reader, out List<string> appArgs)
    {
        // Untuk 'dev': opsi tak dikenal sebelum "--" milik dotnet run; setelahnya milik aplikasi.
        // ArgReader menaruh keduanya di Passthrough secara berurutan; pemisah sudah dibuang,
        // jadi opsi yang diawali '-' dianggap milik SDK dan sisanya milik aplikasi.
        var sdk = new List<string>();
        appArgs = new List<string>();
        bool app = false;
        foreach (var a in reader.Passthrough)
        {
            if (!app && a.StartsWith('-')) sdk.Add(a);
            else { app = true; appArgs.Add(a); }
        }
        return sdk;
    }

    internal static Task<int> RunAsync(List<string> sdkArgs, CureConsole console, CancellationToken ct, string failure, string nextStep)
        => RunSdkAsync(sdkArgs, console, ct, failure, nextStep);

    private static async Task<int> RunSdkAsync(List<string> sdkArgs, CureConsole console, CancellationToken ct, string failure, string nextStep)
    {
        console.Detail(ProcessRunner.Describe("dotnet", sdkArgs));
        var result = await ProcessRunner.RunAsync("dotnet", sdkArgs, onLine: console.Plain, cancellationToken: ct).ConfigureAwait(false);
        if (!result.Started)
        {
            console.Error(L.T("The .NET SDK ('dotnet') was not found on PATH.", "SDK .NET ('dotnet') tidak ditemukan di PATH."),
                L.T($"install the .NET SDK, then run '{ProductInfo.CommandName} doctor'.", $"pasang .NET SDK lalu jalankan '{ProductInfo.CommandName} doctor'."));
            return ExitCodes.Failure;
        }
        if (result.ExitCode != 0)
        {
            // MSB1001..MSB1066 are command-line errors: MSBuild stopped before compiling anything.
            bool commandLine = result.Output.Any(l => l.Contains("MSBUILD : error MSB10", StringComparison.Ordinal));
            console.Error(failure, commandLine
                ? L.T("nothing was compiled: dotnet rejected the command line. Check the options and the project path.", "belum ada yang dikompilasi: dotnet menolak baris perintahnya. Periksa opsi dan jalur proyek.")
                : nextStep);
        }
        return result.ExitCode;
    }
}
