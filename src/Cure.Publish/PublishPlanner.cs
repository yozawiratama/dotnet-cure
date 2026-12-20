using System.Text.RegularExpressions;

namespace Cure.Publish;

/// <summary>
/// Menerjemahkan permintaan publish menjadi argumen <c>dotnet publish</c> resmi.
/// Tidak menggantikan MSBuild; hanya memilih properti yang terdokumentasi (PUB-006).
/// </summary>
public static class PublishPlanner
{
    public static IReadOnlyList<string> BuildArguments(PublishRequest r, DeploymentMode mode)
    {
        var args = new List<string>
        {
            "publish", r.ProjectPath,
            "-c", "Release",
            "-r", r.Target.Rid,
            "-o", r.OutputDirectory,
            "--nologo",
            "-p:CureQualityProfile=" + Names.Of(r.Quality),
        };

        switch (mode)
        {
            case DeploymentMode.NativeAot:
                args.Add("-p:PublishAot=true");
                // Tampilkan tiap peringatan trim/AOT, bukan satu ringkasan per assembly.
                args.Add("-p:TrimmerSingleWarn=false");
                if (r.Optimization == OptimizationPolicy.Size) args.Add("-p:OptimizationPreference=Size");
                if (r.Optimization == OptimizationPolicy.Speed) args.Add("-p:OptimizationPreference=Speed");
                break;

            case DeploymentMode.SelfContained:
                args.Add("--self-contained");
                args.Add("true");
                args.Add("-p:PublishAot=false");
                if (r.ReadyToRun) args.Add("-p:PublishReadyToRun=true");
                if (r.Trim)
                {
                    args.Add("-p:PublishTrimmed=true");
                    args.Add("-p:TrimmerSingleWarn=false");
                }
                if (r.Package == PackageShape.SingleFile) args.Add("-p:PublishSingleFile=true");
                break;

            default:
                args.Add("--self-contained");
                args.Add("false");
                args.Add("-p:PublishAot=false");
                if (r.ReadyToRun) args.Add("-p:PublishReadyToRun=true");
                if (r.Package == PackageShape.SingleFile) args.Add("-p:PublishSingleFile=true");
                break;
        }

        if (r.InvariantGlobalization) args.Add("-p:InvariantGlobalization=true");
        args.AddRange(r.ExtraArguments);
        return args;
    }

    public static string DescribeTrimming(PublishRequest r, DeploymentMode mode) => mode switch
    {
        DeploymentMode.NativeAot => "full (inherent to NativeAOT; guarded by the zero-warning gate)",
        DeploymentMode.SelfContained when r.Trim => "full (PublishTrimmed, explicitly requested)",
        _ => "disabled",
    };
}

public sealed record CompatibilityIssue(string Code, string Message, string Origin, bool IsError);

/// <summary>Mengurai peringatan trim/AOT (IL2xxx, IL3xxx) dari keluaran publish.</summary>
public static partial class AotWarningParser
{
    [GeneratedRegex(@"^(?<origin>.*?)\s*:?\s*(?<sev>warning|error)\s+(?<code>IL[0-9]{4})\s*:\s*(?<msg>.*?)(\s*\[[^\]]*\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex IssueRegex();

    public static IReadOnlyList<CompatibilityIssue> Parse(IEnumerable<string> lines)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CompatibilityIssue>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var m = IssueRegex().Match(line);
            if (!m.Success) continue;
            var issue = new CompatibilityIssue(
                m.Groups["code"].Value,
                m.Groups["msg"].Value.Trim(),
                m.Groups["origin"].Value.Trim().TrimEnd(':').Trim(),
                m.Groups["sev"].Value == "error");
            if (seen.Add(issue.Code + "|" + issue.Origin + "|" + issue.Message)) result.Add(issue);
        }
        return result;
    }

    /// <summary>Ada error build yang bukan diagnostik IL (mis. CS1061, NETSDK, MSB).</summary>
    public static bool HasNonAotErrors(IEnumerable<string> lines)
    {
        foreach (var l in lines)
        {
            int i = l.IndexOf(": error ", StringComparison.Ordinal);
            if (i < 0) continue;
            var code = l.AsSpan(i + 8);
            if (code.Length > 2 && !code.StartsWith("IL", StringComparison.Ordinal) && char.IsLetter(code[0])) return true;
        }
        return false;
    }

    public static bool LooksLikeMissingToolchain(IEnumerable<string> lines)
    {
        foreach (var l in lines)
        {
            if (l.Contains("Platform linker not found", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Desktop development with C++", StringComparison.OrdinalIgnoreCase)
                || l.Contains("clang", StringComparison.OrdinalIgnoreCase) && l.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || l.Contains("objcopy", StringComparison.OrdinalIgnoreCase) && l.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || l.Contains("vswhere.exe", StringComparison.OrdinalIgnoreCase) && l.Contains("not recognized", StringComparison.OrdinalIgnoreCase)
                || l.Contains("NETSDK1183", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool LooksLikeCrossOs(IEnumerable<string> lines)
    {
        foreach (var l in lines)
            if (l.Contains("Cross-OS native compilation is not supported", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
