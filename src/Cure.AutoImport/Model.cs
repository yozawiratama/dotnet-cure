using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace Cure.AutoImport;

public enum AutoImportMode { Strict, Diagnostic }
public enum LaiSeverity { Hidden, Warning, Error }

/// <summary>Pengenal diagnostik stabil untuk Cure.AutoImport.</summary>
public static class LaiIds
{
    public const string Resolved = "LAI0001";
    public const string Ambiguous = "LAI0002";
    public const string NoCandidate = "LAI0003";
    public const string UnknownQualifier = "LAI0004";
    public const string QualifierMultiple = "LAI0005";
    public const string WouldChangeBinding = "LAI0006";
    public const string Unsupported = "LAI0007";
}

/// <summary>A small edit that would settle a diagnostic: <paramref name="Text"/> goes in front of <paramref name="Line"/>.</summary>
/// <param name="Kind">"using", "mark" or "create"; the editor words the title.</param>
public sealed record LaiFix(string Kind, string Subject, string File, int Line, string Text);

public sealed record LaiDiagnostic(string Id, LaiSeverity Severity, string Message, string? File = null, int Line = 0, int Column = 0)
{
    /// <summary>Offered in the editor; a build only prints the message.</summary>
    public IReadOnlyList<LaiFix> Fixes { get; init; } = Array.Empty<LaiFix>();

    /// <summary>Format kanonik MSBuild, supaya muncul sebagai error/warning build biasa.</summary>
    public string ToMsBuildString()
    {
        string severity = Severity switch { LaiSeverity.Error => "error", LaiSeverity.Warning => "warning", _ => "message" };
        string origin = File is null ? "cure-autoimport" : $"{File}({Line},{Column})";
        return $"{origin}: {severity} {Id}: {Message.Replace('\n', ' ')}";
    }
}

public sealed record SourceInput(string Path, string Text);

public sealed class AutoImportConfig
{
    public bool Enabled { get; set; }
    public AutoImportMode Mode { get; set; } = AutoImportMode.Strict;

    /// <summary>
    /// Asal kandidat: nama tipe atau namespace. Kosong berarti semua assembly non-framework
    /// yang direferensikan ditambah proyek itu sendiri.
    /// </summary>
    public List<string> Sources { get; } = new();

    /// <summary>Qualifier → asal simbol C# (tipe atau namespace). Bukan ID paket NuGet (LAI-009).</summary>
    public SortedDictionary<string, string> Qualifiers { get; } = new(StringComparer.Ordinal);

    public static AutoImportConfig Parse(string json)
    {
        var config = new AutoImportConfig();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!doc.RootElement.TryGetProperty("autoImport", out var section) || section.ValueKind != JsonValueKind.Object) return config;

        if (section.TryGetProperty("enabled", out var enabled)) config.Enabled = enabled.ValueKind == JsonValueKind.True;
        if (section.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String
            && string.Equals(mode.GetString(), "diagnostic", StringComparison.OrdinalIgnoreCase))
            config.Mode = AutoImportMode.Diagnostic;
        if (section.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
            foreach (var s in sources.EnumerateArray())
                if (s.GetString() is { Length: > 0 } text) config.Sources.Add(text);
        if (section.TryGetProperty("qualifiers", out var qualifiers) && qualifiers.ValueKind == JsonValueKind.Object)
            foreach (var q in qualifiers.EnumerateObject())
                if (q.Value.GetString() is { Length: > 0 } text) config.Qualifiers[q.Name] = text;
        return config;
    }
}

public sealed class AutoImportRequest
{
    public required IReadOnlyList<SourceInput> Sources { get; init; }
    public required IReadOnlyList<MetadataReference> References { get; init; }
    public required AutoImportConfig Config { get; init; }
    public IReadOnlyList<string> Defines { get; init; } = Array.Empty<string>();
    public AutoImportMode Mode { get; init; } = AutoImportMode.Strict;
    public string AssemblyName { get; init; } = "CureAutoImportProbe";
    public string? OutputPath { get; init; }

    /// <summary>"web" when the JSON context is plugged into the HTTP options, "plain" otherwise.</summary>
    public string Kind { get; init; } = "web";
}

public sealed record ResolvedImport(string Identifier, string File, int Line, string Origin);

public sealed record AutoImportResult(
    string GeneratedSource,
    IReadOnlyList<LaiDiagnostic> Diagnostics,
    IReadOnlyList<ResolvedImport> Imports);

/// <summary>Berkas respons yang ditulis target MSBuild: satu "kunci=nilai" per baris.</summary>
public static class ResponseFile
{
    /// <param name="added">Source files that were created after the response file was written.</param>
    /// <param name="reference">Opens a reference; an editor session keeps them open between runs.</param>
    public static AutoImportRequest Read(string path, IEnumerable<string>? added = null, Func<string, MetadataReference>? reference = null)
    {
        reference ??= static file => MetadataReference.CreateFromFile(file);
        var sources = new List<SourceInput>();
        var references = new List<MetadataReference>();
        var defines = new List<string>();
        string? output = null, configPath = null, assembly = null, kind = "web";
        AutoImportMode? modeOverride = null;

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq], value = line[(eq + 1)..];
            switch (key)
            {
                case "src": if (File.Exists(value)) sources.Add(new SourceInput(value, File.ReadAllText(value))); break;
                case "ref": if (File.Exists(value)) references.Add(reference(value)); break;
                case "define": defines.AddRange(value.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "out": output = value; break;
                case "config": configPath = value; break;
                case "assembly": assembly = value; break;
                case "kind": kind = value; break;
                case "mode":
                    if (value.Equals("diagnostic", StringComparison.OrdinalIgnoreCase)) modeOverride = AutoImportMode.Diagnostic;
                    else if (value.Equals("strict", StringComparison.OrdinalIgnoreCase)) modeOverride = AutoImportMode.Strict;
                    break;
            }
        }

        if (added is not null)
        {
            var known = sources.Select(s => Path.GetFullPath(s.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in added)
                if (known.Add(Path.GetFullPath(file)) && File.Exists(file)) sources.Add(new SourceInput(file, File.ReadAllText(file)));
        }

        var config = configPath is not null && File.Exists(configPath)
            ? AutoImportConfig.Parse(File.ReadAllText(configPath))
            : new AutoImportConfig();

        // Berkas hasil sendiri tidak pernah menjadi masukan.
        if (output is not null)
        {
            var full = Path.GetFullPath(output);
            sources.RemoveAll(s => string.Equals(Path.GetFullPath(s.Path), full, StringComparison.OrdinalIgnoreCase));
        }
        // Urutan masukan tidak boleh memengaruhi hasil (LAI-007, LAI-008).
        sources.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));

        return new AutoImportRequest
        {
            Sources = sources,
            References = references,
            Defines = defines,
            Config = config,
            Mode = modeOverride ?? config.Mode,
            AssemblyName = assembly ?? "CureAutoImportProbe",
            OutputPath = output,
            Kind = kind,
        };
    }
}
