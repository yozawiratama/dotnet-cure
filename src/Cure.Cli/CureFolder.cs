using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cure.Cli;

/// <summary>
/// The cure/ folder of a project: the files Cure owns there. They are the same in every kind of
/// project and hold no project name, so the folder can be replaced as a whole. cure.lock.json
/// records what was written, which is how a later upgrade recognises an edit.
/// </summary>
public static class CureFolder
{
    /// <summary>
    /// Raised by one whenever a file in eng/build changes; a test fails until that is done. An older
    /// 'cure' uses it to refuse a folder written by a newer one.
    /// </summary>
    public const int Revision = 1;

    public const string LockName = "cure.lock.json";

    public static string AssetsDirectory => Path.Combine(NewCommand.AssetsRoot, "build");

    /// <summary>What was recorded; null when there is no readable record.</summary>
    public sealed record Lock(int Revision, IReadOnlyDictionary<string, string> Files);

    /// <summary>Writes the files of this version, and their record, into an empty or absent folder.</summary>
    public static void Write(string destination)
    {
        foreach (var (name, source) in Files(AssetsDirectory))
        {
            string target = Path.Combine(destination, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // Not File.Copy: that keeps the old date, and MSBuild would then see nothing to compile.
            using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            stream.Write(File.ReadAllBytes(source));
        }
        WriteLock(destination);
    }

    /// <summary>Records the files of this version. Used alone when the folder already holds exactly those.</summary>
    public static void WriteLock(string folder)
    {
        var files = new JsonObject();
        foreach (var (name, hash) in Hashes(AssetsDirectory)) files[name] = hash;
        var root = new JsonObject
        {
            ["about"] = "Written by 'cure new' and 'cure upgrade'. It lets an upgrade see which files were edited.",
            ["revision"] = Revision,
            ["files"] = files,
        };
        File.WriteAllText(Path.Combine(folder, LockName), root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n");
    }

    public static Lock? ReadLock(string folder)
    {
        string path = Path.Combine(folder, LockName);
        if (!File.Exists(path)) return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path));
            int revision = (int)root!["revision"]!;
            return new Lock(revision, root["files"]!.AsObject().ToDictionary(f => f.Key, f => (string)f.Value!, StringComparer.Ordinal));
        }
        // A damaged record counts as no record: the upgrade then says that edits cannot be recognised.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Every file below the folder except the record, by its name with '/', in a fixed order.</summary>
    public static SortedDictionary<string, string> Hashes(string folder)
    {
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, path) in Files(folder)) hashes[name] = Hash(path);
        return hashes;
    }

    private static IEnumerable<(string Name, string Path)> Files(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(folder, f).Replace('\\', '/'), f))
            .Where(f => f.Item1 != LockName);

    private static string Hash(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        // Git may change the line endings of a text file; that is not an edit.
        if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').ReplaceLineEndings("\n"));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
