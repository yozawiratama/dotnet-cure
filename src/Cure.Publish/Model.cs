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

    public static ToolchainCheck Check(HostInfo host, TargetInfo target)
    {
        var warnings = new List<string>();
        if (host.Os != target.Os)
        {
            string hint = target.Os == "linux" && host.Os == "win"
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

public sealed record PublishRequest
{
    public required string ProjectPath { get; init; }
    public required TargetInfo Target { get; init; }
    public required string OutputDirectory { get; init; }
    public DeploymentMode Mode { get; init; } = DeploymentMode.NativeAot;
    public QualityProfile Quality { get; init; } = QualityProfile.Production;
    public OptimizationPolicy Optimization { get; init; } = OptimizationPolicy.Balanced;
    public PackageShape Package { get; init; } = PackageShape.Directory;
    public bool ReadyToRun { get; init; }
    public bool Trim { get; init; }
    public bool InvariantGlobalization { get; init; }
    public DeploymentMode? AllowFallback { get; init; }
    public bool BuildContainerImage { get; init; }
    public bool SaveBaseline { get; init; }
    public string? ProfileName { get; init; }
    public IReadOnlyList<string> ExtraArguments { get; init; } = Array.Empty<string>();
}
