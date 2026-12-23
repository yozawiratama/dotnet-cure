using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Cure.Core;

namespace Cure.Cli;

/// <summary>
/// 'cure generate': writes new C# files in the folder of a feature. It only ever creates files; the
/// registration happens at build time ('cure wire resolve'), so no existing file is edited.
/// </summary>
public static partial class GenerateCommand
{
    internal enum ProjectKind { Api, Worker, Console, Desktop, Library, Test }

    private sealed record Piece(string FileName, string TypeName, string Text);

    public static readonly string[] Kinds = { "model", "service", "endpoint", "worker", "command", "feature" };

    // Folders the project leaves out of compilation, or that belong to a tool.
    private static readonly string[] Reserved = { "cure", "web", "tests", "artifacts", "bin", "obj", "node_modules", "properties", "wwwroot" };

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]*([_-][A-Za-z0-9]+)*$")]
    private static partial Regex SegmentRegex();

    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "project" }, new[] { "dry-run" }, forwardUnknown: false, console, "generate");
        if (reader is null) return ExitCodes.Usage;
        var given = reader.Positionals.ToList();
        if (given.Count > 0 && !Kinds.Contains(given[0]))
        {
            var near = Kinds.Where(k => Words.Distance(k, given[0].ToLowerInvariant()) <= 2).ToList();
            console.Error(L.T($"'{given[0]}' cannot be generated.", $"'{given[0]}' tidak bisa dibuat."),
                (near.Count > 0 ? L.T($"did you mean '{near[0]}'? ", $"maksudmu '{near[0]}'? ") : "")
                + L.T("pick one of: ", "pilih salah satu: ") + string.Join(", ", Kinds) + ".");
            return ExitCodes.Usage;
        }

        var project = FindProject(reader.Value("project"), console);
        if (project is null) return ExitCodes.Usage;
        if (ReadProject(project, console) is not { } info) return ExitCodes.Failure;

        if (console.Interactive && given.Count == 0)
        {
            var offered = Kinds.Where(k => Refusal(k, info.Kind) is null).ToList();
            if (offered.Count > 0)
            {
                int choice = Prompt.Choose(console, L.T("What do you want to create?", "Mau membuat apa?"), offered.Select(k => (k, Describe(k))).ToList());
                if (choice >= 0) given.Add(offered[choice]);
            }
        }
        if (console.Interactive && given.Count == 1 && Refusal(given[0], info.Kind) is null)
        {
            var asked = Prompt.Text(console, L.T("Name (for example Todo or Billing/Invoice): ", "Nama (misalnya Todo atau Billing/Invoice): "), n => NameProblem(n, given[0]));
            if (asked is not null) given.Add(asked);
        }
        if (given.Count != 2)
        {
            console.Error(L.T($"Usage: generate <{string.Join('|', Kinds)}> <name>.", $"Pemakaian: generate <{string.Join('|', Kinds)}> <nama>."),
                L.T($"example: {ProductInfo.CommandName} generate model Todo", $"contoh: {ProductInfo.CommandName} generate model Todo"));
            return ExitCodes.Usage;
        }

        string kind = given[0];
        if (Refusal(kind, info.Kind) is { } refusal)
        {
            console.Error(refusal.Message, refusal.Next);
            return ExitCodes.Usage;
        }
        if (NameProblem(given[1], kind) is { } problem)
        {
            console.Error(problem, L.T("use letters and digits, with '/' for your own folder: Todo, Billing/Invoice.", "gunakan huruf dan angka, dengan '/' untuk foldermu sendiri: Todo, Billing/Invoice."));
            return ExitCodes.Usage;
        }

        var segments = given[1].Replace('\\', '/').Split('/').Select(Pascal).ToList();
        string name = Bare(segments[^1], kind);
        segments[^1] = name;
        // 'Todo' lives in Todo/; 'Billing/Invoice' lives in Billing/, the folder that was asked for.
        var folder = segments.Count == 1 ? segments : segments.Take(segments.Count - 1).ToList();

        string root = Path.GetDirectoryName(project)!;
        bool wired = info.Kind is ProjectKind.Api or ProjectKind.Worker;
        if (wired && kind != "model" && (!File.Exists(Path.Combine(root, "cure", "CureWire.cs")) || !Imports(project, "Cure.App.targets")))
        {
            console.Error(L.T("This project was made by an older cure: it cannot register services yet.", "Proyek ini dibuat cure versi lama: belum bisa mendaftarkan service."),
                L.T($"run '{ProductInfo.CommandName} upgrade' in this project, then try again.", $"jalankan '{ProductInfo.CommandName} upgrade' di proyek ini, lalu coba lagi."));
            return ExitCodes.Usage;
        }
        if (kind is "model" or "feature" && info.Namespace.Split('.').Contains(name))
        {
            console.Error(L.T($"The project's own namespace is '{info.Namespace}', so a type called '{name}' would be confused with it.", $"Namespace proyek ini '{info.Namespace}', jadi tipe bernama '{name}' akan tertukar dengannya."),
                L.T($"pick another name, for example {name}Item.", $"pilih nama lain, misalnya {name}Item."));
            return ExitCodes.Usage;
        }

        var pieces = Pieces(kind, name, info, Directory.Exists(Path.Combine(root, "web")) && File.Exists(Path.Combine(root, "web", "package.json")));
        string directory = Path.Combine(new[] { root }.Concat(folder).ToArray());
        string Shown(Piece piece) => string.Join('/', folder) + "/" + piece.FileName;

        // Everything is checked before anything is written: all the files, or none.
        foreach (var piece in pieces)
        {
            if (File.Exists(Path.Combine(directory, piece.FileName)))
            {
                console.Error(L.T($"{Shown(piece)} already exists. Nothing was written.", $"{Shown(piece)} sudah ada. Tidak ada yang ditulis."),
                    kind == "feature"
                        ? L.T("create the missing parts one by one: model, service, and so on.", "buat bagian yang belum ada satu per satu: model, service, dan seterusnya.")
                        : L.T("pick another name, or edit the file that is there.", "pilih nama lain, atau sunting berkas yang sudah ada."));
                return ExitCodes.Usage;
            }
            if (FindType(root, piece.TypeName) is { } elsewhere)
            {
                console.Error(L.T($"'{piece.TypeName}' is already declared in {elsewhere}. Nothing was written.", $"'{piece.TypeName}' sudah dideklarasikan di {elsewhere}. Tidak ada yang ditulis."),
                    L.T("all files of a project share one namespace, so a type name is used once. Pick another name.", "semua berkas proyek berbagi satu namespace, jadi satu nama tipe dipakai sekali. Pilih nama lain."));
                return ExitCodes.Usage;
            }
        }

        bool dry = reader.Flag("dry-run");
        foreach (var piece in pieces)
        {
            if (!dry)
            {
                Directory.CreateDirectory(directory);
                using var stream = new FileStream(Path.Combine(directory, piece.FileName), FileMode.CreateNew, FileAccess.Write);
                stream.Write(new UTF8Encoding(false).GetBytes(piece.Text));
            }
            console.Plain((dry ? L.T("would create  ", "akan membuat  ") : L.T("created  ", "dibuat  ")) + Shown(piece));
        }
        if (dry)
        {
            console.Plain(L.T("Nothing was written (--dry-run).", "Tidak ada yang ditulis (--dry-run)."));
            return ExitCodes.Ok;
        }

        if (kind is "model" or "feature" && HidesPlatformType(name) is { } hidden)
            console.Warn(L.T($"inside this project '{name}' now means your type, not {hidden}. Write {hidden} in full where you need it, or pick another name.",
                $"di dalam proyek ini '{name}' sekarang berarti tipemu, bukan {hidden}. Tulis {hidden} lengkap bila membutuhkannya, atau pilih nama lain."));
        foreach (var line in After(kind, name, info.Kind)) console.Plain(line);
        return ExitCodes.Ok;
    }

    // ---- what fits where ---------------------------------------------------------------------------

    private static bool Fits(string kind, ProjectKind project) => kind switch
    {
        "model" or "service" => project != ProjectKind.Test,
        "endpoint" => project == ProjectKind.Api,
        "worker" => project is ProjectKind.Api or ProjectKind.Worker,
        "command" => project == ProjectKind.Console,
        "feature" => project is ProjectKind.Api or ProjectKind.Worker or ProjectKind.Console,
        _ => false,
    };

    private static (string Message, string Next)? Refusal(string kind, ProjectKind project)
    {
        if (project == ProjectKind.Test)
            return (L.T("This is a test project.", "Ini proyek tes."), L.T("run the command in the folder of the application.", "jalankan perintahnya di folder aplikasinya."));
        if (Fits(kind, project)) return null;
        string what = project switch
        {
            ProjectKind.Api => L.T("an API", "API"),
            ProjectKind.Worker => L.T("a worker", "worker"),
            ProjectKind.Console => L.T("a command-line program", "program baris perintah"),
            ProjectKind.Desktop => L.T("a desktop program", "program desktop"),
            _ => L.T("a library", "pustaka"),
        };
        var possible = Kinds.Where(k => Fits(k, project));
        return (L.T($"'{kind}' does not fit here: this project is {what}.", $"'{kind}' tidak cocok di sini: proyek ini {what}."),
            L.T("here you can create: ", "di sini bisa dibuat: ") + string.Join(", ", possible) + ".");
    }

    private static string Describe(string kind) => kind switch
    {
        "model" => L.T("a record: the data", "record: datanya"),
        "service" => L.T("a class that does the work", "class yang mengerjakan urusannya"),
        "endpoint" => L.T("the HTTP addresses", "alamat HTTP-nya"),
        "worker" => L.T("a background service", "layanan latar"),
        "command" => L.T("a command of the program", "perintah pada program"),
        _ => L.T("all the parts together", "semua bagiannya sekaligus"),
    };

    private static IEnumerable<string> After(string kind, string name, ProjectKind project)
    {
        bool wired = project is ProjectKind.Api or ProjectKind.Worker;
        if (kind is "service" or "endpoint" or "worker" or "feature" && wired)
            yield return L.T("Registered at build time; Program.cs does not change.", "Terdaftar saat build; Program.cs tidak berubah.");
        else if (kind == "service")
            yield return L.T($"This kind of project has no container: use it with 'new {name}Service()'.", $"Proyek jenis ini tidak memakai container: pakai dengan 'new {name}Service()'.");
        else if (kind is "command" or "feature")
            yield return L.T($"Call it from Program.cs:  return {name}Command.Run(args);", $"Panggil dari Program.cs:  return {name}Command.Run(args);");
    }

    // ---- names -------------------------------------------------------------------------------------

    private static string? NameProblem(string text, string kind)
    {
        var segments = text.Replace('\\', '/').Split('/');
        foreach (var segment in segments)
            if (!SegmentRegex().IsMatch(segment))
                return L.T($"'{text}' is not a valid name.", $"'{text}' bukan nama yang sah.");
        if (Bare(Pascal(segments[^1]), kind).Length == 0) return L.T($"'{text}' is not a valid name.", $"'{text}' bukan nama yang sah.");
        string top = segments.Length == 1 ? Bare(Pascal(segments[0]), kind) : segments[0];
        if (Reserved.Contains(top, StringComparer.OrdinalIgnoreCase))
            return L.T($"The folder '{top}' is reserved in a Cure project, so its files would not be compiled.", $"Folder '{top}' dicadangkan di proyek Cure, jadi berkasnya tidak akan dikompilasi.");
        return null;
    }

    /// <summary>todo-item becomes TodoItem. Only the first letter of each part changes.</summary>
    internal static string Pascal(string segment) =>
        string.Concat(segment.Split('-', '_').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    /// <summary>'service TodoService' means the same as 'service Todo'.</summary>
    private static string Bare(string name, string kind)
    {
        string suffix = kind switch { "service" => "Service", "endpoint" => "Endpoints", "worker" => "Worker", "command" => "Command", _ => "" };
        return suffix.Length > 0 && name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
    }

    /// <summary>TodoItem becomes todo-item, for an address.</summary>
    internal static string Kebab(string name) => Regex.Replace(name, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", "-").ToLowerInvariant();

    /// <summary>The type of the usual implicit usings that a model of this name would hide.</summary>
    private static string? HidesPlatformType(string name) =>
        new[] { "System", "System.IO", "System.Threading", "System.Threading.Tasks", "System.Collections.Generic" }
            .Select(ns => ns + "." + name).FirstOrDefault(full => typeof(object).Assembly.GetType(full) is { IsPublic: true });

    // ---- the project -------------------------------------------------------------------------------

    /// <summary>Like the other commands, but also from a folder inside the project.</summary>
    internal static string? FindProject(string? explicitPath, CureConsole console)
    {
        if (explicitPath is not null) return CliApp.FindProject(explicitPath, console);
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
            if (dir.GetFiles("*.csproj").Length > 0) return CliApp.FindProject(dir.FullName, console);
        return CliApp.FindProject(null, console);
    }

    internal static (ProjectKind Kind, string Namespace)? ReadProject(string path, CureConsole console)
    {
        try
        {
            using var xml = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var doc = XDocument.Load(xml);
            string? Property(string name) => doc.Descendants().LastOrDefault(e => e.Name.LocalName == name && e.Parent?.Name.LocalName == "PropertyGroup")?.Value.Trim();
            string sdk = (string?)doc.Root?.Attribute("Sdk") ?? "";
            string output = Property("OutputType") ?? "";
            bool test = string.Equals(Property("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase)
                || doc.Descendants().Any(e => e.Name.LocalName == "PackageReference" && (string?)e.Attribute("Include") == "Microsoft.NET.Test.Sdk");
            var kind = test ? ProjectKind.Test
                : sdk.StartsWith("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) ? ProjectKind.Api
                : sdk.StartsWith("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase) ? ProjectKind.Worker
                : output.Equals("WinExe", StringComparison.OrdinalIgnoreCase) ? ProjectKind.Desktop
                : output.Equals("Exe", StringComparison.OrdinalIgnoreCase) ? ProjectKind.Console
                : ProjectKind.Library;
            string ns = Property("RootNamespace") is { Length: > 0 } root && !root.Contains('$', StringComparison.Ordinal)
                ? root : Regex.Replace(Path.GetFileNameWithoutExtension(path), "[^A-Za-z0-9_.]", "_");
            return (kind, ns);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            console.Error(L.T($"Could not read {path}: {ex.Message}", $"Tidak bisa membaca {path}: {ex.Message}"),
                L.T("fix the project file, then run the command again.", "perbaiki berkas proyek, lalu jalankan lagi perintahnya."));
            return null;
        }
    }

    /// <summary>The project file that already declares this type, relative to the project; null when there is none.</summary>
    private static string? FindType(string root, string typeName)
    {
        var declaration = new Regex($@"^[^/""\r\n]*\b(class|record|struct|interface|enum)\s+(class\s+|struct\s+)?{Regex.Escape(typeName)}\b", RegexOptions.Multiline);
        return Sources(root).FirstOrDefault(file => declaration.IsMatch(File.ReadAllText(file))) is { } found
            ? Path.GetRelativePath(root, found).Replace('\\', '/') : null;
    }

    /// <summary>True when the project file, or a Directory.Build file above it, imports this file of cure/.</summary>
    internal static bool Imports(string project, string name)
    {
        if (File.ReadAllText(project).Contains(name, StringComparison.Ordinal)) return true;
        for (var dir = new FileInfo(project).Directory; dir is not null; dir = dir.Parent)
            if (dir.GetFiles("Directory.Build.*").Any(f => File.ReadAllText(f.FullName).Contains(name, StringComparison.Ordinal))) return true;
        return false;
    }

    /// <summary>The C# files that belong to the project itself.</summary>
    internal static IEnumerable<string> Sources(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            foreach (var file in Directory.GetFiles(directory, "*.cs")) yield return file;
            foreach (var child in Directory.GetDirectories(directory))
            {
                string leaf = Path.GetFileName(child);
                if (leaf.StartsWith('.') || directory == root && Reserved.Contains(leaf, StringComparer.OrdinalIgnoreCase)) continue;
                // A nested project has its own types.
                if (Directory.GetFiles(child, "*.csproj").Length == 0) pending.Push(child);
            }
        }
    }

    // ---- the files ---------------------------------------------------------------------------------

    private static List<Piece> Pieces(string kind, string name, (ProjectKind Kind, string Namespace) project, bool frontEnd)
    {
        bool feature = kind == "feature";
        var pieces = new List<Piece>();
        string head = $"namespace {project.Namespace};\n\n";
        if (kind == "model" || feature)
            pieces.Add(new($"{name}.cs", name, head + $"public record {name}(int Id);\n"));

        if (kind == "service" || feature)
        {
            string mark = project.Kind switch
            {
                ProjectKind.Api => "[Service(ServiceLifetime.Scoped)]\n",
                // Workers live as long as the program, so what they use does too.
                ProjectKind.Worker => "[Service(ServiceLifetime.Singleton)]\n",
                _ => "",
            };
            // A scoped service is new for every request, so a list kept in it would always be empty.
            string body = !feature ? ""
                : project.Kind == ProjectKind.Api ? $"    public IEnumerable<{name}> All() => [];\n"
                : $"    private readonly List<{name}> _items = [];\n\n    public IReadOnlyList<{name}> All() => _items;\n";
            pieces.Add(new($"{name}Service.cs", name + "Service", head + mark + $"public sealed class {name}Service\n{{\n{body}}}\n"));
        }

        if (kind == "endpoint" || feature && project.Kind == ProjectKind.Api)
        {
            // Vite forwards /api to the program during development.
            string route = (frontEnd ? "/api/" : "/") + Kebab(name);
            string map = feature
                ? $"        app.MapGet(\"{route}\", ({name}Service service) => service.All());\n"
                : $"        app.MapGet(\"{route}\", () => \"{name}\");\n";
            pieces.Add(new($"{name}Endpoints.cs", name + "Endpoints", head
                + $"[Endpoints]\npublic static class {name}Endpoints\n{{\n    public static void Map(IEndpointRouteBuilder app)\n    {{\n{map}    }}\n}}\n"));
        }

        if (kind == "worker" || feature && project.Kind == ProjectKind.Worker)
        {
            string service = feature ? $"{name}Service service, " : "";
            string log = feature ? "int count = service.All().Count;\n                LogRun(logger, count);" : "LogRun(logger);";
            string message = feature ? $"\"{name}: {{Count}}\")]\n    private static partial void LogRun(ILogger logger, int count);" : $"\"{name} ran\")]\n    private static partial void LogRun(ILogger logger);";
            pieces.Add(new($"{name}Worker.cs", name + "Worker", head + $$"""
                [Worker]
                public sealed partial class {{name}}Worker({{service}}ILogger<{{name}}Worker> logger) : BackgroundService
                {
                    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
                    {
                        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
                        try
                        {
                            while (await timer.WaitForNextTickAsync(stoppingToken))
                            {
                                {{log}}
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Stopped because the host is shutting down: not a failure.
                        }
                    }

                    [LoggerMessage(Level = LogLevel.Information, Message = {{message}}
                }

                """.ReplaceLineEndings("\n")));
        }

        if (kind == "command" || feature && project.Kind == ProjectKind.Console)
        {
            string body = feature
                ? $"        var service = new {name}Service();\n        Console.WriteLine($\"{name}: {{service.All().Count}}\");\n"
                : $"        Console.WriteLine($\"{name}: {{args.Length}} argument(s)\");\n";
            pieces.Add(new($"{name}Command.cs", name + "Command", head
                + $"public static class {name}Command\n{{\n    /// <returns>The exit code of the program.</returns>\n    public static int Run(string[] args)\n    {{\n{body}        return 0;\n    }}\n}}\n"));
        }
        return pieces;
    }
}
