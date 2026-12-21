using Cure.Core;

namespace Cure.Cli;

public static class CliApp
{
    private static readonly string[] NoOptions = Array.Empty<string>();

    public static async Task<int> RunAsync(string[] rawArgs, CureConsole console, CancellationToken ct = default)
    {
        // Opsi global hanya dikenali sebelum "--" agar argumen aplikasi tidak ikut termakan.
        var args = new List<string>();
        bool help = false, version = false, afterSeparator = false;
        foreach (var a in rawArgs)
        {
            if (afterSeparator) { args.Add(a); continue; }
            switch (a)
            {
                case "--": afterSeparator = true; args.Add(a); break;
                case "--verbose" or "-v": console.Verbose = true; break;
                case "--help" or "-h" or "-?": help = true; break;
                case "--version": version = true; break;
                default: args.Add(a); break;
            }
        }

        if (version && args.Count == 0)
        {
            console.Plain($"{ProductInfo.CommandName} {ProductInfo.Version} ({ProductInfo.ProductName}, {L.T("experimental", "eksperimental")})");
            return ExitCodes.Ok;
        }
        if (args.Count == 0)
        {
            console.Plain(HelpText.General);
            return help ? ExitCodes.Ok : ExitCodes.Usage;
        }

        var command = args[0];
        var rest = args.Skip(1).ToList();

        // cmd.exe does not treat ' as a quote, so '-p:X=y' arrives with the quotes still on it and
        // MSBuild would take it for a project file name.
        if (rest.TakeWhile(a => a != "--").FirstOrDefault(a => a.StartsWith("'-", StringComparison.Ordinal)) is { } quoted)
        {
            var bare = quoted.Trim('\'');
            console.Error(
                L.T($"The option {quoted} still has its single quotes: this shell (cmd.exe) does not remove them.", $"Opsi {quoted} masih membawa kutip tunggal: shell ini (cmd.exe) tidak membuangnya."),
                L.T($"write it without quotes: {bare} (or with double quotes when the value has spaces).", $"tulis tanpa kutip: {bare} (atau dengan kutip ganda bila nilainya berspasi)."));
            return ExitCodes.Usage;
        }
        if (help)
        {
            if (HelpText.Commands.TryGetValue(command, out var text))
            {
                console.Plain(text);
                return ExitCodes.Ok;
            }
            return Unknown(command, console);
        }

        try
        {
            return command switch
            {
                "new" => NewCommand.Run(rest, console),
                "add" => await AddCommand.RunAsync(rest, console, ct).ConfigureAwait(false),
                "dev" => await SdkCommands.DevAsync(rest, console, ct).ConfigureAwait(false),
                "build" => await SdkCommands.BuildAsync(rest, console, ct).ConfigureAwait(false),
                "test" => await SdkCommands.TestAsync(rest, console, ct).ConfigureAwait(false),
                "publish" => await PublishCommand.RunAsync(rest, console, ct).ConfigureAwait(false),
                "smoke" => await PublishCommand.SmokeAsync(rest, console, ct).ConfigureAwait(false),
                "doctor" => await DoctorCommand.RunAsync(rest, console, ct).ConfigureAwait(false),
                "diagnostics" => await SdkCommands.DiagnosticsAsync(rest, console, ct).ConfigureAwait(false),
                "benchmark" => await SdkCommands.BenchmarkAsync(rest, console, ct).ConfigureAwait(false),
                "autoimport" => AutoImportCommand.Run(rest, console),
                "json" => JsonCommand.Run(rest, console),
                _ => Unknown(command, console),
            };
        }
        catch (OperationCanceledException)
        {
            console.Error(L.T("Cancelled.", "Dibatalkan."));
            return 130;
        }
    }

    private static int Unknown(string command, CureConsole console)
    {
        console.Error(
            L.T($"Unknown command: '{command}'.", $"Perintah tidak dikenal: '{command}'."),
            L.T($"list the commands with '{ProductInfo.CommandName} --help'.", $"lihat daftar perintah dengan '{ProductInfo.CommandName} --help'."));
        return ExitCodes.Usage;
    }

    internal static ArgReader? ParseOrReport(
        IReadOnlyList<string> args, IReadOnlyCollection<string> values, IReadOnlyCollection<string> flags,
        bool forwardUnknown, CureConsole console, string command)
    {
        var reader = ArgReader.Parse(args, values, flags, forwardUnknown, out var error);
        if (reader is null)
            console.Error(error!, L.T($"see '{ProductInfo.CommandName} {command} --help'.", $"lihat '{ProductInfo.CommandName} {command} --help'."));
        return reader;
    }

    /// <summary>Menemukan satu berkas proyek: dari --project, atau satu-satunya .csproj di folder kerja.</summary>
    internal static string? FindProject(string? explicitPath, CureConsole console)
    {
        if (explicitPath is not null)
        {
            if (Directory.Exists(explicitPath))
                return SingleProjectIn(explicitPath, console);
            if (File.Exists(explicitPath)) return Path.GetFullPath(explicitPath);
            console.Error(
                L.T($"Project not found: {explicitPath}", $"Proyek tidak ditemukan: {explicitPath}"),
                L.T("check the path given to --project.", "periksa jalur pada --project."));
            return null;
        }
        return SingleProjectIn(Directory.GetCurrentDirectory(), console);
    }

    private static string? SingleProjectIn(string directory, CureConsole console)
    {
        var projects = Directory.GetFiles(directory, "*.csproj");
        if (projects.Length == 1) return Path.GetFullPath(projects[0]);
        if (projects.Length == 0)
        {
            // One level down is where 'cure new <kind> <name>' puts a project: name it instead of guessing.
            var below = Directory.GetDirectories(directory)
                .Where(d => Directory.GetFiles(d, "*.csproj").Length > 0)
                .Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList();
            string next = below.Count switch
            {
                1 => L.T($"the project is in the folder '{below[0]}': run 'cd {below[0]}' first, or pass --project {below[0]}.",
                         $"proyeknya ada di folder '{below[0]}': jalankan 'cd {below[0]}' dulu, atau berikan --project {below[0]}."),
                > 1 => L.T($"projects are in the folders {string.Join(", ", below)}: cd into one of them, or pass --project <path>.",
                           $"ada proyek di folder {string.Join(", ", below)}: masuk ke salah satunya, atau berikan --project <jalur>."),
                _ => L.T("run from the project folder or pass --project <path>.", "jalankan dari folder proyek atau berikan --project <jalur>."),
            };
            console.Error(L.T($"No .csproj file in {directory}.", $"Tidak ada berkas .csproj di {directory}."), next);
        }
        else
            console.Error(
                L.T($"There are {projects.Length} .csproj files in {directory}.", $"Ada {projects.Length} berkas .csproj di {directory}."),
                L.T("pick one with --project <path>.", "pilih satu dengan --project <jalur>."));
        return null;
    }
}

internal static class HelpText
{
    private const string C = ProductInfo.CommandName;

    public static string General => L.T(GeneralEn, GeneralId);

    public static IReadOnlyDictionary<string, string> Commands => L.Indonesian ? CommandsId : CommandsEn;

    private const string GeneralEn = $"""
        {ProductInfo.ProductName} (experimental) - a native-first .NET workflow

        Usage: {C} <command> [options]

        Commands:
          new <api|worker|console> <name>   Create a new project that builds right away
          add <name|package-id>             Add a NuGet package (short names: {C} add --list)
          dev                               Run the application (dotnet run)
          build                             Build the project (dotnet build)
          test                              Run the tests (dotnet test)
          publish --target <rid>            Native-first publish with a manifest and a size report
          smoke --publish-dir <dir>         Smoke-test the published output in the target environment
          doctor                            Check the SDK, the native toolchain, and the environment
          diagnostics                       Build with the strict profile and summarise the findings
          benchmark                         Run the benchmark project
          autoimport resolve --rsp <file>   Resolve automatic imports (called by the build)
          json resolve --rsp <file>         Write the JSON context for the records (called by the build)

        Global options:
          --help, -h       Help (also per command: {C} publish --help)
          --verbose, -v    Show the SDK commands being run
          --version        Version

        Environment:
          CURE_LANG=id     Messages in Indonesian (default: English)

        Plain 'dotnet' commands keep working on the generated projects.
        """;

    private const string GeneralId = $"""
        {ProductInfo.ProductName} (eksperimental) - alur kerja .NET yang native-first

        Pemakaian: {C} <perintah> [opsi]

        Perintah:
          new <api|worker|console> <nama>   Buat proyek baru yang langsung bisa dibangun
          add <nama|id-paket>               Tambah paket NuGet (nama pendek: {C} add --list)
          dev                               Jalankan aplikasi (dotnet run)
          build                             Bangun proyek (dotnet build)
          test                              Jalankan tes (dotnet test)
          publish --target <rid>            Publish native-first dengan manifest dan laporan ukuran
          smoke --publish-dir <dir>         Uji asap hasil publish di lingkungan target
          doctor                            Periksa SDK, toolchain native, dan lingkungan
          diagnostics                       Bangun dengan profil strict dan ringkas temuan
          benchmark                         Jalankan proyek benchmark
          autoimport resolve --rsp <file>   Resolusi impor otomatis (dipanggil oleh build)
          json resolve --rsp <file>         Tulis context JSON untuk record (dipanggil oleh build)

        Opsi global:
          --help, -h       Bantuan (juga per perintah: {C} publish --help)
          --verbose, -v    Tampilkan perintah SDK yang dijalankan
          --version        Versi

        Lingkungan:
          CURE_LANG=id     Pesan dalam bahasa Indonesia (default: Inggris)

        Perintah 'dotnet' biasa tetap bekerja pada proyek yang dihasilkan.
        """;

    private static readonly Dictionary<string, string> CommandsEn = new(StringComparer.Ordinal)
    {
        ["new"] = $"""
            {C} new <api|worker|console> <name> [--output <dir>] [--no-autoimport]

            Creates a new project in the folder <name> (or --output). The destination must be empty or absent.
              --no-autoimport   Create the project with Cure.AutoImport turned off (it is on by default).
            """,
        ["add"] = $"""
            {C} add <name|package-id>[@version] [--project <csproj>] [--id] [--list] [dotnet add package options]

            Adds a NuGet package with 'dotnet add package'.
              A short name (Sqlite) is looked up in the list that ships with this {C} version and is
              printed with its package id. A name with a dot (Microsoft.Data.Sqlite) is used as written.
              A short name that is not on the list is refused, not sent to NuGet.
              @version   A version, for example Sqlite@9.0.0 (default: the latest stable version).
              --id       Use the name exactly as a NuGet package id, even without a dot.
              --list     Show the short names.
            """,
        ["dev"] = $"""
            {C} dev [--project <csproj>] [dotnet run options] [-- application arguments]

            Runs the application with 'dotnet run'. The application's exit code is passed through unchanged.
            """,
        ["build"] = $"""
            {C} build [--project <csproj|sln>] [dotnet build options]

            Builds with 'dotnet build'. The SDK's output and exit code are passed through.
            """,
        ["test"] = $"""
            {C} test [--project <csproj|sln>] [dotnet test options]

            Runs the test project with 'dotnet test'.
            """,
        ["publish"] = $"""
            {C} publish --target <rid> [options]

            Independent axes (an explicit option wins over --profile):
              --mode <native|self-contained|framework-dependent>   default: native
              --quality <dev|production|strict>                    default: production
              --opt <size|balanced|speed>                          default: balanced
              --package <dir|single-file|container>                default: dir
              --profile <name>   bundles: lean-production, lean-native, lean-self-contained,
                                 lean-framework-dependent, lean-dev, lean-strict

            Other:
              --target <rid>              REQUIRED. Examples: linux-x64, linux-arm64, win-x64, linux-musl-x64
              --allow-fallback self-contained
                                          Allow dropping to self-contained when NativeAOT is not possible.
                                          Without it the publish FAILS; the mode never drops silently.
              --cross                     NativeAOT for another OS (experimental: linux-x64 from Windows;
                                          downloads the zig link toolchain from NuGet)
              --ready-to-run              Startup optimisation for CoreCLR modes (not NativeAOT)
              --trim                      Full trimming for self-contained (an explicit decision)
              --invariant-globalization   Drop ICU data (changes culture behaviour; opt-in)
              --build-image               Build the container image with docker and measure its size
              --save-baseline             Save this build's size as the comparison baseline
              --project <csproj>          default: the only .csproj in the working folder
              --output <dir>              default: artifacts/publish/<rid>/<mode>

            Exit codes: 0 success, 3 not AOT-compatible, 4 unsupported target,
                        5 native toolchain missing, 6 build failed.
            """,
        ["smoke"] = $"""
            {C} smoke --publish-dir <dir> [--timeout <seconds>] [-- application arguments]

            Runs the published executable in the target environment (Docker, WSL, or the host)
            with the '--smoke' argument, then records the result in the manifest.
            'passed-clean' is only given when the environment is proven to have no .NET.
            """,
        ["doctor"] = $"""
            {C} doctor [--project <csproj>]

            Checks the SDK, the global.json pin, the target framework, the native toolchain, WSL, and Docker.
            Exit code 1 when something is blocking.
            """,
        ["diagnostics"] = $"""
            {C} diagnostics [--project <csproj|sln>]

            Builds with the strict quality profile, summarises the findings per category
            (security, correctness, compatibility, performance), and audits the dependencies.
            """,
        ["benchmark"] = $"""
            {C} benchmark [--project <csproj>] [-- BenchmarkDotNet arguments]

            Runs the benchmark project in the Release configuration.
            """,
        ["autoimport"] = $"""
            {C} autoimport resolve --rsp <file>

            Called by the Cure.AutoImport build target. Produces valid C# imports
            or stops with an LAI diagnostic when a name is ambiguous.
            """,
        ["json"] = $"""
            {C} json resolve --rsp <file>

            Called by the Cure.App build target. Writes a System.Text.Json source-generation
            context that registers every record in the project, so that an API needs no
            hand-written JsonSerializerContext. Opt out with <CureJson>false</CureJson>.
            """,
    };

    private static readonly Dictionary<string, string> CommandsId = new(StringComparer.Ordinal)
    {
        ["new"] = $"""
            {C} new <api|worker|console> <nama> [--output <dir>] [--no-autoimport]

            Membuat proyek baru di folder <nama> (atau --output). Folder tujuan harus kosong atau belum ada.
              --no-autoimport   Buat proyek dengan Cure.AutoImport mati (bawaannya menyala).
            """,
        ["add"] = $"""
            {C} add <nama|id-paket>[@versi] [--project <csproj>] [--id] [--list] [opsi dotnet add package]

            Menambah paket NuGet dengan 'dotnet add package'.
              Nama pendek (Sqlite) dicari di daftar yang terbawa bersama {C} versi ini, lalu dicetak
              bersama id paketnya. Nama bertitik (Microsoft.Data.Sqlite) dipakai apa adanya.
              Nama pendek yang tidak ada di daftar ditolak, tidak dikirim ke NuGet.
              @versi     Versi, misalnya Sqlite@9.0.0 (bawaan: versi stabil terbaru).
              --id       Pakai nama persis sebagai id paket NuGet, walau tanpa titik.
              --list     Tampilkan daftar nama pendek.
            """,
        ["dev"] = $"""
            {C} dev [--project <csproj>] [opsi dotnet run] [-- argumen aplikasi]

            Menjalankan aplikasi dengan 'dotnet run'. Kode keluar aplikasi diteruskan apa adanya.
            """,
        ["build"] = $"""
            {C} build [--project <csproj|sln>] [opsi dotnet build]

            Membangun dengan 'dotnet build'. Keluaran dan kode keluar SDK diteruskan.
            """,
        ["test"] = $"""
            {C} test [--project <csproj|sln>] [opsi dotnet test]

            Menjalankan proyek tes dengan 'dotnet test'.
            """,
        ["publish"] = $"""
            {C} publish --target <rid> [opsi]

            Sumbu yang terpisah (opsi eksplisit menang atas --profile):
              --mode <native|self-contained|framework-dependent>   default: native
              --quality <dev|production|strict>                    default: production
              --opt <size|balanced|speed>                          default: balanced
              --package <dir|single-file|container>                default: dir
              --profile <nama>   bundel: lean-production, lean-native, lean-self-contained,
                                 lean-framework-dependent, lean-dev, lean-strict

            Lainnya:
              --target <rid>              WAJIB. Contoh: linux-x64, linux-arm64, win-x64, linux-musl-x64
              --allow-fallback self-contained
                                          Izinkan turun ke self-contained bila NativeAOT tidak mungkin.
                                          Tanpa opsi ini publish GAGAL; mode tidak pernah turun diam-diam.
              --cross                     NativeAOT untuk OS lain (eksperimental: linux-x64 dari Windows;
                                          mengunduh toolchain link zig dari NuGet)
              --ready-to-run              Optimasi start untuk mode CoreCLR (bukan NativeAOT)
              --trim                      Trimming penuh untuk self-contained (keputusan eksplisit)
              --invariant-globalization   Buang data ICU (mengubah perilaku budaya; opt-in)
              --build-image               Bangun image container dengan docker dan ukur ukurannya
              --save-baseline             Simpan ukuran build ini sebagai baseline pembanding
              --project <csproj>          default: satu-satunya .csproj di folder kerja
              --output <dir>              default: artifacts/publish/<rid>/<mode>

            Kode keluar: 0 sukses, 3 tidak kompatibel AOT, 4 target tak didukung,
                         5 toolchain native hilang, 6 build gagal.
            """,
        ["smoke"] = $"""
            {C} smoke --publish-dir <dir> [--timeout <detik>] [-- argumen aplikasi]

            Menjalankan executable hasil publish di lingkungan target (Docker, WSL, atau host)
            dengan argumen '--smoke', lalu mencatat hasilnya ke manifest.
            Status 'passed-clean' hanya diberikan bila lingkungan terbukti tanpa .NET.
            """,
        ["doctor"] = $"""
            {C} doctor [--project <csproj>]

            Memeriksa SDK, pin global.json, target framework, toolchain native, WSL, dan Docker.
            Kode keluar 1 bila ada masalah yang menghalangi.
            """,
        ["diagnostics"] = $"""
            {C} diagnostics [--project <csproj|sln>]

            Membangun dengan profil mutu strict, meringkas temuan per kategori
            (keamanan, kebenaran, kompatibilitas, performa), dan mengaudit dependensi.
            """,
        ["benchmark"] = $"""
            {C} benchmark [--project <csproj>] [-- argumen BenchmarkDotNet]

            Menjalankan proyek benchmark dalam konfigurasi Release.
            """,
        ["autoimport"] = $"""
            {C} autoimport resolve --rsp <file>

            Dipanggil oleh target build Cure.AutoImport. Menghasilkan impor C# yang sah
            atau berhenti dengan diagnostik LAI bila ambigu.
            """,
        ["json"] = $"""
            {C} json resolve --rsp <file>

            Dipanggil oleh target build Cure.App. Menulis context source-generation
            System.Text.Json yang mendaftarkan setiap record di proyek, sehingga API tidak
            perlu JsonSerializerContext tulisan tangan. Matikan dengan <CureJson>false</CureJson>.
            """,
    };
}
