using Cure.AutoImport;
using Cure.Core;

namespace Cure.Cli;

public static class ApiCommand
{
    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        if (args.Count == 0 || args[0] != "resolve")
        {
            console.Error(L.T("Usage: api resolve --rsp <file>.", "Pemakaian: api resolve --rsp <file>."));
            return ExitCodes.Usage;
        }
        var reader = CliApp.ParseOrReport(args.Skip(1).ToList(), new[] { "rsp" }, Array.Empty<string>(), forwardUnknown: false, console, "api");
        if (reader is null) return ExitCodes.Usage;
        var rsp = reader.Value("rsp");
        if (rsp is null || !File.Exists(rsp))
        {
            console.Error(L.T("--rsp must point at the response file written by the build target.", "--rsp wajib menunjuk berkas respons yang dibuat target build."),
                L.T("this command is called by MSBuild; run 'cure build'.", "perintah ini dipanggil oleh MSBuild; jalankan 'cure build'."));
            return ExitCodes.Usage;
        }

        var request = ResponseFile.Read(rsp);
        if (request.OutputPath is null)
        {
            console.Error(L.T("The response file has no 'out=' line.", "Berkas respons tidak punya baris 'out='."));
            return ExitCodes.Usage;
        }

        // Nothing the client is made from changed since a clean run: skip the analysis. Only a run
        // without diagnostics is remembered, so a warning is repeated on every build until it is fixed.
        string stampPath = rsp + ".stamp";
        string inputs = Fingerprint(request);
        if (File.Exists(stampPath) && File.Exists(request.OutputPath)
            && File.ReadAllText(stampPath) == inputs + "\n" + Hash(File.ReadAllText(request.OutputPath)))
        {
            if (console.Verbose) Console.Out.WriteLine("api: unchanged");
            return ExitCodes.Ok;
        }
        File.Delete(stampPath);

        var result = ApiContractWriter.Write(request);
        // The canonical MSBuild form, so each one shows up as an ordinary build warning or error.
        foreach (var diagnostic in result.Diagnostics) Console.Out.WriteLine(diagnostic.ToMsBuildString());
        if (result.HasErrors) return ExitCodes.Failure;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
        // Written only when it changed, so the front-end build is not triggered for nothing.
        if (!File.Exists(request.OutputPath) || File.ReadAllText(request.OutputPath) != result.TypeScript)
            File.WriteAllText(request.OutputPath, result.TypeScript);
        if (result.Diagnostics.Count == 0) File.WriteAllText(stampPath, inputs + "\n" + Hash(result.TypeScript));
        if (console.Verbose)
            foreach (var entry in result.Entries) Console.Out.WriteLine("api: " + entry);
        return ExitCodes.Ok;
    }

    /// <summary>Everything the client depends on: the source text, the references, the symbols, and this CLI.</summary>
    private static string Fingerprint(AutoImportRequest request)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(typeof(ApiCommand).Assembly.ManifestModule.ModuleVersionId).Append('\n');
        sb.Append(request.AssemblyName).Append('\n').Append(string.Join(';', request.Defines)).Append('\n');
        foreach (var source in request.Sources) sb.Append(source.Path).Append('\n').Append(source.Text).Append('\0');
        foreach (var reference in request.References)
        {
            string path = reference.Display ?? "";
            sb.Append(path).Append('|');
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                sb.Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks);
            }
            sb.Append('\n');
        }
        return Hash(sb.ToString());
    }

    private static string Hash(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
}
