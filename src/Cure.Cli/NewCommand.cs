using System.Text.RegularExpressions;
using Cure.Core;

namespace Cure.Cli;

public static partial class NewCommand
{
    private static readonly string[] Kinds = { "api", "worker", "console" };

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_.-]*$")]
    private static partial Regex NameRegex();

    public static string AssetsRoot => Path.Combine(AppContext.BaseDirectory, "assets");

    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "output" }, new[] { "autoimport", "no-autoimport" }, forwardUnknown: false, console, "new");
        if (reader is null) return ExitCodes.Usage;
        if (reader.Positionals.Count != 2)
        {
            console.Error(L.T("Usage: new <api|worker|console> <name>.", "Pemakaian: new <api|worker|console> <nama>."),
                L.T($"example: {ProductInfo.CommandName} new api my-service", $"contoh: {ProductInfo.CommandName} new api my-service"));
            return ExitCodes.Usage;
        }

        string kind = reader.Positionals[0], name = reader.Positionals[1];
        if (!Kinds.Contains(kind))
        {
            console.Error(L.T($"Unknown project kind '{kind}'.", $"Jenis proyek '{kind}' tidak dikenal."),
                L.T("pick one of: api, worker, console.", "pilih salah satu: api, worker, console."));
            return ExitCodes.Usage;
        }
        if (!NameRegex().IsMatch(name))
        {
            console.Error(L.T($"Project name '{name}' is not valid.", $"Nama proyek '{name}' tidak sah."),
                L.T("use letters, digits, dots, underscores, or hyphens; start with a letter.", "gunakan huruf, angka, titik, garis bawah, atau tanda hubung; awali dengan huruf."));
            return ExitCodes.Usage;
        }

        var templateDir = Path.Combine(AssetsRoot, "templates", kind);
        if (!Directory.Exists(templateDir))
        {
            console.Error(L.T($"Template '{kind}' not found in {templateDir}.", $"Template '{kind}' tidak ditemukan di {templateDir}."),
                L.T("the CLI installation is incomplete; rebuild or reinstall it.", "pemasangan CLI tidak lengkap; bangun ulang atau pasang ulang."));
            return ExitCodes.Failure;
        }

        var target = Path.GetFullPath(reader.Value("output") ?? name);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            // CLI-009: tidak pernah menimpa berkas yang sudah ada.
            console.Error(L.T($"Destination folder is not empty: {target}", $"Folder tujuan tidak kosong: {target}"),
                L.T("pick another name or point --output at an empty folder.", "pilih nama lain atau --output ke folder kosong."));
            return ExitCodes.Usage;
        }

        string ns = Regex.Replace(name, "[^A-Za-z0-9_.]", "_");
        var replacements = new Dictionary<string, string>
        {
            ["__NAME__"] = name,
            ["__NS__"] = ns,
            ["__AUTOIMPORT__"] = reader.Flag("no-autoimport") ? "false" : "true",
        };

        CopyTree(templateDir, target, replacements);
        var buildAssets = Path.Combine(AssetsRoot, "build");
        if (Directory.Exists(buildAssets)) CopyTree(buildAssets, Path.Combine(target, "cure"), new Dictionary<string, string>());

        console.Info(L.T($"Project '{name}' ({kind}) created in {target}", $"Proyek '{name}' ({kind}) dibuat di {target}"));
        console.Plain(L.T("Next steps:", "Langkah berikutnya:"));
        console.Plain($"  cd \"{target}\"");
        console.Plain($"  {ProductInfo.CommandName} dev");
        console.Plain($"  {ProductInfo.CommandName} publish --target <rid>");
        return ExitCodes.Ok;
    }

    private static void CopyTree(string source, string destination, IReadOnlyDictionary<string, string> replacements)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            foreach (var (k, v) in replacements) relative = relative.Replace(k, v, StringComparison.Ordinal);
            var dest = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

            if (Path.GetExtension(file).ToLowerInvariant() is ".dll")
            {
                File.Copy(file, dest, overwrite: false);
                continue;
            }
            var text = File.ReadAllText(file);
            foreach (var (k, v) in replacements) text = text.Replace(k, v, StringComparison.Ordinal);
            File.WriteAllText(dest, text);
        }
    }
}
