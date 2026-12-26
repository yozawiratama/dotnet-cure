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
                case "--no-input": console.Interactive = false; break;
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

        // 'cure help' and 'cure help <command>' are the same as --help.
        if (command == "help")
        {
            if (rest.Count == 0)
            {
                console.Plain(HelpText.General);
                return ExitCodes.Ok;
            }
            command = rest[0];
            rest = rest.Skip(1).ToList();
            help = true;
        }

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
        if (command == "g") command = "generate";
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
                "generate" => GenerateCommand.Run(rest, console),
                "upgrade" => UpgradeCommand.Run(rest, console),
                "add" => await AddCommand.RunAsync(rest, console, ct).ConfigureAwait(false),
                "list" => ListCommand.Run(rest, console),
                "map" => MapCommand.Run(rest, console),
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
                "api" => ApiCommand.Run(rest, console),
                "wire" => WireCommand.Run(rest, console),
                "editor" => EditorCommand.Run(rest, console, Console.In, Console.Out),
                _ => Unknown(command, console),
            };
        }
        catch (OperationCanceledException)
        {
            console.Error(L.T("Cancelled.", "Dibatalkan."));
            return 130;
        }
    }

    /// <summary>Commands a person types. Those the build (autoimport, json, api, wire) and the editor (editor) call are left out.</summary>
    public static readonly string[] PublicCommands =
        { "new", "generate", "upgrade", "add", "list", "map", "dev", "build", "test", "publish", "smoke", "doctor", "diagnostics", "benchmark", "help" };

    // Words people bring from other tools. They are only named in the message; nothing is run for them.
    private static readonly Dictionary<string, string> KnownElsewhere = new(StringComparer.OrdinalIgnoreCase)
    {
        ["run"] = "dev", ["start"] = "dev", ["serve"] = "dev", ["watch"] = "dev",
        ["install"] = "add", ["i"] = "add", ["ls"] = "list", ["packages"] = "list",
        ["create"] = "new", ["init"] = "new", ["check"] = "doctor",
        ["update"] = "upgrade", ["migrate"] = "upgrade",
    };

    private static int Unknown(string command, CureConsole console)
    {
        string see = L.T($"list the commands with '{ProductInfo.CommandName} help'.", $"lihat daftar perintah dengan '{ProductInfo.CommandName} help'.");
        var near = KnownElsewhere.TryGetValue(command, out var same)
            ? new List<string> { same }
            : PublicCommands.Where(c => Words.Distance(c, command.ToLowerInvariant()) <= 2).ToList();
        string hint = near.Count > 0
            ? L.T($"did you mean {string.Join(" or ", near.Select(n => $"'{ProductInfo.CommandName} {n}'"))}? ",
                  $"maksudmu {string.Join(" atau ", near.Select(n => $"'{ProductInfo.CommandName} {n}'"))}? ")
            : "";
        console.Error(L.T($"Unknown command: '{command}'.", $"Perintah tidak dikenal: '{command}'."), hint + see);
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
          new [api|worker|console] [name]   Create a new project; asks for what is missing
          generate [kind] [name]            Create a model, service, endpoint, ... in its place (short: g)
          upgrade                           Give an older project the cure/ folder of this version
          add [name|package-id]             Add a NuGet package; without a name, pick from the list
          list [--all]                      Packages in this project (--all: every short name, marked)
          map [name]                        What the program is made of: endpoints, services, who uses what
          dev                               Run the application; for an API: r restart, o browser, q quit
          build                             Build the project (dotnet build)
          test                              Run the tests (dotnet test)
          publish --target <rid>            Native-first publish with a manifest and a size report
          smoke --publish-dir <dir>         Smoke-test the published output in the target environment
          doctor                            Check the SDK, the native toolchain, and the environment
          diagnostics                       Build with the strict profile and summarise the findings
          benchmark                         Run the benchmark project
          help [command]                    This help, or the help of one command

        Global options:
          --help, -h       Help (also per command: {C} publish --help)
          --verbose, -v    Show the SDK commands being run
          --version        Version
          --no-input       Never ask a question (also when CI is set or input is not a terminal)

        Environment:
          CURE_LANG=id     Messages in Indonesian (default: English)

        Plain 'dotnet' commands keep working on the generated projects.
        """;

    private const string GeneralId = $"""
        {ProductInfo.ProductName} (eksperimental) - alur kerja .NET yang native-first

        Pemakaian: {C} <perintah> [opsi]

        Perintah:
          new [api|worker|console] [nama]   Buat proyek baru; bertanya bila ada yang kurang
          generate [jenis] [nama]           Buat model, service, endpoint, ... di tempatnya (singkat: g)
          upgrade                           Beri proyek lama folder cure/ versi ini
          add [nama|id-paket]               Tambah paket NuGet; tanpa nama, pilih dari daftar
          list [--all]                      Paket di proyek ini (--all: semua nama pendek, bertanda)
          map [nama]                        Isi program: endpoint, service, dan siapa memakai siapa
          dev                               Jalankan aplikasi; untuk API: r ulang, o browser, q keluar
          build                             Bangun proyek (dotnet build)
          test                              Jalankan tes (dotnet test)
          publish --target <rid>            Publish native-first dengan manifest dan laporan ukuran
          smoke --publish-dir <dir>         Uji asap hasil publish di lingkungan target
          doctor                            Periksa SDK, toolchain native, dan lingkungan
          diagnostics                       Bangun dengan profil strict dan ringkas temuan
          benchmark                         Jalankan proyek benchmark
          help [perintah]                   Bantuan ini, atau bantuan satu perintah

        Opsi global:
          --help, -h       Bantuan (juga per perintah: {C} publish --help)
          --verbose, -v    Tampilkan perintah SDK yang dijalankan
          --version        Versi
          --no-input       Jangan pernah bertanya (juga saat CI diset atau masukan bukan terminal)

        Lingkungan:
          CURE_LANG=id     Pesan dalam bahasa Indonesia (default: Inggris)

        Perintah 'dotnet' biasa tetap bekerja pada proyek yang dihasilkan.
        """;

    private static readonly Dictionary<string, string> CommandsEn = new(StringComparer.Ordinal)
    {
        ["map"] = $"""
            {C} map [name] [--project <csproj>] [--json]

            Shows what the program is made of, read from the code without running it: each endpoint with
            the services it needs, the workers, who uses each service, and the models. A name shows only
            what has that name in it, for example '{C} map Todo'.
            What cannot be read from the code (an address in a variable, a registration that scans) is
            listed at the end, never left out in silence. Only needs that go through dependency injection
            are followed, not every method call. The project must have been built once.
              --json    The same map for other tools
            """,
        ["generate"] = $"""
            {C} generate [model|service|endpoint|worker|command|feature] [name] [--project <csproj>] [--dry-run]
            {C} g ...

            Creates new files in the folder of the feature. 'Todo' goes to Todo/; 'Billing/Invoice'
            goes to Billing/. It works from any folder inside the project.
              model      Todo.cs            every kind of project
              service    TodoService.cs     every kind of project
              endpoint   TodoEndpoints.cs   api
              worker     TodoWorker.cs      api and worker
              command    TodoCommand.cs     console
              feature    the model, the service, and the part that fits this project
            Existing files are never changed or overwritten. In api and worker projects the build
            registers what is marked [Service], [Worker] or [Endpoints], and stops when a service
            needs something that nothing provides.
              --dry-run   Show what would be created and write nothing.
            At a terminal, a missing kind or name is asked for.
            """,
        ["upgrade"] = $"""
            {C} upgrade [--project <csproj>] [--dry-run] [--yes]

            Replaces the cure/ folder of an existing project with the one of this version. The old
            folder is moved to artifacts/cure-backup-<time>/. When the project file does not import
            the newer parts yet, the lines are shown and added only after you agree.
            Program.cs, cure.json, web/ and your own code are never changed.
              --dry-run   Show what would change and write nothing.
              --yes       Add the lines to the project file without asking.
            """,
        ["new"] = $"""
            {C} new [api|worker|console] [name] [--output <dir>] [--web <svelte|react>] [--no-autoimport]

            Creates a new project in the folder <name> (or --output). The destination must be empty or absent.
            At a terminal, a missing kind or name is asked for. Without a terminal both are required.
              --web <framework> For an api: add a front end in web/ (Vite) with a typed client and a
                                live publication. It is embedded into the program by 'cure publish'.
              --no-autoimport   Create the project with Cure.AutoImport turned off (it is on by default).
            """,
        ["add"] = $"""
            {C} add [name|package-id][@version] [--project <csproj>] [--id] [--list] [dotnet add package options]

            Adds a NuGet package with 'dotnet add package'.
              A short name (Sqlite) is looked up in the list that ships with this {C} version and is
              printed with its package id. A name with a dot (Microsoft.Data.Sqlite) is used as written.
              A short name that is not on the list is refused, not sent to NuGet.
              @version   A version, for example Sqlite@9.0.0 (default: the latest stable version).
              --id       Use the name exactly as a NuGet package id, even without a dot.
              --list     Show the short names (the same table as '{C} list --all').
            At a terminal, '{C} add' without a name shows the short names to pick from.
            """,
        ["dev"] = $"""
            {C} dev [--project <csproj>] [--plain] [dotnet run options] [-- application arguments]

            Runs the application with 'dotnet run'.
            At a terminal, for a web project, the address is shown and three keys work:
              r   stop the application and run it again (it is rebuilt)
              o   open the address in the browser
              q   quit
            When the application stops with an error, {C} dev waits: fix the code and press r.
              --plain   Run without the keys. This is also what happens without a terminal and
                        for worker and console projects: the exit code is passed through unchanged.
            """,
        ["list"] = $"""
            {C} list [--all] [--project <csproj>]

            Shows the packages in this project, read from the project file (no network).
              --all   Show every short name this {C} version knows, marked [x] when the project
                      already has the package. Works outside a project too; then nothing is marked.
            """,
        ["help"] = $"""
            {C} help [command]

            Shows the list of commands, or the help of one command (the same as '{C} <command> --help').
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
              --opt <size|balanced|speed>                          default: size
              --package <dir|single-file|container>                default: dir; self-contained: single-file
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
              --no-trim                   Self-contained: keep all of .NET, for libraries that trimming breaks
              --no-compress               Self-contained: do not compress the single file
              --invariant-globalization   Drop ICU data (changes culture behaviour; opt-in)
              --build-image               Build the container image with docker and measure its size
              --save-baseline             Save this build's size as the comparison baseline
              --project <csproj>          default: the only .csproj in the working folder
              --output <dir>              default: artifacts/publish/<rid>/<mode>

            Exit codes: 0 success, 3 not compatible with AOT or trimming, 4 unsupported target,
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
        ["api"] = $"""
            {C} api resolve --rsp <file>

            Called by the Cure.Web build target when the project has a front end in web/.
            Writes web/src/cure.gen.ts: one typed function per endpoint and one subscription
            per publication. An address that is not a constant is reported and left out.
            """,
        ["wire"] = $"""
            {C} wire resolve --rsp <file>

            Called by the Cure.App build target in api and worker projects. Writes the registration
            of every [Service], [Worker] and [Endpoints], and checks that each service can be
            created. Opt out with <CureWire>false</CureWire>.
            """,
    };

    private static readonly Dictionary<string, string> CommandsId = new(StringComparer.Ordinal)
    {
        ["map"] = $"""
            {C} map [nama] [--project <csproj>] [--json]

            Menampilkan isi program, dibaca dari kode tanpa menjalankannya: tiap endpoint dengan service
            yang dibutuhkannya, worker, siapa memakai tiap service, dan model. Dengan nama, hanya yang
            mengandung nama itu, misalnya '{C} map Todo'.
            Yang tidak bisa dibaca dari kode (alamat di variabel, pendaftaran yang memindai) ditulis di
            akhir, tidak pernah dihilangkan diam-diam. Yang diikuti hanya kebutuhan lewat dependency
            injection, bukan setiap pemanggilan method. Proyek harus pernah di-build sekali.
              --json    Peta yang sama untuk alat lain
            """,
        ["generate"] = $"""
            {C} generate [model|service|endpoint|worker|command|feature] [nama] [--project <csproj>] [--dry-run]
            {C} g ...

            Membuat berkas baru di folder fiturnya. 'Todo' masuk ke Todo/; 'Billing/Invoice'
            masuk ke Billing/. Bisa dijalankan dari folder mana pun di dalam proyek.
              model      Todo.cs            semua jenis proyek
              service    TodoService.cs     semua jenis proyek
              endpoint   TodoEndpoints.cs   api
              worker     TodoWorker.cs      api dan worker
              command    TodoCommand.cs     console
              feature    model, service, dan bagian yang cocok dengan proyek ini
            Berkas yang sudah ada tidak pernah diubah atau ditimpa. Di proyek api dan worker, build
            mendaftarkan yang bertanda [Service], [Worker] atau [Endpoints], dan berhenti bila sebuah
            service butuh sesuatu yang tidak disediakan siapa pun.
              --dry-run   Tampilkan yang akan dibuat tanpa menulis apa pun.
            Di terminal, jenis atau nama yang kurang akan ditanyakan.
            """,
        ["upgrade"] = $"""
            {C} upgrade [--project <csproj>] [--dry-run] [--yes]

            Mengganti folder cure/ proyek yang sudah ada dengan folder versi ini. Folder lamanya
            dipindah ke artifacts/cure-backup-<waktu>/. Bila berkas proyek belum mengimpor bagian
            yang baru, barisnya ditampilkan dan hanya ditambahkan setelah kamu setuju.
            Program.cs, cure.json, web/ dan kodemu tidak pernah diubah.
              --dry-run   Tampilkan yang akan berubah tanpa menulis apa pun.
              --yes       Tambahkan barisnya ke berkas proyek tanpa bertanya.
            """,
        ["new"] = $"""
            {C} new [api|worker|console] [nama] [--output <dir>] [--web <svelte|react>] [--no-autoimport]

            Membuat proyek baru di folder <nama> (atau --output). Folder tujuan harus kosong atau belum ada.
            Di terminal, jenis atau nama yang kurang akan ditanyakan. Tanpa terminal keduanya wajib.
              --web <framework> Untuk api: tambah front end di web/ (Vite) dengan klien bertipe dan
                                publikasi langsung. 'cure publish' menanamnya ke dalam program.
              --no-autoimport   Buat proyek dengan Cure.AutoImport mati (bawaannya menyala).
            """,
        ["add"] = $"""
            {C} add [nama|id-paket][@versi] [--project <csproj>] [--id] [--list] [opsi dotnet add package]

            Menambah paket NuGet dengan 'dotnet add package'.
              Nama pendek (Sqlite) dicari di daftar yang terbawa bersama {C} versi ini, lalu dicetak
              bersama id paketnya. Nama bertitik (Microsoft.Data.Sqlite) dipakai apa adanya.
              Nama pendek yang tidak ada di daftar ditolak, tidak dikirim ke NuGet.
              @versi     Versi, misalnya Sqlite@9.0.0 (bawaan: versi stabil terbaru).
              --id       Pakai nama persis sebagai id paket NuGet, walau tanpa titik.
              --list     Tampilkan nama pendek (tabel yang sama dengan '{C} list --all').
            Di terminal, '{C} add' tanpa nama menampilkan nama pendek untuk dipilih.
            """,
        ["dev"] = $"""
            {C} dev [--project <csproj>] [--plain] [opsi dotnet run] [-- argumen aplikasi]

            Menjalankan aplikasi dengan 'dotnet run'.
            Di terminal, untuk proyek web, alamatnya ditampilkan dan tiga tombol bekerja:
              r   hentikan aplikasi lalu jalankan lagi (dibangun ulang)
              o   buka alamatnya di browser
              q   keluar
            Bila aplikasi berhenti karena error, {C} dev menunggu: perbaiki kodenya lalu tekan r.
              --plain   Jalankan tanpa tombol. Ini juga yang terjadi tanpa terminal dan untuk
                        proyek worker dan console: kode keluar diteruskan apa adanya.
            """,
        ["list"] = $"""
            {C} list [--all] [--project <csproj>]

            Menampilkan paket di proyek ini, dibaca dari berkas proyek (tanpa jaringan).
              --all   Tampilkan semua nama pendek yang dikenal {C} versi ini, bertanda [x] bila
                      proyek sudah punya paketnya. Bisa juga di luar proyek; tidak ada yang ditandai.
            """,
        ["help"] = $"""
            {C} help [perintah]

            Menampilkan daftar perintah, atau bantuan satu perintah (sama dengan '{C} <perintah> --help').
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
              --opt <size|balanced|speed>                          default: size
              --package <dir|single-file|container>                default: dir; self-contained: single-file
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
              --no-trim                   Self-contained: bawa seluruh .NET, untuk pustaka yang rusak bila di-trim
              --no-compress               Self-contained: jangan kompresi berkas tunggalnya
              --invariant-globalization   Buang data ICU (mengubah perilaku budaya; opt-in)
              --build-image               Bangun image container dengan docker dan ukur ukurannya
              --save-baseline             Simpan ukuran build ini sebagai baseline pembanding
              --project <csproj>          default: satu-satunya .csproj di folder kerja
              --output <dir>              default: artifacts/publish/<rid>/<mode>

            Kode keluar: 0 sukses, 3 tidak kompatibel AOT atau trimming, 4 target tak didukung,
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
        ["api"] = $"""
            {C} api resolve --rsp <file>

            Dipanggil oleh target build Cure.Web bila proyek punya front end di web/.
            Menulis web/src/cure.gen.ts: satu fungsi bertipe per endpoint dan satu langganan
            per publikasi. Alamat yang bukan konstanta dilaporkan dan tidak diikutkan.
            """,
        ["wire"] = $"""
            {C} wire resolve --rsp <file>

            Dipanggil oleh target build Cure.App di proyek api dan worker. Menulis pendaftaran setiap
            [Service], [Worker] dan [Endpoints], dan memeriksa apakah setiap service bisa dibuat.
            Matikan dengan <CureWire>false</CureWire>.
            """,
    };
}
