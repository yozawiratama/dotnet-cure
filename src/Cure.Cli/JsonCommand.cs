using Cure.AutoImport;
using Cure.Core;

namespace Cure.Cli;

public static class JsonCommand
{
    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        if (args.Count == 0 || args[0] != "resolve")
        {
            console.Error(L.T("Usage: json resolve --rsp <file>.", "Pemakaian: json resolve --rsp <file>."));
            return ExitCodes.Usage;
        }
        var reader = CliApp.ParseOrReport(args.Skip(1).ToList(), new[] { "rsp" }, Array.Empty<string>(), forwardUnknown: false, console, "json");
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

        var result = JsonContextWriter.Write(request.Sources, request.Defines, web: request.Kind == "web");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
        // Write only when changed, so incremental builds are not triggered for nothing.
        if (!File.Exists(request.OutputPath) || File.ReadAllText(request.OutputPath) != result.GeneratedSource)
            File.WriteAllText(request.OutputPath, result.GeneratedSource);
        if (console.Verbose)
            foreach (var type in result.Types) Console.Out.WriteLine("json: " + type);
        return ExitCodes.Ok;
    }
}
