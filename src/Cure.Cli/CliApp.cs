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
            console.Plain($"{ProductInfo.CommandName} {ProductInfo.Version} ({ProductInfo.ProductName}, eksperimental)");
            return ExitCodes.Ok;
        }
        if (args.Count == 0)
        {
            console.Plain(HelpText.General);
            return help ? ExitCodes.Ok : ExitCodes.Usage;
        }

        var command = args[0];
        var rest = args.Skip(1).ToList();
        if (help)
        {
            if (HelpText.Commands.TryGetValue(command, out var text))
            {
                console.Plain(text);
                return ExitCodes.Ok;
            }
            console.Error($"Perintah tidak dikenal: '{command}'.", $"lihat daftar perintah dengan '{ProductInfo.CommandName} --help'.");
            return ExitCodes.Usage;
        }

        try
        {
            return command switch
            {
                "new" => NewCommand.Run(rest, console),
                "dev" => await SdkCommands.DevAsync(rest, console, ct).ConfigureAwait(false),
                "build" => await SdkCommands.BuildAsync(rest, console, ct).ConfigureAwait(false),
                "test" => await SdkCommands.TestAsync(rest, console, ct).ConfigureAwait(false),
                "publish" => await PublishCommand.RunAsync(rest, console, ct).ConfigureAwait(false),
                "smoke" => await PublishCommand.SmokeAsync(rest, console, ct).ConfigureAwait(false),
                "doctor" => await DoctorCommand.RunAsync(rest, console, ct).ConfigureAwait(false),
                "diagnostics" => await SdkCommands.DiagnosticsAsync(rest, console, ct).ConfigureAwait(false),
                "benchmark" => await SdkCommands.BenchmarkAsync(rest, console, ct).ConfigureAwait(false),
                "autoimport" => AutoImportCommand.Run(rest, console),
                _ => Unknown(command, console),
            };
        }
        catch (OperationCanceledException)
        {
            console.Error("Dibatalkan.");
            return 130;
        }
    }

    private static int Unknown(string command, CureConsole console)
    {
        console.Error($"Perintah tidak dikenal: '{command}'.", $"lihat daftar perintah dengan '{ProductInfo.CommandName} --help'.");
        return ExitCodes.Usage;
    }

    internal static ArgReader? ParseOrReport(
        IReadOnlyList<string> args, IReadOnlyCollection<string> values, IReadOnlyCollection<string> flags,
        bool forwardUnknown, CureConsole console, string command)
    {
        var reader = ArgReader.Parse(args, values, flags, forwardUnknown, out var error);
        if (reader is null)
            console.Error(error!, $"lihat '{ProductInfo.CommandName} {command} --help'.");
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
            console.Error($"Proyek tidak ditemukan: {explicitPath}", "periksa jalur pada --project.");
            return null;
        }
        return SingleProjectIn(Directory.GetCurrentDirectory(), console);
    }

    private static string? SingleProjectIn(string directory, CureConsole console)
    {
        var projects = Directory.GetFiles(directory, "*.csproj");
        if (projects.Length == 1) return Path.GetFullPath(projects[0]);
        if (projects.Length == 0)
            console.Error($"Tidak ada berkas .csproj di {directory}.", "jalankan dari folder proyek atau berikan --project <jalur>.");
        else
            console.Error($"Ada {projects.Length} berkas .csproj di {directory}.", "pilih satu dengan --project <jalur>.");
        return null;
    }
}

internal static class HelpText
{
    private const string C = ProductInfo.CommandName;

    public const string General = $"""
        {ProductInfo.ProductName} (eksperimental) - alur kerja .NET yang native-first

        Pemakaian: {C} <perintah> [opsi]

        Perintah:
          new <api|worker|console> <nama>   Buat proyek baru yang langsung bisa dibangun
          dev                               Jalankan aplikasi (dotnet run)
          build                             Bangun proyek (dotnet build)
          test                              Jalankan tes (dotnet test)
          publish --target <rid>            Publish native-first dengan manifest dan laporan ukuran
          smoke --publish-dir <dir>         Uji asap hasil publish di lingkungan target
          doctor                            Periksa SDK, toolchain native, dan lingkungan
          diagnostics                       Bangun dengan profil strict dan ringkas temuan
          benchmark                         Jalankan proyek benchmark
          autoimport resolve --rsp <file>   Resolusi impor otomatis (dipanggil oleh build)

        Opsi global:
          --help, -h       Bantuan (juga per perintah: {C} publish --help)
          --verbose, -v    Tampilkan perintah SDK yang dijalankan
          --version        Versi

        Perintah 'dotnet' biasa tetap bekerja pada proyek yang dihasilkan.
        """;

    public static readonly Dictionary<string, string> Commands = new(StringComparer.Ordinal)
    {
        ["new"] = $"""
            {C} new <api|worker|console> <nama> [--output <dir>] [--autoimport]

            Membuat proyek baru di folder <nama> (atau --output). Folder tujuan harus kosong atau belum ada.
              --autoimport   Aktifkan Cure.AutoImport pada proyek (opt-in).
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
    };
}
