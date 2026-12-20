using Cure.AutoImport;
using Cure.Core;

namespace Cure.Cli;

public static class AutoImportCommand
{
    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        if (args.Count == 0 || args[0] != "resolve")
        {
            console.Error(L.T("Usage: autoimport resolve --rsp <file>.", "Pemakaian: autoimport resolve --rsp <file>."));
            return ExitCodes.Usage;
        }
        var reader = CliApp.ParseOrReport(args.Skip(1).ToList(), new[] { "rsp" }, Array.Empty<string>(), forwardUnknown: false, console, "autoimport");
        if (reader is null) return ExitCodes.Usage;
        var rsp = reader.Value("rsp");
        if (rsp is null || !File.Exists(rsp))
        {
            console.Error(L.T("--rsp must point at the response file written by the build target.", "--rsp wajib menunjuk berkas respons yang dibuat target build."),
                L.T("this command is called by MSBuild; run 'cure build'.", "perintah ini dipanggil oleh MSBuild; jalankan 'cure build'."));
            return ExitCodes.Usage;
        }

        var request = ResponseFile.Read(rsp);
        var result = AutoImportResolver.Resolve(request);

        // Format diagnostik MSBuild agar muncul sebagai error/warning build biasa (LAI-011).
        foreach (var d in result.Diagnostics)
        {
            if (d.Severity == LaiSeverity.Hidden && !console.Verbose) continue;
            Console.Out.WriteLine(d.ToMsBuildString());
        }

        bool hasErrors = result.Diagnostics.Any(d => d.Severity == LaiSeverity.Error);
        if (request.Mode == AutoImportMode.Diagnostic)
            return ExitCodes.Ok; // mode diagnostik hanya melapor, tidak menulis dan tidak menggagalkan build.

        if (hasErrors) return ExitCodes.Failure;
        if (request.OutputPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
            // Tulis hanya bila berubah, agar build inkremental tidak terpicu sia-sia.
            if (!File.Exists(request.OutputPath) || File.ReadAllText(request.OutputPath) != result.GeneratedSource)
                File.WriteAllText(request.OutputPath, result.GeneratedSource);
        }
        return ExitCodes.Ok;
    }
}
