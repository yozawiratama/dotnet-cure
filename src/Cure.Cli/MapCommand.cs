using System.Text.Json;
using System.Text.Json.Serialization;
using Cure.AutoImport;
using Cure.Core;

namespace Cure.Cli;

/// <summary>'cure map': what the program is made of and who uses what, read from the code without running it.</summary>
public static class MapCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "project" }, new[] { "json" }, forwardUnknown: false, console, "map");
        if (reader is null) return ExitCodes.Usage;
        if (reader.Positionals.Count > 1)
        {
            console.Error(L.T($"'{ProductInfo.CommandName} map' takes one name at most.", $"'{ProductInfo.CommandName} map' menerima paling banyak satu nama."),
                L.T($"example: {ProductInfo.CommandName} map Todo", $"contoh: {ProductInfo.CommandName} map Todo"));
            return ExitCodes.Usage;
        }
        var project = CliApp.FindProject(reader.Value("project"), console);
        if (project is null) return ExitCodes.Usage;

        var inputs = new ProjectInputs(project);
        if (Draw(inputs) is not { } map)
        {
            console.Error(L.T("This project was not built here yet, so its references are not known.", "Proyek ini belum pernah di-build di sini, jadi referensinya belum diketahui."),
                L.T($"run '{ProductInfo.CommandName} build' once, then try again.", $"jalankan '{ProductInfo.CommandName} build' sekali, lalu coba lagi."));
            return ExitCodes.Failure;
        }

        if (reader.Positionals.Count == 1)
        {
            string name = reader.Positionals[0];
            map = Only(map, name);
            if (map.Endpoints.Count + map.Workers.Count + map.Services.Count + map.Models.Count == 0)
            {
                console.Error(L.T($"Nothing on the map has '{name}' in its name.", $"Tidak ada di peta yang namanya mengandung '{name}'."),
                    L.T($"run '{ProductInfo.CommandName} map' to see everything.", $"jalankan '{ProductInfo.CommandName} map' untuk melihat semuanya."));
                return ExitCodes.Usage;
            }
        }
        if (reader.Flag("json")) console.Plain(JsonSerializer.Serialize(map, Json));
        else Print(map, reader.Positionals.Count == 1 ? Draw(inputs)! : map, inputs.Root, console);
        return ExitCodes.Ok;
    }

    /// <summary>Null when the project was never built here.</summary>
    internal static ArchitectureMap? Draw(ProjectInputs inputs)
    {
        if (inputs.ResponseFileFor("cure-wire.rsp", debugOnly: false) is { } wire) return WiringWriter.Map(inputs.Read(wire));
        // Without the wiring step its checks are not part of the build either, so they are not reported.
        if (inputs.ResponseFileFor("cure-autoimport.rsp", debugOnly: false) is not { } other) return null;
        var map = WiringWriter.Map(inputs.Read(other));
        return map with { Notes = map.Notes.Where(n => n.Id.Length == 0).ToList() };
    }

    private static ArchitectureMap Only(ArchitectureMap map, string name)
    {
        bool Has(params string?[] texts) => texts.Any(t => t is not null && t.Contains(name, StringComparison.OrdinalIgnoreCase));
        return map with
        {
            Endpoints = map.Endpoints.Where(e => Has(e.Route, e.Source, e.Group) || e.Needs.Any(n => Has(n.Type))).ToList(),
            Workers = map.Workers.Where(w => Has(w.Name) || w.Needs.Any(n => Has(n.Type))).ToList(),
            Services = map.Services.Where(s => Has(s.Name, s.Implementation)).ToList(),
            Models = map.Models.Where(m => Has(m.Name)).ToList(),
        };
    }

    private static void Print(ArchitectureMap map, ArchitectureMap whole, string root, CureConsole console)
    {
        string Place(string file, int line) => file.Length == 0 ? "" : $"  {(Path.IsPathRooted(file) ? Path.GetRelativePath(root, file) : file).Replace('\\', '/')}:{line}";
        var services = whole.Services.Concat(whole.Workers).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var names = services.ToDictionary(s => s.Key, s => s.Value.Implementation ?? s.Value.Name, StringComparer.Ordinal);
        foreach (var e in whole.Endpoints) names[e.Id] = Title(e);
        string Users(IReadOnlyList<string> ids) => string.Join(", ", ids.Select(i => names.GetValueOrDefault(i, i)).Distinct());

        void Needs(IReadOnlyList<MapNeed> needs, string indent, IReadOnlyList<string> path)
        {
            foreach (var need in needs)
            {
                if (need.Id is null)
                {
                    console.Plain($"{indent}{need.Type} " + (need.State == "missing" ? L.T("(nothing provides it)", "(tidak ada yang menyediakan)") : L.T("(from outside this project)", "(dari luar proyek ini)")));
                    continue;
                }
                var s = services[need.Id];
                console.Plain($"{indent}{Label(s)}" + (path.Contains(s.Id) ? L.T(" (goes in a circle)", " (berputar)") : ""));
                if (!path.Contains(s.Id)) Needs(s.Needs, indent + "  ", path.Append(s.Id).ToList());
            }
        }
        void Section(string title, int count) { if (count > 0) { console.Plain(""); console.Plain($"{title} ({count})"); } }

        console.Plain(map.Project);
        Section("Endpoints", map.Endpoints.Count);
        foreach (var e in map.Endpoints)
        {
            string shape = (e.Takes.Count > 0 ? $" ({string.Join(", ", e.Takes)})" : "") + (e.Returns.Length > 0 ? $" -> {e.Returns}" : "");
            console.Plain($"  {Title(e)}{shape}{Place(e.File, e.Line)}");
            Needs(e.Needs, "      ", Array.Empty<string>());
        }
        Section("Workers", map.Workers.Count);
        foreach (var w in map.Workers)
        {
            console.Plain($"  {w.Name}{Place(w.File, w.Line)}");
            Needs(w.Needs, "      ", new[] { w.Id });
        }
        Section("Services", map.Services.Count);
        foreach (var s in map.Services)
        {
            console.Plain($"  {Label(s)}{Place(s.File, s.Line)}");
            console.Plain("      " + (s.UsedBy.Count == 0 ? L.T("not used by anything on this map", "tidak dipakai apa pun di peta ini") : L.T("used by ", "dipakai oleh ") + Users(s.UsedBy)));
        }
        Section("Models", map.Models.Count);
        foreach (var m in map.Models)
            console.Plain($"  {m.Name} ({m.Kind}){(m.UsedBy.Count > 0 ? L.T(" used by ", " dipakai oleh ") + Users(m.UsedBy) : "")}{Place(m.File, m.Line)}");
        if (map.Endpoints.Count + map.Workers.Count + map.Services.Count == 0)
            console.Plain(L.T("No endpoints, workers or registered services: this program does not use dependency injection.", "Tidak ada endpoint, worker, atau service terdaftar: program ini tidak memakai dependency injection."));
        Section(L.T("Look at these", "Perlu dilihat"), map.Notes.Count);
        foreach (var n in map.Notes) console.Plain($"  {(n.Id.Length > 0 ? n.Id + ": " : "")}{n.Message}{Place(n.File, n.Line)}");
    }

    private static string Title(MapEndpoint e) => e.Verb + " " + (e.Route ?? e.Source + L.T(" (address not readable)", " (alamat tidak terbaca)"));

    private static string Label(MapService s) => (s.Implementation is null || s.Implementation == s.Name ? s.Name : $"{s.Name} -> {s.Implementation}")
        + $" ({(s.Lifetime == "unknown" ? L.T("lifetime not readable", "umur tidak terbaca") : s.Lifetime)})";
}
