using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Cure.Core;

namespace Cure.Cli;

/// <summary>
/// 'cure upgrade': gives an existing project the cure/ folder of this version. The old folder is
/// moved aside, never deleted. The project file only ever gains missing import lines, and only
/// after they were shown and accepted. No other file is touched.
/// </summary>
public static class UpgradeCommand
{
    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "project" }, new[] { "dry-run", "yes" }, forwardUnknown: false, console, "upgrade");
        if (reader is null) return ExitCodes.Usage;
        if (reader.Positionals.Count > 0)
        {
            console.Error(L.T("Usage: upgrade [--project <csproj>] [--dry-run] [--yes].", "Pemakaian: upgrade [--project <csproj>] [--dry-run] [--yes]."),
                L.T($"to add or change a package, use '{ProductInfo.CommandName} add'.", $"untuk menambah atau mengganti paket, pakai '{ProductInfo.CommandName} add'."));
            return ExitCodes.Usage;
        }

        var project = GenerateCommand.FindProject(reader.Value("project"), console);
        if (project is null) return ExitCodes.Usage;
        if (GenerateCommand.ReadProject(project, console) is not { } info) return ExitCodes.Failure;

        string root = Path.GetDirectoryName(project)!;
        string folder = Path.Combine(root, "cure"), artifacts = Path.Combine(root, "artifacts");
        string projectText = File.ReadAllText(project);
        bool present = Directory.Exists(folder);

        if (info.Kind == GenerateCommand.ProjectKind.Test || !present && !projectText.Contains("Cure.Quality.props", StringComparison.Ordinal))
        {
            console.Error(L.T($"{Path.GetFileName(project)} was not made by '{ProductInfo.CommandName} new'. Nothing was changed.", $"{Path.GetFileName(project)} tidak dibuat oleh '{ProductInfo.CommandName} new'. Tidak ada yang diubah."),
                L.T("run the command in the folder of the application.", "jalankan perintahnya di folder aplikasinya."));
            return ExitCodes.Usage;
        }
        // A link would let the move reach files outside the project.
        foreach (var path in new[] { folder, artifacts })
            if (IsLink(path))
            {
                console.Error(L.T($"{path} is a link to another place. Nothing was changed.", $"{path} adalah tautan ke tempat lain. Tidak ada yang diubah."),
                    L.T("replace the link with a real folder, then run the command again.", "ganti tautannya dengan folder sungguhan, lalu jalankan lagi perintahnya."));
                return ExitCodes.Failure;
            }

        var recorded = present ? CureFolder.ReadLock(folder) : null;
        if (recorded?.Revision > CureFolder.Revision)
        {
            console.Error(L.T("The cure/ folder of this project was written by a newer cure. Nothing was changed.", "Folder cure/ proyek ini ditulis oleh cure yang lebih baru. Tidak ada yang diubah."),
                L.T("update the 'cure' tool, then run the command again.", "perbarui alat 'cure', lalu jalankan lagi perintahnya."));
            return ExitCodes.Usage;
        }

        var wanted = CureFolder.Hashes(CureFolder.AssetsDirectory);
        var current = present ? CureFolder.Hashes(folder) : new SortedDictionary<string, string>(StringComparer.Ordinal);
        var changes = wanted.Where(w => !current.TryGetValue(w.Key, out var hash) || hash != w.Value)
            .Select(w => (w.Key, New: !current.ContainsKey(w.Key))).ToList();
        // With a record: what differs from it was edited or added. Without one only added files are certain.
        var own = recorded is null
            ? current.Keys.Where(name => !wanted.ContainsKey(name)).ToList()
            : current.Where(c => !recorded.Files.TryGetValue(c.Key, out var hash) || hash != c.Value)
                .Where(c => !wanted.TryGetValue(c.Key, out var hash) || hash != c.Value).Select(c => c.Key).ToList();
        bool replace = changes.Count > 0 || current.Keys.Any(name => !wanted.ContainsKey(name));
        var lines = MissingImports(project, info.Kind);
        bool dry = reader.Flag("dry-run");

        if (!replace && recorded is not null && lines.Count == 0)
        {
            console.Plain(L.T("This project is up to date. Nothing was changed.", "Proyek ini sudah terbaru. Tidak ada yang diubah."));
            TellAboutHost(root, info.Kind, console);
            return ExitCodes.Ok;
        }

        // The old folder holds C# files, so its new place must be one the project does not compile.
        if (replace && present && !projectText.Contains("artifacts", StringComparison.Ordinal))
        {
            console.Error(L.T("The project file does not exclude artifacts/, so a copy of the old cure/ folder there would be compiled. Nothing was changed.", "Berkas proyek tidak mengecualikan artifacts/, jadi salinan folder cure/ lama di sana akan ikut dikompilasi. Tidak ada yang diubah."),
                L.T(@"add artifacts\** to <DefaultItemExcludes> in the project file, then run the command again.", @"tambahkan artifacts\** ke <DefaultItemExcludes> di berkas proyek, lalu jalankan lagi perintahnya."));
            return ExitCodes.Usage;
        }

        foreach (var (name, isNew) in changes)
            console.Plain((dry ? isNew ? L.T("would add     ", "akan menambah  ") : L.T("would update  ", "akan mengganti ")
                : isNew ? L.T("added    ", "ditambah  ") : L.T("updated  ", "diganti   ")) + "cure/" + name);
        foreach (var name in current.Keys.Where(name => !wanted.ContainsKey(name) && !own.Contains(name)))
            console.Plain((dry ? L.T("would remove  ", "akan melepas   ") : L.T("removed  ", "dilepas   ")) + "cure/" + name);
        if (!replace && recorded is null)
            console.Plain((dry ? L.T("would add     ", "akan menambah  ") : L.T("added    ", "ditambah  ")) + "cure/" + CureFolder.LockName);
        if (own.Count > 0)
            console.Warn(L.T($"you edited or added these files in cure/; your version is kept only in the backup: {string.Join(", ", own)}.",
                $"kamu menyunting atau menambah berkas ini di cure/; versimu hanya tersimpan di cadangan: {string.Join(", ", own)}."));
        else if (replace && present && recorded is null)
            console.Plain(L.T("This project has no record of what Cure wrote, so an edit of yours in cure/ cannot be recognised. The backup has it.",
                "Proyek ini tidak punya catatan isi yang ditulis Cure, jadi suntinganmu di cure/ tidak bisa dikenali. Cadangannya menyimpannya."));

        if (present && (recorded?.Revision ?? 0) < UnusedCodeRevision)
            console.Plain(L.T("New in this version: unused code gives a warning in a build, and 'publish' refuses it. Remove it, or set <CureUnusedCode>false</CureUnusedCode> in the project file.",
                "Baru di versi ini: kode yang tidak terpakai memberi peringatan saat build, dan 'publish' menolaknya. Hapus, atau tulis <CureUnusedCode>false</CureUnusedCode> di berkas proyek."));

        if (!dry)
        {
            if (replace || !present)
            {
                if (Replace(root, folder, artifacts, present, console) is not { } backup) return ExitCodes.Failure;
                if (backup.Length > 0)
                    console.Plain(L.T($"The old folder is in {backup}. To go back, put it in the place of cure/.", $"Folder lamanya ada di {backup}. Untuk kembali, taruh folder itu di tempat cure/."));
            }
            else if (recorded is null || recorded.Revision != CureFolder.Revision)
                CureFolder.WriteLock(folder);
        }

        if (lines.Count > 0 && !AddImports(project, projectText, lines, dry, reader.Flag("yes"), console)) return ExitCodes.Failure;
        TellAboutHost(root, info.Kind, console);
        console.Plain(dry ? L.T("Nothing was written (--dry-run).", "Tidak ada yang ditulis (--dry-run).")
            : L.T($"Done. Now run '{ProductInfo.CommandName} build': newer checks may find something an older cure did not.", $"Selesai. Sekarang jalankan '{ProductInfo.CommandName} build': pemeriksaan baru bisa menemukan yang dulu terlewat."));
        return ExitCodes.Ok;
    }

    /// <summary>The first cure/ folder that refuses unused code: an older project may stop publishing.</summary>
    private const int UnusedCodeRevision = 3;

    private static bool IsLink(string path) => Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null;

    // ---- the folder --------------------------------------------------------------------------------

    /// <summary>Returns where the old folder went ("" when there was none), or null when nothing changed.</summary>
    private static string? Replace(string root, string folder, string artifacts, bool present, CureConsole console)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string backup = Path.Combine(artifacts, "cure-backup-" + stamp);
        for (int i = 2; Directory.Exists(backup); i++) backup = Path.Combine(artifacts, $"cure-backup-{stamp}-{i}");
        // Written beside the target first, so the two moves are the only moment something can go wrong.
        string staged = Path.Combine(artifacts, "cure-new-" + Guid.NewGuid().ToString("N")[..8]);
        bool moved = false;
        try
        {
            CureFolder.Write(staged);
            if (present)
            {
                Directory.Move(folder, backup);
                moved = true;
            }
            Directory.Move(staged, folder);
            return present ? Path.GetRelativePath(root, backup).Replace('\\', '/') : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string state = L.T("Nothing was changed.", "Tidak ada yang diubah.");
            try
            {
                if (moved) Directory.Move(backup, folder);
                if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
                state = Directory.Exists(folder)
                    ? L.T($"cure/ is unchanged; {staged} can be deleted.", $"cure/ tidak berubah; {staged} boleh dihapus.")
                    : L.T($"The old folder is in {backup}: move it back to {folder}.", $"Folder lamanya ada di {backup}: pindahkan kembali ke {folder}.");
            }
            console.Error(L.T($"The cure/ folder could not be replaced: {ex.Message} ", $"Folder cure/ tidak bisa diganti: {ex.Message} ") + state,
                L.T($"stop '{ProductInfo.CommandName} dev' and close programs that have files in cure/ open, then try again.", $"hentikan '{ProductInfo.CommandName} dev' dan tutup program yang membuka berkas di cure/, lalu coba lagi."));
            return null;
        }
    }

    // ---- the project file --------------------------------------------------------------------------

    /// <summary>The files of cure/ that this kind of project uses but does not import.</summary>
    private static List<string> MissingImports(string project, GenerateCommand.ProjectKind kind)
    {
        var needed = new List<string> { "Cure.App.targets" };
        if (kind == GenerateCommand.ProjectKind.Api) needed.Add("Cure.Web.targets");
        return needed.Where(name => !GenerateCommand.Imports(project, name))
            .Select(name => $"  <Import Project=\"cure\\{name}\" Condition=\"Exists('cure\\{name}')\" />").ToList();
    }

    private static bool AddImports(string project, string text, List<string> lines, bool dry, bool yes, CureConsole console)
    {
        string file = Path.GetFileName(project);
        console.Plain(L.T($"{file} needs {(lines.Count == 1 ? "this line" : "these lines")}:", $"{file} butuh baris ini:"));
        foreach (var line in lines) console.Plain(line);
        if (dry) return true;
        if (!yes && !(console.Interactive && Agreed(file, console)))
        {
            console.Warn(L.T($"{file} was not changed. Until the lines are there, the new parts of cure/ do nothing in this project.", $"{file} tidak diubah. Sebelum barisnya ada, bagian baru cure/ belum bekerja di proyek ini."));
            console.Plain(L.T($"Add them before </Project>, or run '{ProductInfo.CommandName} upgrade --yes'.", $"Tambahkan sebelum </Project>, atau jalankan '{ProductInfo.CommandName} upgrade --yes'."));
            return true;
        }

        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string block = string.Concat(lines.Select(l => l + newline));
        // After the last import of cure/ that comes below the properties; otherwise at the end.
        var last = Regex.Matches(text, @"^[ \t]*<Import\s[^>]*cure[\\/]Cure\.(AutoImport|App)\.targets[^>]*/>[ \t]*\r?\n", RegexOptions.Multiline).LastOrDefault();
        int at = last is not null ? last.Index + last.Length : text.LastIndexOf("</Project>", StringComparison.Ordinal);
        string changed = at < 0 ? text : text.Insert(at, block);
        try
        {
            if (at < 0 || XDocument.Parse(changed).Descendants().Count(e => e.Name.LocalName == "Import") < lines.Count)
                throw new XmlException("the lines did not become part of the project");
            var bytes = File.ReadAllBytes(project);
            bool mark = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            File.WriteAllText(project, changed, new UTF8Encoding(mark));
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            console.Error(L.T($"Could not change {file}: {ex.Message}", $"Tidak bisa mengubah {file}: {ex.Message}"),
                L.T("add the lines by hand, before </Project>.", "tambahkan barisnya dengan tangan, sebelum </Project>."));
            return false;
        }
        console.Plain(L.T($"updated  {file}", $"diganti   {file}"));
        return true;
    }

    private static bool Agreed(string file, CureConsole console)
    {
        var answer = Prompt.Text(console, L.T($"Add to {file}? (y/n): ", $"Tambahkan ke {file}? (y/t): "),
            a => a.ToLowerInvariant() is "y" or "yes" or "ya" or "n" or "no" or "t" or "tidak" ? null : L.T("answer y or n.", "jawab y atau t."));
        return answer?.ToLowerInvariant() is "y" or "yes" or "ya";
    }

    // ---- the host ----------------------------------------------------------------------------------

    /// <summary>Program.cs is the user's: when it builds its own host, that is said, not changed.</summary>
    private static void TellAboutHost(string root, GenerateCommand.ProjectKind kind, CureConsole console)
    {
        if (kind is not (GenerateCommand.ProjectKind.Api or GenerateCommand.ProjectKind.Worker)) return;
        if (GenerateCommand.Sources(root).Any(f => Regex.IsMatch(File.ReadAllText(f), @"\bCureApp\b"))) return;
        console.Plain(L.T("Program.cs builds its own host. That keeps working, but [Service], [Worker] and [Endpoints] need 'CureApp.Build(args)' there.",
            "Program.cs membangun host-nya sendiri. Itu tetap bekerja, tetapi [Service], [Worker] dan [Endpoints] butuh 'CureApp.Build(args)' di sana."));
    }
}
