using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Cure.AutoImport;
using Microsoft.CodeAnalysis;

namespace Cure.Cli;

/// <summary>
/// The inputs of the last build of a project (its response files in obj/), brought up to date with the
/// source files that are there now. This is what lets the editor and 'cure map' work without a build.
/// </summary>
public sealed class ProjectInputs
{
    private readonly Dictionary<string, (long Length, long Time, MetadataReference Reference)> _references = new(StringComparer.OrdinalIgnoreCase);

    public string Project { get; }
    public string Root { get; }

    public ProjectInputs(string project)
    {
        Project = Path.GetFullPath(project);
        Root = Path.GetDirectoryName(Project)!;
    }

    /// <summary>
    /// The newest response file of that name. The Debug build comes first: it is the one the editor reads.
    /// A file written for another folder (a copied or moved project) does not count.
    /// </summary>
    public string? ResponseFileFor(string name, bool debugOnly)
    {
        string obj = Path.Combine(Root, "obj");
        if (!Directory.Exists(obj)) return null;
        return Directory.EnumerateFiles(obj, name, SearchOption.AllDirectories)
            .Select(f => (File: f, Debug: Path.GetRelativePath(obj, f).StartsWith("Debug" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            .Where(f => f.Debug || !debugOnly)
            .Where(f => File.ReadLines(f.File).FirstOrDefault(l => l.StartsWith("out=", StringComparison.Ordinal)) is { } line
                && Path.GetFullPath(line[4..].Trim()).StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Debug).ThenByDescending(f => File.GetLastWriteTimeUtc(f.File)).Select(f => f.File).FirstOrDefault();
    }

    public AutoImportRequest Read(string responseFile) => ResponseFile.Read(responseFile, SourceFiles(), Open);

    private MetadataReference Open(string path)
    {
        var info = new FileInfo(path);
        if (_references.TryGetValue(path, out var open) && open.Length == info.Length && open.Time == info.LastWriteTimeUtc.Ticks) return open.Reference;
        var reference = MetadataReference.CreateFromFile(path);
        _references[path] = (info.Length, info.LastWriteTimeUtc.Ticks, reference);
        return reference;
    }

    /// <summary>The .cs files the SDK would compile by itself: everything below the project except what it excludes.</summary>
    public List<string> SourceFiles()
    {
        var files = new List<string>();
        if (ReadExcludes() is not { } excludes) return files;
        Walk(Root, "");
        return files;

        void Walk(string directory, string relative)
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
                if (!excludes.Any(e => e.IsMatch(relative + Path.GetFileName(file)))) files.Add(file);
            foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
            {
                // The SDK's own exclusions, and links that could lead out of the project or around in a circle.
                if (child.Name.StartsWith('.') || child.Name == "node_modules" || relative.Length == 0 && child.Name is "bin" or "obj" || child.LinkTarget is not null) continue;
                string below = relative + child.Name + "/";
                if (!excludes.Any(e => e.IsMatch(below + "x.cs"))) Walk(child.FullName, below);
            }
        }
    }

    /// <summary>What the project file excludes; null when it lists its files itself.</summary>
    private List<Regex>? ReadExcludes()
    {
        XDocument document;
        try { document = XDocument.Load(Project); }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { return null; }
        var all = document.Descendants().ToList();
        if (all.Any(e => e.Name.LocalName is "EnableDefaultCompileItems" or "EnableDefaultItems" && e.Value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))) return null;
        return all.Where(e => e.Name.LocalName == "DefaultItemExcludes").Select(e => e.Value)
            .Concat(all.Where(e => e.Name.LocalName == "Compile").Select(e => (string?)e.Attribute("Remove") ?? ""))
            .SelectMany(v => v.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            // A pattern built from a property is left to the next build.
            .Where(p => !p.Contains('$') && !p.Contains('@')).Select(Glob).ToList();
    }

    private static Regex Glob(string pattern)
    {
        string text = Regex.Escape(pattern.Replace('\\', '/')).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return new Regex("^" + text + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
