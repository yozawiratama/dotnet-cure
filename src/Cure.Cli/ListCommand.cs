using System.Xml;
using System.Xml.Linq;
using Cure.Core;

namespace Cure.Cli;

/// <summary>
/// 'cure list': the packages in this project, read from the project file (no network, no restore).
/// 'cure list --all': every short name this Cure version knows, marked when the project has it.
/// </summary>
public static class ListCommand
{
    public sealed record Package(string Id, string Version);

    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "project" }, new[] { "all" }, forwardUnknown: false, console, "list");
        if (reader is null) return ExitCodes.Usage;
        if (reader.Positionals.Count > 0)
        {
            console.Error(L.T($"'{ProductInfo.CommandName} list' takes no name.", $"'{ProductInfo.CommandName} list' tidak menerima nama."),
                L.T($"run '{ProductInfo.CommandName} list' or '{ProductInfo.CommandName} list --all'.", $"jalankan '{ProductInfo.CommandName} list' atau '{ProductInfo.CommandName} list --all'."));
            return ExitCodes.Usage;
        }

        if (reader.Flag("all"))
            return PrintAll(console, reader.Value("project"));

        var project = CliApp.FindProject(reader.Value("project"), console);
        if (project is null) return ExitCodes.Usage;
        var packages = ReadPackages(project, console);
        if (packages is null) return ExitCodes.Failure;

        string file = Path.GetFileName(project);
        if (packages.Count == 0)
        {
            console.Plain(L.T($"No packages in {file} yet.", $"Belum ada paket di {file}."));
            console.Plain(L.T($"Add one with '{ProductInfo.CommandName} add <name>'; see the short names with '{ProductInfo.CommandName} list --all'.",
                $"Tambah dengan '{ProductInfo.CommandName} add <nama>'; lihat nama pendek dengan '{ProductInfo.CommandName} list --all'."));
            return ExitCodes.Ok;
        }

        console.Plain(L.T($"Packages in {file}:", $"Paket di {file}:"));
        var rows = packages.Select(p => (IReadOnlyList<string>)new[] { p.Id, p.Version, AliasOf(p.Id) ?? "-" }).ToList();
        foreach (var line in Words.Table(new[] { L.T("Package", "Paket"), L.T("Version", "Versi"), L.T("Short name", "Nama pendek") }, rows))
            console.Plain(line);
        return ExitCodes.Ok;
    }

    /// <summary>The short-name table. Works outside a project too; then nothing is marked.</summary>
    public static int PrintAll(CureConsole console, string? explicitProject)
    {
        // An explicit --project that is wrong is an error; no project in the working folder is not.
        string? project = explicitProject is not null
            ? CliApp.FindProject(explicitProject, console)
            : CliApp.FindProject(null, new CureConsole(TextWriter.Null, TextWriter.Null));
        if (explicitProject is not null && project is null) return ExitCodes.Usage;

        IReadOnlyList<Package> packages = Array.Empty<Package>();
        if (project is not null)
        {
            var read = ReadPackages(project, console);
            if (read is null) return ExitCodes.Failure;
            packages = read;
        }

        console.Plain(L.T($"Short names in {ProductInfo.CommandName} {ProductInfo.Version}:", $"Nama pendek di {ProductInfo.CommandName} {ProductInfo.Version}:"));
        var rows = new List<IReadOnlyList<string>>();
        int present = 0;
        foreach (var (alias, id) in AddCommand.Aliases)
        {
            var have = packages.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            if (have is not null) present++;
            rows.Add(new[] { have is not null ? "[x]" : "[ ]", alias, id, have?.Version ?? "" });
        }
        foreach (var line in Words.Table(new[] { "", L.T("Short name", "Nama pendek"), L.T("Package", "Paket"), L.T("Version", "Versi") }, rows))
            console.Plain(line);

        console.Plain("");
        if (project is null)
        {
            console.Plain(L.T("No project in this folder, so nothing is marked.", "Tidak ada proyek di folder ini, jadi tidak ada yang ditandai."));
        }
        else
        {
            string file = Path.GetFileName(project);
            console.Plain(L.T($"[x] = already in {file} ({present} of {AddCommand.Aliases.Count}).", $"[x] = sudah ada di {file} ({present} dari {AddCommand.Aliases.Count})."));
            int others = packages.Count(p => AliasOf(p.Id) is null);
            if (others > 0)
                console.Plain(L.T($"{others} other package(s) in {file} have no short name: see '{ProductInfo.CommandName} list'.",
                    $"{others} paket lain di {file} tidak punya nama pendek: lihat '{ProductInfo.CommandName} list'."));
        }
        console.Plain(L.T($"Add one with '{ProductInfo.CommandName} add <short name>'.", $"Tambah dengan '{ProductInfo.CommandName} add <nama pendek>'."));
        return ExitCodes.Ok;
    }

    private static string? AliasOf(string packageId) =>
        AddCommand.Aliases.Where(a => string.Equals(a.PackageId, packageId, StringComparison.OrdinalIgnoreCase)).Select(a => a.Alias).FirstOrDefault();

    /// <summary>PackageReference items written in the project file itself, in file order.</summary>
    public static IReadOnlyList<Package>? ReadPackages(string projectPath, CureConsole console)
    {
        try
        {
            // The project file is the user's own; DTDs stay off so it cannot pull in anything else.
            using var xml = XmlReader.Create(projectPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var doc = XDocument.Load(xml);
            return doc.Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Select(e => new Package(
                    (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update") ?? "",
                    (string?)e.Attribute("Version") ?? e.Elements().FirstOrDefault(c => c.Name.LocalName == "Version")?.Value ?? "-"))
                .Where(p => p.Id.Length > 0)
                .ToList();
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            console.Error(L.T($"Could not read {projectPath}: {ex.Message}", $"Tidak bisa membaca {projectPath}: {ex.Message}"),
                L.T("fix the project file, then run the command again.", "perbaiki berkas proyek, lalu jalankan lagi perintahnya."));
            return null;
        }
    }
}
