using Cure.Core;

namespace Cure.Publish;

public sealed record ProfileSelection(
    DeploymentMode? Mode,
    QualityProfile? Quality,
    OptimizationPolicy? Optimization,
    PackageShape? Package,
    IReadOnlyList<string> Notes);

/// <summary>
/// Profil bernama hanyalah bundel atas empat sumbu yang terpisah (ADR-0002):
/// mode deployment, profil mutu, kebijakan optimasi, dan bentuk kemasan.
/// Opsi eksplisit di baris perintah selalu menang atas bundel.
/// </summary>
public static class ProfileResolver
{
    public static readonly IReadOnlyList<string> KnownProfiles = new[]
    {
        "lean-production", "lean-native", "lean-self-contained", "lean-framework-dependent",
        "lean-dev", "lean-strict", "container",
    };

    public static bool TryResolve(string profile, out ProfileSelection? selection, out string? error)
    {
        error = null;
        var notes = new List<string>();
        selection = profile.ToLowerInvariant() switch
        {
            "lean-production" => new(DeploymentMode.NativeAot, QualityProfile.Production, OptimizationPolicy.Balanced, null, notes),
            "lean-native" => new(DeploymentMode.NativeAot, null, null, null, notes),
            "lean-self-contained" => new(DeploymentMode.SelfContained, null, null, null, notes),
            "lean-framework-dependent" => new(DeploymentMode.FrameworkDependent, null, null, null, notes),
            "lean-dev" => new(DeploymentMode.FrameworkDependent, QualityProfile.Dev, null, null, notes),
            "lean-strict" => new(DeploymentMode.NativeAot, QualityProfile.Strict, OptimizationPolicy.Balanced, null, notes),
            "container" => new(null, null, null, PackageShape.Container, notes),
            _ => null,
        };
        if (selection is null)
        {
            error = L.T($"Unknown profile '{profile}'. Choices: {string.Join(", ", KnownProfiles)}.", $"Profil '{profile}' tidak dikenal. Pilihan: {string.Join(", ", KnownProfiles)}.");
            return false;
        }
        if (profile.Equals("container", StringComparison.OrdinalIgnoreCase))
            notes.Add(L.T("'container' is a package shape, not a runtime mode; use --package container. The deployment mode still follows --mode or the default.", "'container' adalah bentuk kemasan, bukan mode runtime; gunakan --package container. Mode deployment tetap mengikuti --mode atau default."));
        return true;
    }
}
