using System.Runtime.InteropServices;
using Cure.Core;

namespace Cure.Publish;

public enum DeploymentMode { NativeAot, SelfContained, FrameworkDependent }
public enum QualityProfile { Dev, Production, Strict }
public enum OptimizationPolicy { Size, Balanced, Speed }
public enum PackageShape { Directory, SingleFile, Container }
public enum TargetSupport { Declared, Candidate, Unvalidated }

public static class Names
{
    public static string Of(DeploymentMode m) => m switch
    {
        DeploymentMode.NativeAot => "native-aot",
        DeploymentMode.SelfContained => "self-contained",
        _ => "framework-dependent",
    };

    public static string Of(QualityProfile q) => q.ToString().ToLowerInvariant();
    public static string Of(OptimizationPolicy o) => o.ToString().ToLowerInvariant();

    public static string Of(PackageShape p) => p switch
    {
        PackageShape.SingleFile => "single-file",
        PackageShape.Container => "container",
        _ => "directory",
    };

    public static bool TryParseMode(string text, out DeploymentMode mode)
    {
        switch (text.ToLowerInvariant())
        {
            case "native": case "native-aot": case "nativeaot": mode = DeploymentMode.NativeAot; return true;
            case "self-contained": case "selfcontained": mode = DeploymentMode.SelfContained; return true;
            case "framework-dependent": case "fdd": mode = DeploymentMode.FrameworkDependent; return true;
            default: mode = default; return false;
        }
    }

    public static bool TryParsePackage(string text, out PackageShape shape)
    {
        switch (text.ToLowerInvariant())
        {
            case "dir": case "directory": shape = PackageShape.Directory; return true;
            case "single-file": case "singlefile": shape = PackageShape.SingleFile; return true;
            case "container": shape = PackageShape.Container; return true;
            default: shape = default; return false;
        }
    }
}

/// <summary>Target publish yang eksplisit: OS, arsitektur, dan libc (DEP-006).</summary>
public sealed record TargetInfo(string Rid, string Os, string Architecture, string? Libc, TargetSupport Support)
{
    private static readonly HashSet<string> Architectures = new(StringComparer.Ordinal) { "x64", "arm64", "x86", "arm" };

    public static bool TryParse(string rid, out TargetInfo? target, out string? error)
    {
        target = null;
        error = null;
        var parts = rid.Trim().ToLowerInvariant().Split('-');
        string os, arch;
        string? libc = null;
        if (parts.Length == 2)
        {
            (os, arch) = (parts[0], parts[1]);
            if (os == "linux") libc = "glibc";
        }
        else if (parts.Length == 3 && parts[0] == "linux" && parts[1] == "musl")
        {
            (os, arch, libc) = ("linux", parts[2], "musl");
        }
        else
        {
            error = L.T($"Unknown RID '{rid}'. Valid examples: linux-x64, linux-arm64, win-x64, linux-musl-x64.", $"RID '{rid}' tidak dikenal. Contoh yang sah: linux-x64, linux-arm64, win-x64, linux-musl-x64.");
            return false;
        }

        if (os is not ("linux" or "win" or "osx") || !Architectures.Contains(arch))
        {
            error = L.T($"Unknown RID '{rid}' (OS '{os}', architecture '{arch}').", $"RID '{rid}' tidak dikenal (OS '{os}', arsitektur '{arch}').");
            return false;
        }

        var normalized = libc == "musl" ? $"linux-musl-{arch}" : $"{os}-{arch}";
        var support = normalized switch
        {
            "linux-x64" or "linux-arm64" or "win-x64" => TargetSupport.Declared,
            "linux-musl-x64" => TargetSupport.Candidate,
            _ => TargetSupport.Unvalidated,
        };
        target = new TargetInfo(normalized, os, arch, libc, support);
        return true;
    }
}

public sealed record HostInfo(string Os, string Architecture, string? Libc)
{
    public static HostInfo Current
    {
        get
        {
            string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            string arch = RuntimeInformation.OSArchitecture switch
            {
                System.Runtime.InteropServices.Architecture.X64 => "x64",
                System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
                System.Runtime.InteropServices.Architecture.X86 => "x86",
                _ => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            };
            string? libc = os == "linux"
                ? (RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal) ? "musl" : "glibc")
                : null;
            return new HostInfo(os, arch, libc);
        }
    }

    public string Rid => Libc == "musl" ? $"linux-musl-{Architecture}" : $"{Os}-{Architecture}";
}

public sealed record ToolchainCheck(bool Ok, string? Error, string? NextStep, IReadOnlyList<string> Warnings);

/// <summary>
/// Batas lintas-target NativeAOT. Dilaporkan sebelum publish dijalankan (DEP-014, PUB-004).
/// </summary>
public static class NativeToolchain
{
    /// <summary>
    /// Di Windows, ILCompiler mencari MSVC lewat <c>vswhere.exe</c> dan mengandaikannya ada di PATH.
    /// Visual Studio memasangnya di folder Installer yang biasanya TIDAK ada di PATH, sehingga
    /// link gagal dengan pesan yang menyesatkan. Folder itu ditambahkan hanya untuk proses publish.
    /// </summary>
    public static IReadOnlyDictionary<string, string?>? BuildEnvironment(HostInfo host, DeploymentMode mode)
    {
        if (host.Os != "win" || mode != DeploymentMode.NativeAot) return null;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir.Trim('"'), "vswhere.exe"))) return null;
            }
            catch (ArgumentException)
            {
            }
        }
        var installer = VsWhereDirectory();
        return installer is null ? null : new Dictionary<string, string?> { ["PATH"] = installer + Path.PathSeparator + path };
    }

    /// <summary>
    /// Kompilasi silang arsitektur di Linux: link ditangani clang, tetapi langkah pemisahan simbol
    /// memakai <c>objcopy</c> milik host, yang tidak mengenal biner arsitektur lain. SDK menyediakan
    /// properti <c>ObjCopyName</c>; di sini ia diisi dengan objcopy milik toolchain target.
    /// </summary>
    public static IReadOnlyList<string> CrossArchitectureArguments(HostInfo host, TargetInfo target, DeploymentMode mode)
    {
        if (mode != DeploymentMode.NativeAot || host.Os != "linux" || target.Os != "linux" || host.Architecture == target.Architecture)
            return Array.Empty<string>();
        string? triple = target.Architecture switch
        {
            "arm64" => "aarch64-linux-gnu",
            "x64" => "x86_64-linux-gnu",
            _ => null,
        };
        if (triple is null || target.Libc == "musl") return Array.Empty<string>();
        return new[] { $"-p:ObjCopyName={triple}-objcopy" };
    }

    public static string? VsWhereDirectory()
    {
        foreach (var variable in new[] { "ProgramFiles(x86)", "ProgramFiles" })
        {
            var root = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(root)) continue;
            var dir = Path.Combine(root, "Microsoft Visual Studio", "Installer");
            if (File.Exists(Path.Combine(dir, "vswhere.exe"))) return dir;
        }
        return null;
    }

    public static ToolchainCheck Check(HostInfo host, TargetInfo target, bool cross = false)
    {
        var warnings = new List<string>();
        if (host.Os != target.Os && cross)
        {
            if (!CrossToolchain.Supports(host, target))
                return new ToolchainCheck(false,
                    L.T($"--cross cannot produce '{target.Rid}' from host '{host.Rid}': it is proven only for linux-x64 (glibc) from a Windows x64 host.", $"--cross tidak bisa menghasilkan '{target.Rid}' dari host '{host.Rid}': baru terbukti untuk linux-x64 (glibc) dari host Windows x64."),
                    L.T($"run the publish on a {target.Os} host, or choose --mode self-contained.", $"jalankan publish di host {target.Os}, atau pilih --mode self-contained."),
                    warnings);
            warnings.Add(L.T($"EXPERIMENTAL cross-OS NativeAOT: linking for {target.Rid} with {CrossToolchain.Describe(host)}, downloaded from NuGet for this publish only. Symbols are not stripped, and the glibc baseline is the toolchain's choice.", $"EKSPERIMENTAL NativeAOT lintas OS: link untuk {target.Rid} memakai {CrossToolchain.Describe(host)}, diunduh dari NuGet hanya untuk publish ini. Simbol tidak dipisahkan, dan versi dasar glibc ditentukan toolchain."));
            return new ToolchainCheck(true, null, null, warnings);
        }
        if (host.Os != target.Os)
        {
            string hint = CrossToolchain.Supports(host, target)
                ? L.T("add --cross to link with the zig toolchain from NuGet (experimental), run the same publish inside WSL or on Linux CI, or choose --mode self-contained.", "tambahkan --cross untuk me-link dengan toolchain zig dari NuGet (eksperimental), jalankan publish yang sama di dalam WSL atau CI Linux, atau pilih --mode self-contained.")
                : target.Os == "linux" && host.Os == "win"
                ? L.T("run the same publish inside WSL or on Linux CI, or choose --mode self-contained (CoreCLR can be published across operating systems).", "jalankan publish yang sama di dalam WSL atau CI Linux, atau pilih --mode self-contained (CoreCLR bisa dipublish lintas OS).")
                : L.T($"run the publish on a {target.Os} host, or choose --mode self-contained.", $"jalankan publish di host {target.Os}, atau pilih --mode self-contained.");
            return new ToolchainCheck(false,
                L.T($"NativeAOT does not support compiling across operating systems: host '{host.Rid}' cannot produce target '{target.Rid}'.", $"NativeAOT tidak mendukung kompilasi lintas OS: host '{host.Rid}' tidak bisa menghasilkan target '{target.Rid}'."),
                hint, warnings);
        }
        if (host.Architecture != target.Architecture)
            warnings.Add(L.T($"Target {target.Rid} has a different architecture from host {host.Rid}: a cross-architecture toolchain is needed (linker + target sysroot).", $"Target {target.Rid} berbeda arsitektur dari host {host.Rid}: butuh toolchain lintas-arsitektur (linker + sysroot target)."));
        if (host.Os == "linux" && host.Libc != target.Libc)
            warnings.Add(L.T($"The target uses {target.Libc} while the host uses {host.Libc}: a {target.Libc} toolchain and libraries are needed.", $"Target memakai {target.Libc} sedangkan host {host.Libc}: butuh toolchain dan pustaka {target.Libc}."));
        return new ToolchainCheck(true, null, null, warnings);
    }
}

/// <summary>
/// Cross-OS NativeAOT (experimental): the object files come from the official ILCompiler, and the
/// link step is done by zig, which carries the target's libc. Both pieces are NuGet packages that
/// are added through a targets file passed on the command line, so the project file is never edited.
/// Proven 2026-12-20: win-x64 host, linux-x64 glibc target, binary runs on Ubuntu 24.04.
/// </summary>
public static class CrossToolchain
{
    public const string PublishAotCrossVersion = "1.0.0";
    public const string ZigToolsetVersion = "0.17.1.1";

    public static bool Supports(HostInfo host, TargetInfo target) =>
        host.Os == "win" && host.Architecture == "x64"
        && target.Os == "linux" && target.Architecture == "x64" && target.Libc == "glibc";

    public static string ZigPackage(HostInfo host) => "Vezel.Zig.Toolsets." + host.Rid;

    public static string Describe(HostInfo host) =>
        $"zig ({ZigPackage(host)} {ZigToolsetVersion}) through PublishAotCross {PublishAotCrossVersion}";

    public static string TargetsContent(HostInfo host) =>
        "<Project>\n" +
        "  <!-- Written by cure publish with the cross option. Adds the cross-OS link toolchain for this publish only. -->\n" +
        "  <ItemGroup>\n" +
        $"    <PackageReference Include=\"PublishAotCross\" Version=\"{PublishAotCrossVersion}\" PrivateAssets=\"all\" />\n" +
        $"    <PackageReference Include=\"{ZigPackage(host)}\" Version=\"{ZigToolsetVersion}\" PrivateAssets=\"all\" IncludeAssets=\"runtime; build; native; contentfiles; analyzers; buildtransitive\" />\n" +
        "  </ItemGroup>\n" +
        "</Project>\n";

    /// <summary>Writes the targets file next to the project's obj folder and returns its path.</summary>
    public static string WriteTargets(HostInfo host, string projectPath)
    {
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectPath))!, "obj");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "cure-cross.targets");
        File.WriteAllText(path, TargetsContent(host));
        return path;
    }

    /// <summary>The folder that holds the zig executable after restore, or null when it is not there.</summary>
    public static string? FindZigDirectory(HostInfo host)
    {
        var root = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrEmpty(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var package = Path.Combine(root, ZigPackage(host).ToLowerInvariant(), ZigToolsetVersion);
        if (!Directory.Exists(package)) return null;
        string exe = host.Os == "win" ? "zig.exe" : "zig";
        try
        {
            var found = Directory.EnumerateFiles(package, exe, SearchOption.AllDirectories).FirstOrDefault();
            return found is null ? null : Path.GetDirectoryName(found);
        }
        catch (IOException)
        {
            return null;
        }
    }
}

public sealed record PublishRequest
{
    public required string ProjectPath { get; init; }
    public required TargetInfo Target { get; init; }
    public required string OutputDirectory { get; init; }
    public DeploymentMode Mode { get; init; } = DeploymentMode.NativeAot;
    public QualityProfile Quality { get; init; } = QualityProfile.Production;
    /// <summary>Small is the default; speed over size is the choice that has to be asked for.</summary>
    public OptimizationPolicy Optimization { get; init; } = OptimizationPolicy.Size;
    public PackageShape Package { get; init; } = PackageShape.Directory;
    public bool ReadyToRun { get; init; }
    /// <summary>Self-contained only: leave out the code nothing reaches. NativeAOT always does.</summary>
    public bool Trim { get; init; } = true;
    /// <summary>Self-contained single file only: compress what is inside it.</summary>
    public bool Compress { get; init; } = true;
    public bool InvariantGlobalization { get; init; }
    public DeploymentMode? AllowFallback { get; init; }
    /// <summary>Link NativeAOT for another OS with the zig toolchain (experimental, opt-in).</summary>
    public bool Cross { get; init; }
    public bool BuildContainerImage { get; init; }
    public bool SaveBaseline { get; init; }
    public string? ProfileName { get; init; }
    public IReadOnlyList<string> ExtraArguments { get; init; } = Array.Empty<string>();
}
