using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cure.Publish;

/// <summary>
/// Manifest publish yang bisa dibaca mesin (DEP-012, PUB-005, PUB-010).
/// Semua nilai adalah hasil resolusi nyata; tidak ada placeholder.
/// </summary>
public sealed class PublishManifest
{
    public string SchemaVersion { get; set; } = "1";
    public string ApplicationName { get; set; } = "";
    public string ApplicationVersion { get; set; } = "";
    public string CureVersion { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public string TargetFramework { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string Os { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string? Libc { get; set; }
    public string TargetSupport { get; set; } = "";
    public string BuildHost { get; set; } = "";
    /// <summary>Set only when NativeAOT was linked for another OS than the build host.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CrossToolchain { get; set; }
    public List<string> AbiAssumptions { get; set; } = new();
    public List<string> ExternalAssumptions { get; set; } = new();

    public string RequestedDeploymentMode { get; set; } = "";
    public string DeploymentMode { get; set; } = "";
    public string? FallbackReason { get; set; }
    public bool RequiresInstalledDotnetRuntime { get; set; }
    public bool RequiresCoreClr { get; set; }
    public bool RequiresJit { get; set; }
    public bool NativeAot { get; set; }
    public bool? SelfContained { get; set; }
    public bool ReadyToRun { get; set; }
    public bool SingleFile { get; set; }
    public bool Compressed { get; set; }
    public string Trimming { get; set; } = "";
    public bool InvariantGlobalization { get; set; }
    public string OptimizationPolicy { get; set; } = "";
    public string QualityProfile { get; set; } = "";
    public string PackageShape { get; set; } = "";
    public ContainerInfo? Container { get; set; }

    public string NativeDependencyDiscovery { get; set; } = "not-available";
    public List<string>? NativeDependencies { get; set; }

    public List<ManifestArtifact> Artifacts { get; set; } = new();
    public long MainExecutableBytes { get; set; }
    public long TotalBytes { get; set; }

    public List<ManifestIssue> CompatibilityWarnings { get; set; } = new();
    public CleanEnvironmentTest CleanEnvironmentTest { get; set; } = new();
    public List<string> PublishArguments { get; set; } = new();
    public string CreatedAtUtc { get; set; } = "";
}

public sealed class ContainerInfo
{
    public string BaseImage { get; set; } = "";
    public string Dockerfile { get; set; } = "";
    public bool IncludesDotnetRuntime { get; set; }
    public string? ImageTag { get; set; }
    public long? ImageBytes { get; set; }
}

public sealed class ManifestArtifact
{
    public string Path { get; set; } = "";
    public long Bytes { get; set; }
    public string Category { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class ManifestIssue
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public string Origin { get; set; } = "";
}

public sealed class CleanEnvironmentTest
{
    /// <summary>not-run | passed-clean | passed-unclean | failed | not-applicable</summary>
    public string Status { get; set; } = "not-run";
    public string? Environment { get; set; }
    public string? Detail { get; set; }
    public string? AtUtc { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(PublishManifest))]
internal sealed partial class ManifestJsonContext : JsonSerializerContext;

public static class ManifestStore
{
    public static string Serialize(PublishManifest manifest) =>
        JsonSerializer.Serialize(manifest, ManifestJsonContext.Default.PublishManifest);

    public static PublishManifest? Deserialize(string json) =>
        JsonSerializer.Deserialize(json, ManifestJsonContext.Default.PublishManifest);

    public static void Save(string path, PublishManifest manifest) => File.WriteAllText(path, Serialize(manifest));

    public static PublishManifest? Load(string path) => File.Exists(path) ? Deserialize(File.ReadAllText(path)) : null;
}
