using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Cure.Core;

namespace Cure.SizeOptimization;

public enum ArtifactCategory
{
    MainExecutable,
    ApplicationAssembly,
    RuntimeComponent,
    NativeLibrary,
    Symbols,
    Other,
}

public sealed record ArtifactFile(string Path, long Size, ArtifactCategory Category, string Sha256);

/// <summary>
/// Inventaris seluruh direktori publish. Yang diukur adalah seluruh keluaran,
/// bukan hanya executable utama (SIZE-001, DEP-010).
/// </summary>
public static class ArtifactInventory
{
    private static readonly string[] RuntimeNativePrefixes =
    {
        "coreclr", "clrjit", "clrgc", "clretwrc", "hostfxr", "hostpolicy", "mscordaccore", "mscordbi",
        "mscorrc", "createdump", "Microsoft.DiaSymReader.Native", "System.IO.Compression.Native",
        "System.Native", "System.Net.Security.Native", "System.Security.Cryptography.Native",
        "System.Globalization.Native", "msquic", "singlefilehost",
    };

    public static IReadOnlyList<ArtifactFile> Scan(string directory, string appName)
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        var root = System.IO.Path.GetFullPath(directory);
        var result = new List<ArtifactFile>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative is ProductInfo.ManifestFileName or ProductInfo.SizeBaselineFileName) continue;
            var info = new FileInfo(file);
            result.Add(new ArtifactFile(relative, info.Length, Categorize(file, relative, appName), Hash(file)));
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return result;
    }

    public static ArtifactCategory Categorize(string fullPath, string relativePath, string appName)
    {
        var fileName = System.IO.Path.GetFileName(relativePath);
        var ext = System.IO.Path.GetExtension(fileName).ToLowerInvariant();
        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);

        if (ext is ".pdb" or ".dbg" or ".dwarf" || relativePath.Contains(".dSYM/", StringComparison.Ordinal))
            return ArtifactCategory.Symbols;

        bool isTopLevel = !relativePath.Contains('/');
        if (isTopLevel && string.Equals(stem, appName, StringComparison.OrdinalIgnoreCase) && ext is "" or ".exe"
            && string.Equals(fileName, ext == "" ? appName : appName + ".exe", StringComparison.OrdinalIgnoreCase))
            return ArtifactCategory.MainExecutable;

        if (ext == ".dll")
        {
            if (IsManagedAssembly(fullPath))
            {
                if (string.Equals(stem, appName, StringComparison.OrdinalIgnoreCase)) return ArtifactCategory.ApplicationAssembly;
                return IsFrameworkAssemblyName(stem) ? ArtifactCategory.RuntimeComponent : ArtifactCategory.ApplicationAssembly;
            }
            return IsRuntimeNative(stem) ? ArtifactCategory.RuntimeComponent : ArtifactCategory.NativeLibrary;
        }

        if (ext is ".so" or ".dylib" || fileName.Contains(".so.", StringComparison.Ordinal))
        {
            var name = stem.StartsWith("lib", StringComparison.Ordinal) ? stem[3..] : stem;
            return IsRuntimeNative(name) ? ArtifactCategory.RuntimeComponent : ArtifactCategory.NativeLibrary;
        }

        if (ext == "" && IsRuntimeNative(stem)) return ArtifactCategory.RuntimeComponent;
        return ArtifactCategory.Other;
    }

    private static bool IsFrameworkAssemblyName(string stem) =>
        stem.StartsWith("System.", StringComparison.Ordinal)
        || stem.StartsWith("Microsoft.", StringComparison.Ordinal)
        || stem is "System" or "mscorlib" or "netstandard" or "WindowsBase";

    private static bool IsRuntimeNative(string name)
    {
        foreach (var prefix in RuntimeNativePrefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            return pe.HasMetadata;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
