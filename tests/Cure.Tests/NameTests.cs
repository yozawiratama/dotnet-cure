using System.Text.Json;
using System.Text.RegularExpressions;
using Cure.Core;

namespace Cure.Tests;

/// <summary>The product is written DotCure and packaged as dotcure; the command stays 'cure'.</summary>
public class NameTests
{
    private static readonly string[] Extensions =
        [".cs", ".csproj", ".props", ".targets", ".slnx", ".json", ".js", ".mjs", ".md", ".ps1", ".sh", ".svg", ".editorconfig"];

    private static readonly string[] SkippedFolders = ["bin", "obj", "artifacts", "node_modules", "TestResults"];

    // STATUS.md is a local note that is not part of the repository; this file has to spell the old names.
    private static readonly string[] SkippedFiles = ["STATUS.md", "NameTests.cs"];

    private static readonly Regex Old = new(@"\.NET Cure|dotnet-cure", RegexOptions.IgnoreCase);

    /// <summary>The only lines that may hold the old name: how to move away from it.</summary>
    private static bool TellsHowToMove(string file, string line) =>
        file is "README.md" or "README.id.md"
        && (line.StartsWith("<summary>", StringComparison.Ordinal) || line == "dotnet tool uninstall --global dotnet-cure");

    internal static IEnumerable<string> OldNames(string root)
    {
        foreach (var path in Walk(root))
        {
            int number = 0;
            string file = Path.GetRelativePath(root, path).Replace('\\', '/');
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (Old.IsMatch(line) && !TellsHowToMove(file, line)) yield return $"{file}:{number}: {line.Trim()}";
            }
        }
    }

    private static IEnumerable<string> Walk(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder))
            if (Extensions.Contains(Path.GetExtension(file)) && !SkippedFiles.Contains(Path.GetFileName(file))) yield return file;
        foreach (var sub in Directory.EnumerateDirectories(folder))
        {
            string name = Path.GetFileName(sub);
            if (name.StartsWith('.') || SkippedFolders.Contains(name)) continue;
            foreach (var file in Walk(sub)) yield return file;
        }
    }

    [Fact]
    public void The_old_name_is_gone() =>
        Assert.Empty(OldNames(Path.GetDirectoryName(FullStackTests.RepoFile("Cure.slnx"))!));

    [Fact]
    public void A_left_over_old_name_is_found()
    {
        string root = Directory.CreateTempSubdirectory("cure-name-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "README.md"), "dotnet tool uninstall --global dotnet-cure\ndotnet tool install --global dotnet-cure\n");
            Directory.CreateDirectory(Path.Combine(root, "eng"));
            File.WriteAllText(Path.Combine(root, "eng", "a.cs"), "// Part of .NET Cure.\n");
            Assert.Equal(["README.md:2: dotnet tool install --global dotnet-cure", "eng/a.cs:1: // Part of .NET Cure."], OldNames(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Every_place_that_carries_the_name_agrees()
    {
        Assert.Equal(("DotCure", "dotcure", "cure"), (ProductInfo.ProductName, ProductInfo.PackageId, ProductInfo.CommandName));
        Assert.Contains($"<CureProductName>{ProductInfo.PackageId}</CureProductName>", File.ReadAllText(FullStackTests.RepoFile("Directory.Build.props")));
        using var extension = JsonDocument.Parse(File.ReadAllText(FullStackTests.RepoFile("editors", "vscode", "package.json")));
        Assert.Equal(ProductInfo.PackageId, extension.RootElement.GetProperty("name").GetString());
    }
}
