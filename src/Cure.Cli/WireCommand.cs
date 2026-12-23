using Cure.AutoImport;
using Cure.Core;

namespace Cure.Cli;

public static class WireCommand
{
    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        if (args.Count == 0 || args[0] != "resolve")
        {
            console.Error(L.T("Usage: wire resolve --rsp <file>.", "Pemakaian: wire resolve --rsp <file>."));
            return ExitCodes.Usage;
        }
        var reader = CliApp.ParseOrReport(args.Skip(1).ToList(), new[] { "rsp" }, Array.Empty<string>(), forwardUnknown: false, console, "wire");
        if (reader is null) return ExitCodes.Usage;
        var rsp = reader.Value("rsp");
        if (rsp is null || !File.Exists(rsp))
        {
            console.Error(L.T("--rsp must point at the response file written by the build target.", "--rsp wajib menunjuk berkas respons yang dibuat target build."),
                L.T("this command is called by MSBuild; run 'cure build'.", "perintah ini dipanggil oleh MSBuild; jalankan 'cure build'."));
            return ExitCodes.Usage;
        }

        // Nothing changed since a clean run: skip the analysis. Only a run without diagnostics is
        // remembered, so a warning is repeated on every build until it is fixed.
        string stampPath = rsp + ".stamp";
        string? stamp = AutoImportCommand.Fingerprint(rsp);
        var request = stamp is not null && File.Exists(stampPath) && File.ReadAllText(stampPath) == stamp ? null : ResponseFile.Read(rsp);
        if (request is null)
        {
            var output = File.ReadLines(rsp).FirstOrDefault(l => l.StartsWith("out=", StringComparison.Ordinal))?[4..].Trim();
            if (output is not null && File.Exists(output))
            {
                if (console.Verbose) Console.Out.WriteLine("wire: unchanged");
                return ExitCodes.Ok;
            }
            request = ResponseFile.Read(rsp);
        }
        File.Delete(stampPath);
        if (request.OutputPath is null)
        {
            console.Error(L.T("The response file has no 'out=' line.", "Berkas respons tidak punya baris 'out='."));
            return ExitCodes.Usage;
        }

        var result = WiringWriter.Write(request);
        foreach (var diagnostic in result.Diagnostics) Console.Out.WriteLine(diagnostic.ToMsBuildString());
        if (result.HasErrors)
        {
            // No stale registration may survive a failed check.
            File.Delete(request.OutputPath);
            return ExitCodes.Failure;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
        if (!File.Exists(request.OutputPath) || File.ReadAllText(request.OutputPath) != result.GeneratedSource)
            File.WriteAllText(request.OutputPath, result.GeneratedSource);
        if (stamp is not null && result.Diagnostics.Count == 0) File.WriteAllText(stampPath, stamp);
        if (console.Verbose)
            foreach (var entry in result.Entries) Console.Out.WriteLine("wire: " + entry);
        return ExitCodes.Ok;
    }
}
